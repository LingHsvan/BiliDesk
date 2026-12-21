using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services.Playback.Audio;
using Flyleaf.FFmpeg;
using FlyleafLib;
using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaPlayer;

namespace BiliDesk.Services.Playback;

/// <summary>
/// 基于 FlyleafLib（v3.12.10）的播放器引擎实现。
/// 内部使用 FP16 线性 scRGB 交换链，通过 FormatOpt / AudioFormatOpt 注入 B 站 UA 与 Referer，
/// 优先消费 PlaybackCacheService 提供的 127.0.0.1 本地 Range 代理 URL。
/// </summary>
public sealed class FlyleafPlayerEngine : IPlayerEngine
{
    internal enum SetAudioTrackAction
    {
        MuteExternal,
        UnmuteExternal,
        TeardownPassthroughAndDisableAudio,
        Reject,
        NativeSelect,
    }

    internal static SetAudioTrackAction ResolveSetAudioTrackAction(
        AudioRouteKind routeKind,
        bool externalActive,
        int trackId)
    {
        if (routeKind == AudioRouteKind.WinRtDolbyAtmos && externalActive)
            return trackId < 0 ? SetAudioTrackAction.MuteExternal
                 : trackId == 0 ? SetAudioTrackAction.UnmuteExternal
                 : SetAudioTrackAction.Reject;

        if (routeKind == AudioRouteKind.WasapiExclusivePassthrough && externalActive)
            return trackId < 0 ? SetAudioTrackAction.TeardownPassthroughAndDisableAudio
                 : SetAudioTrackAction.Reject;

        return SetAudioTrackAction.NativeSelect;
    }

    /// <summary>
    /// 管理 _routeGate 串行锁与等锁超时后的延迟 Stop/Dispose 收尾（Dekker 配对，避免无锁穿透清理与遗漏收尾）。
    /// </summary>
    internal sealed class RouteGateLifecycle
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _disposeRequested;
        private int _disposePending;
        private int _finalCleanupCompleted;
        private int _stopPendingVersion = -1;

        public bool WaitForGate(int millisecondsTimeout) => _gate.Wait(millisecondsTimeout);

        public bool TryEnter(TimeSpan timeout) => _gate.Wait(timeout);

        public void ClearPendingStop() => Interlocked.Exchange(ref _stopPendingVersion, -1);

        public bool TryRequestDispose() => Interlocked.Exchange(ref _disposeRequested, 1) == 0;

        public bool IsDisposePending => Volatile.Read(ref _disposePending) != 0;

        public bool IsFinalCleanupCompleted => Volatile.Read(ref _finalCleanupCompleted) != 0;

        public bool StopWithGate(
            int stopVersion,
            TimeSpan timeout,
            Func<bool> isDisposed,
            Func<int> readCurrentLoadVersion,
            Action stopCleanup,
            Action disposeCleanup,
            Action drainRetiredCts,
            Action<string> log,
            Action? afterPendingStopMarked = null)
        {
            bool entered = _gate.Wait(timeout);
            if (!entered)
            {
                // 超时绝不无锁穿透清理：仅标记待收尾版本，并与 ReleaseGateAndFinalize 做 Dekker 非阻塞复检配对
                Volatile.Write(ref _stopPendingVersion, stopVersion);
                afterPendingStopMarked?.Invoke();
                if (_gate.Wait(0))
                {
                    ReleaseGateAndFinalize(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
                    return true;
                }

                log("[flyleaf] Stop 等锁超时，已取消当前加载并延迟至持锁方退出时收尾");
                return false;
            }

            try
            {
                Interlocked.Exchange(ref _stopPendingVersion, -1);
                if (!isDisposed())
                    stopCleanup();
            }
            finally
            {
                ReleaseGateAndFinalize(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
            }
            return true;
        }

        public bool DisposeWithGate(
            TimeSpan timeout,
            Func<bool> isDisposed,
            Func<int> readCurrentLoadVersion,
            Action stopCleanup,
            Action disposeCleanup,
            Action drainRetiredCts,
            Action<string> log)
        {
            bool entered = _gate.Wait(timeout);
            if (!entered)
            {
                // 超时绝不无锁解绑事件、停止外部后端、销毁 _player 或回收 CTS；
                // 与 ReleaseGateAndFinalize 做 Dekker 配对，确保最终清理严格执行且仅执行一次。
                Volatile.Write(ref _disposePending, 1);
                if (_gate.Wait(0))
                {
                    ReleaseGateAndFinalize(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
                    return true;
                }

                log("[flyleaf] Dispose 等锁超时，已延迟至持锁方退出时完成最终清理");
                return false;
            }

            Volatile.Write(ref _disposePending, 1);
            ReleaseGateAndFinalize(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
            return true;
        }

        public void ReleaseGateAndFinalize(
            Func<bool> isDisposed,
            Func<int> readCurrentLoadVersion,
            Action stopCleanup,
            Action disposeCleanup,
            Action drainRetiredCts)
        {
            bool ranDispose = false;
            try
            {
                ranDispose = RunPendingUnderGate(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
            }
            finally
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }

            // Dekker 配对兜底：若 Dispose/Stop 恰好在上方读取后、Release 前置位待处理标志，再非阻塞尝试一次锁内收尾
            bool needsRecheck = !ranDispose &&
                (Volatile.Read(ref _disposePending) != 0 ||
                 (!isDisposed() && Volatile.Read(ref _stopPendingVersion) == readCurrentLoadVersion()));
            if (needsRecheck && _gate.Wait(0))
            {
                try
                {
                    RunPendingUnderGate(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts);
                }
                finally
                {
                    try { _gate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private bool RunPendingUnderGate(
            Func<bool> isDisposed,
            Func<int> readCurrentLoadVersion,
            Action stopCleanup,
            Action disposeCleanup,
            Action drainRetiredCts)
        {
            if (Volatile.Read(ref _disposePending) != 0)
            {
                Interlocked.Exchange(ref _disposePending, 0);
                Interlocked.Exchange(ref _stopPendingVersion, -1);
                if (Interlocked.Exchange(ref _finalCleanupCompleted, 1) == 0)
                {
                    disposeCleanup();
                    drainRetiredCts();
                }
                return true;
            }

            int pendingStopVer = Volatile.Read(ref _stopPendingVersion);
            if (!isDisposed() && pendingStopVer >= 0 && pendingStopVer == readCurrentLoadVersion())
            {
                if (Interlocked.CompareExchange(ref _stopPendingVersion, -1, pendingStopVer) == pendingStopVer)
                    stopCleanup();
            }

            drainRetiredCts();
            return false;
        }
    }

    internal const long ExternalAudioAlignThresholdTicks = 500L * 10_000; // 500ms

    internal static bool ShouldPreSeekExternalBackend(
        AudioRouteKind routeKind,
        bool exact,
        bool isLive)
        => routeKind != AudioRouteKind.WinRtDolbyAtmos || (exact && !isLive);

    internal static bool ShouldAlignExternalAudioOnBufferingCompleted(
        bool canSeekExternal,
        bool isLive,
        long videoPositionTicks,
        long audioPositionTicks,
        out long diffMs)
    {
        diffMs = 0;
        if (!canSeekExternal || isLive || videoPositionTicks < 0 || audioPositionTicks < 0)
            return false;

        long diffTicks = videoPositionTicks - audioPositionTicks;
        diffMs = diffTicks / 10_000L;
        return Math.Abs(diffTicks) > ExternalAudioAlignThresholdTicks;
    }

    /// <summary>
    /// 协调外置音频后端在连续 Seek 与缓冲完成间的恢复时机，防止旧缓冲完成回调过早清除恢复标志。
    /// </summary>
    internal sealed class ExternalSeekBufferingCoordinator
    {
        private readonly object _gate = new();
        private long _seekSeq;
        private int? _pendingSeekMs;
        private bool _pendingSeekStarted = true;
        private bool _userPaused;
        private bool _resumeExternalOnBufferingComplete;

        public long SeekSeq { get { lock (_gate) return _seekSeq; } }
        public bool UserPaused { get { lock (_gate) return _userPaused; } }
        public bool HasPendingSeekStart { get { lock (_gate) return _pendingSeekMs.HasValue && !_pendingSeekStarted; } }
        public bool ResumeExternalPending { get { lock (_gate) return _resumeExternalOnBufferingComplete; } }

        public void Reset()
        {
            lock (_gate)
            {
                _pendingSeekMs = null;
                _pendingSeekStarted = true;
                _resumeExternalOnBufferingComplete = false;
            }
        }

        public void ClearUserPaused()
        {
            lock (_gate) _userPaused = false;
        }

        public void OnUserPaused()
        {
            lock (_gate)
            {
                _userPaused = true;
                _resumeExternalOnBufferingComplete = false;
            }
        }

        public bool OnUserResumed(bool isPlayerPlaying, bool isBuffering)
        {
            lock (_gate)
            {
                _userPaused = false;
                if (!isPlayerPlaying || isBuffering || (_pendingSeekMs.HasValue && !_pendingSeekStarted))
                {
                    _resumeExternalOnBufferingComplete = true;
                    return false;
                }
                _resumeExternalOnBufferingComplete = false;
                return true;
            }
        }

        public void SetResumeExternalOnBufferingComplete(bool value)
        {
            lock (_gate) _resumeExternalOnBufferingComplete = value;
        }

        public long OnOpenStartSeek(bool hasExternalBackend, int startMs)
        {
            lock (_gate)
            {
                if (hasExternalBackend)
                    _resumeExternalOnBufferingComplete = true;
                if (startMs > 0)
                {
                    _seekSeq++;
                    _pendingSeekMs = startMs;
                    _pendingSeekStarted = false;
                }
                else
                {
                    _pendingSeekMs = null;
                    _pendingSeekStarted = true;
                }
                return _seekSeq;
            }
        }

        public (long SeekSeq, bool PauseExternal) OnSeekRequested(
            bool hasExternalBackend,
            bool isPlayerPlaying,
            bool trackPendingSeek,
            int targetMs)
        {
            lock (_gate)
            {
                _seekSeq++;
                if (trackPendingSeek)
                {
                    _pendingSeekMs = targetMs;
                    _pendingSeekStarted = false;
                }
                if (hasExternalBackend)
                {
                    bool shouldResume = !_userPaused && (isPlayerPlaying || _resumeExternalOnBufferingComplete);
                    _resumeExternalOnBufferingComplete = shouldResume;
                    return (_seekSeq, true);
                }
                return (_seekSeq, false);
            }
        }

        public void OnSeekStarted(int startedMs)
        {
            lock (_gate)
            {
                if (_pendingSeekMs.HasValue && _pendingSeekMs.Value == startedMs)
                    _pendingSeekStarted = true;
            }
        }

        public bool OnBufferingStarted(bool hasExternalBackend, bool isPlayerPlaying)
        {
            lock (_gate)
            {
                if (hasExternalBackend && !_userPaused && isPlayerPlaying)
                {
                    _resumeExternalOnBufferingComplete = true;
                    return true;
                }
                return false;
            }
        }

        public (bool ShouldResumeExternal, bool IsStaleSeekCompletion) OnBufferingCompleted(
            bool success,
            bool isPlayerPlaying)
        {
            lock (_gate)
            {
                if (!success)
                    return (false, false);

                if (_pendingSeekMs.HasValue && !_pendingSeekStarted)
                    return (false, true);

                _pendingSeekMs = null;
                _pendingSeekStarted = true;
                if (_resumeExternalOnBufferingComplete && !_userPaused && isPlayerPlaying)
                {
                    _resumeExternalOnBufferingComplete = false;
                    return (true, false);
                }
                return (false, false);
            }
        }
    }

    private readonly object _gate = new();
    private readonly List<string> _optionFailures = new();
    private readonly Config _config;
    private readonly Player _player;
    private readonly AudioSinkRouter _audioRouter;
    private readonly RouteGateLifecycle _routeLifecycle = new();
    private readonly ExternalSeekBufferingCoordinator _seekCoordinator = new();
    private readonly SemaphoreSlim _vsrGate = new(1, 1);
    private readonly List<CancellationTokenSource> _retiredLoadCts = new();
    private IAudioSinkBackend? _externalBackend;
    private Action<string>? _externalFaultHandler;
    private AudioRouteKind _activeRouteKind = AudioRouteKind.NativeXAudio2;
    private PlaybackMediaSource? _currentSource;
    private PlaybackLoadOptions? _currentOptions;
    private AudioRouteRequest? _currentRouteRequest;
    private int _hotDowngradeInProgress;
    private int _externalResyncInFlight;
    private int _rtxVsrRequestSeq;
    private int _activeMediaLoadVersion;
    private Status _lastPlayerStatus = Status.Stopped;
    private bool _pendingPlaybackRestart;
    private bool _externalAudioTrackDisabled;
    private double _desiredSpeed = 1.0;
    private CancellationTokenSource? _loadCts;
    private static readonly int[] ExternalAudioTrackIds = [0];

    internal static (int[] AudioTrackIds, string AudioTrackId) ResolveSnapshotAudioTracks(
        bool externalActive,
        int[] flyleafTrackIds,
        bool flyleafAudioEnabled,
        int flyleafStreamIndex,
        bool externalTrackDisabled = false)
    {
        if (externalActive)
            return (ExternalAudioTrackIds, externalTrackDisabled ? "no" : "0");

        var aid = flyleafAudioEnabled && flyleafStreamIndex >= 0
            ? flyleafStreamIndex.ToString(CultureInfo.InvariantCulture)
            : "no";
        return (flyleafTrackIds, aid);
    }

    internal static bool IsSeekablePlayerState(Status status, bool canPlay)
        => canPlay && status is not (Status.Opening or Status.Stopped or Status.Failed);

    internal static bool CanHotSwitchExternalAudio(
        bool disposed,
        bool fileLoaded,
        PlaybackMediaSource? currentSource,
        Status playerStatus,
        bool hasVideoOpened,
        string? newAudioUrl)
    {
        if (disposed || !fileLoaded || currentSource == null)
            return false;
        if (currentSource.IsLive || currentSource.Kind != PlaybackMediaKind.VodDash || !currentSource.HasSeparateAudio)
            return false;
        if (!hasVideoOpened)
            return false;
        if (playerStatus is Status.Stopped or Status.Opening or Status.Failed or Status.Ended)
            return false;
        if (string.IsNullOrWhiteSpace(newAudioUrl))
            return false;
        return true;
    }

    internal static PlaybackMediaSource WithSwitchedAudio(
        PlaybackMediaSource current,
        string audioUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int sampleRate)
    {
        if (current is null) throw new ArgumentNullException(nameof(current));
        return PlaybackMediaSource.VodDash(
            current.VideoUrl,
            audioUrl,
            current.OriginalVideoUrl,
            string.IsNullOrWhiteSpace(originalAudioUrl) ? audioUrl : originalAudioUrl,
            audioTrackId,
            audioCodecs,
            sampleRate > 0 ? sampleRate : 0);
    }

    internal static (string RouteName, string? Badge) ResolveAudioRouteState(
        AudioRouteKind activeRoute,
        AudioRouteDecision decision)
        => activeRoute switch
        {
            AudioRouteKind.WasapiExclusivePassthrough => ("Dolby Passthrough (WASAPI)", decision.StatusBadge),
            AudioRouteKind.WinRtDolbyAtmos => ("Dolby Atmos (WinRT)", decision.StatusBadge),
            _ => ("XAudio2", ResolveFallbackAudioRouteBadge(decision)),
        };

    internal static string? ResolveFallbackAudioRouteBadge(AudioRouteDecision decision)
    {
        if (decision.Route == AudioRouteKind.NativeXAudio2
            && !string.Equals(decision.StatusBadge, "XAudio2", StringComparison.Ordinal))
            return decision.StatusBadge;
        return null;
    }

    private IAudioClock? _externalAudioClock;
    private bool _fileLoaded;
    private bool _fileEnded;
    private bool _buffering;
    private PlaybackEndReason _endReason = PlaybackEndReason.Unknown;
    private int _endError;
    private string? _lastError;
    private int[] _audioTrackIds = Array.Empty<int>();
    private int _loadVersion;
    private volatile bool _disposed;
    private double _volume = 100;
    private bool _mute;
    private string _activeAudioRoute = "XAudio2";
    private string? _audioRouteBadge;

    public IReadOnlyList<string> OptionFailures
    {
        get { lock (_gate) return _optionFailures.ToArray(); }
    }

    public PlaybackSnapshot Snapshot
    {
        get { lock (_gate) return BuildSnapshotLocked(); }
    }

    public IAudioClock? ExternalAudioClock
    {
        get { lock (_gate) return _externalAudioClock; }
        set
        {
            lock (_gate) _externalAudioClock = value;
            _player.ExternalAudioClock = value != null ? new ExternalAudioClockAdapter(value) : null;
        }
    }

    internal void SetRawAudioPacketTap(
        RawAudioPacketTap? tap,
        Action? onFlushed = null,
        Func<CancellationToken, bool>? backpressureWait = null)
    {
        _player.AudioDecoder.RawPacketTap = tap;
        _player.AudioDecoder.RawPacketBackpressureWait = backpressureWait;
        if (_rawPacketFlushedHandler != null)
        {
            _player.AudioDecoder.RawPacketFlushed -= _rawPacketFlushedHandler;
            _rawPacketFlushedHandler = null;
        }
        if (onFlushed != null)
        {
            _rawPacketFlushedHandler = onFlushed;
            _player.AudioDecoder.RawPacketFlushed += onFlushed;
        }
    }
    private Action? _rawPacketFlushedHandler;

    private sealed class ExternalAudioClockAdapter(IAudioClock inner) : IExternalAudioClock
    {
        public bool IsActive => inner.IsActive;
        public long GetPositionTicks() => inner.GetPositionTicks();
        public double PlaybackRate => inner.PlaybackRate;
        public bool IsDiscontinuous
        {
            get => inner.IsDiscontinuous;
            set => inner.IsDiscontinuous = value;
        }
    }

    public bool VideoSuperResolutionEnabled
    {
        get => _config.Video.SuperResolution;
        set
        {
            if (_config.Video.SuperResolution == value) return;
            _config.Video.SuperResolution = value;
            EmitSnapshot();
        }
    }

    public bool TrueHdrEnabled
    {
        get => _config.Video.TrueHDR;
        set
        {
            if (_config.Video.TrueHDR == value) return;
            _config.Video.TrueHDR = value;
            EmitSnapshot();
        }
    }

    /// <summary>同步设置 RTX VSR 开关与驱动档位（0 = 自动，1..4 = Quality1..4）。</summary>
    public async Task ApplyRtxVsrModeAsync(bool enabled, int qualityTier)
    {
        if (_disposed) return;
        var seq = Interlocked.Increment(ref _rtxVsrRequestSeq);
        _config.Video.SuperResolution = enabled;

        await _vsrGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || seq != Volatile.Read(ref _rtxVsrRequestSeq))
                return;

            if (enabled)
            {
                var mode = qualityTier switch
                {
                    1 => NvidiaVideoSuperResolutionMode.Quality1,
                    2 => NvidiaVideoSuperResolutionMode.Quality2,
                    3 => NvidiaVideoSuperResolutionMode.Quality3,
                    4 => NvidiaVideoSuperResolutionMode.Quality4,
                    _ => NvidiaVideoSuperResolutionMode.Auto,
                };
                await NvidiaVideoSuperResolution.SetModeAsync(mode).ConfigureAwait(false);
                if (_disposed || seq != Volatile.Read(ref _rtxVsrRequestSeq))
                    return;
                _player.Renderer?.RefreshNvidiaSuperResolution();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                SafeLog("[video] 设置 RTX VSR 驱动档位失败（已忽略）: " + ex.Message);
        }
        finally
        {
            _vsrGate.Release();
        }
        if (_disposed || seq != Volatile.Read(ref _rtxVsrRequestSeq))
            return;
        EmitSnapshot();
    }

    internal AudioRouteKind ActiveRouteKind => _activeRouteKind;

    public string? ActiveAudioRouteBadge
    {
        get { lock (_gate) return _audioRouteBadge; }
    }

    /// <summary>暴露底层 Flyleaf Player 实例供 M3–M6 内部协同使用。</summary>
    internal Player NativePlayer => _player;

    /// <summary>暴露底层 Flyleaf Config 实例供 M3–M6 内部协同使用。</summary>
    internal Config NativeConfig => _config;

    public event Action<PlaybackSnapshot>? SnapshotChanged;
    public event Action? FileLoaded;
    public event Action<PlaybackEndInfo>? EndFile;
    public event Action? PlaybackRestart;
    public event Action? VideoReconfig;
    public event Action<string>? LogLine;

    public FlyleafPlayerEngine()
    {
        if (!FlyleafBootstrap.EnsureStarted())
        {
            var reason = FlyleafBootstrap.LastError?.Message ?? "FlyleafLib Engine 初始化失败";
            throw new InvalidOperationException($"Flyleaf 引擎初始化失败：{reason}", FlyleafBootstrap.LastError);
        }

        _config = new Config();
        _config.Playback.AutoPlay = false;
        _config.Playback.UICurTime = UIRefreshType.PerFrame;
        _config.Video.AllowHDRSwapchain = true;
        _config.Video.HWAcceleration = true;
        _config.Subtitles.SearchLocal = false;
        _config.Subtitles.SearchOnline = false;

        _audioRouter = new AudioSinkRouter(SystemAudioRouteProbe.Instance);
        _player = new Player(_config);
        _player.Audio.Volume = 100;
        _player.Audio.Mute = false;

        HookPlayerEvents();
    }

    public void AttachHost(object host)
    {
        if (_disposed) return;
        if (host is FlyleafHost flyleafHost)
        {
            flyleafHost.Player = _player;
            SafeLog($"[flyleaf] 已绑定 FlyleafHost surface=0x{flyleafHost.SurfaceHandle.ToInt64():X}");
        }
    }

    public bool Load(PlaybackMediaSource source, PlaybackLoadOptions? options = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (_disposed) return false;

        options ??= new PlaybackLoadOptions();
        _routeLifecycle.ClearPendingStop();
        var version = Interlocked.Increment(ref _loadVersion);

        lock (_gate)
        {
            _currentSource = source;
            _currentOptions = options;
            _currentRouteRequest = null;
            _fileLoaded = false;
            _fileEnded = false;
            _buffering = true;
            _pendingPlaybackRestart = true;
            _externalAudioTrackDisabled = false;
            _endReason = PlaybackEndReason.Unknown;
            _endError = 0;
            _lastError = null;
            _audioTrackIds = Array.Empty<int>();
            _optionFailures.Clear();
        }
        Interlocked.Exchange(ref _hotDowngradeInProgress, 0);

        // ApplyLoadOptions 移入 OpenCore 的 _routeGate 临界区内执行，避免并发修改 FormatOpt/AudioFormatOpt
        var nextCts = new CancellationTokenSource();
        CancellationTokenSource? prevCts;
        lock (_gate)
        {
            prevCts = _loadCts;
            _loadCts = nextCts;
            if (prevCts != null)
                _retiredLoadCts.Add(prevCts);
        }
        try { prevCts?.Cancel(); } catch { }
        _ = Task.Run(() => OpenCore(source, options, version, nextCts));
        return true;
    }

    private void DrainRetiredLoadCts()
    {
        List<CancellationTokenSource>? toDispose = null;
        lock (_gate)
        {
            if (_retiredLoadCts.Count == 0) return;
            toDispose = new List<CancellationTokenSource>(_retiredLoadCts);
            _retiredLoadCts.Clear();
        }
        foreach (var cts in toDispose)
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private CancellationToken ReadActiveLoadToken()
    {
        lock (_gate)
            return _loadCts?.Token ?? CancellationToken.None;
    }

    private void StopExternalBackend(bool stopPlayerFirst = true)
    {
        _seekCoordinator.Reset();
        if (stopPlayerFirst)
        {
            try
            {
                if (!_player.IsDisposed && _player.Status != Status.Stopped)
                    _player.Stop();
            }
            catch { }
        }
        SetRawAudioPacketTap(null, null, null);
        _player.ExternalClockResyncHandler = null;
        ExternalAudioClock = null;

        IAudioSinkBackend? backend;
        Action<string>? faultHandler;
        lock (_gate)
        {
            _activeRouteKind = AudioRouteKind.NativeXAudio2;
            backend = _externalBackend;
            _externalBackend = null;
            faultHandler = _externalFaultHandler;
            _externalFaultHandler = null;
        }
        if (backend != null)
        {
            if (faultHandler != null)
                backend.Faulted -= faultHandler;
            try { backend.Stop(); } catch { }
            try { backend.Dispose(); } catch { }
        }
    }

    private bool TryCommitExternalBackend(
        IAudioSinkBackend backend,
        AudioRouteKind routeKind,
        int version,
        Action<string> faultHandler,
        bool attachRawTap,
        bool requireNormalSpeed,
        out double latestSpeed)
    {
        lock (_gate)
        {
            latestSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
            if (_disposed || version != Volatile.Read(ref _loadVersion))
                return false;
            if (requireNormalSpeed && Math.Abs(latestSpeed - 1.0) > 0.01)
                return false;

            _externalFaultHandler = faultHandler;
            backend.Faulted += faultHandler;
            _externalBackend = backend;
            _activeRouteKind = routeKind;
            _externalAudioClock = backend.Clock;
            _externalAudioTrackDisabled = false;
        }

        if (attachRawTap && backend is WasapiExclusiveDolbyBackend wasapi)
            SetRawAudioPacketTap(wasapi.OnRawAudioPacket, wasapi.OnRawAudioFlushed, wasapi.WaitForQueueCapacity);
        _player.ExternalClockResyncHandler = routeKind == AudioRouteKind.WinRtDolbyAtmos
            ? HandleExternalClockResyncRequest
            : null;
        _player.ExternalAudioClock = new ExternalAudioClockAdapter(backend.Clock);
        return true;
    }

    private double ReadDesiredSpeed(double? fallback)
    {
        lock (_gate)
        {
            if (double.IsFinite(_desiredSpeed) && _desiredSpeed > 0)
                return _desiredSpeed;
        }
        if (fallback.HasValue && double.IsFinite(fallback.Value) && fallback.Value > 0)
            return fallback.Value;
        return _player.Speed > 0 ? _player.Speed : 1.0;
    }

    private void SyncFlyleafAudioEnabled(bool enabled)
    {
        if (_player.Audio.Enabled == enabled)
            return;
        if (_player.Status != Status.Stopped)
        {
            try { _player.Stop(); } catch { }
        }
        _player.Audio.Enabled = enabled;
    }

    private void OnExternalBackendFaulted(IAudioSinkBackend backend, int version, string reason)
    {
        SafeLog("[audio-route] 外部音频后端异常: " + reason);
        if (_disposed || version != Volatile.Read(ref _loadVersion)) return;
        if (!ReferenceEquals(Volatile.Read(ref _externalBackend), backend)) return;
        if (_player.Status == Status.Stopped) return;

        _ = Task.Run(() => HotDowngradeExternalAudio(version, reason, allowRouteB: false, targetRate: null));
    }

    private static ExternalAudioStream BuildExternalAudioStream(PlaybackMediaSource source, PlaybackLoadOptions options)
    {
        var effRef = string.IsNullOrWhiteSpace(options.Referrer)
            ? FlyleafOptionsBuilder.DefaultReferrer
            : options.Referrer!.Trim();
        var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
            ? FlyleafOptionsBuilder.DefaultUserAgent
            : options.UserAgent!.Trim();

        return new ExternalAudioStream
        {
            Url = source.AudioUrl!,
            Referrer = effRef,
            HTTPHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Referer"] = effRef,
                ["User-Agent"] = effUa,
            },
            FormatOpt = FlyleafOptionsBuilder.BuildFormatOptions(effRef, effUa, source.IsLive),
        };
    }

    private void HotDowngradeExternalAudio(int version, string reason, bool allowRouteB, double? targetRate)
    {
        if (Interlocked.CompareExchange(ref _hotDowngradeInProgress, 1, 0) != 0)
            return;

        bool entered = false;
        double appliedRate = ReadDesiredSpeed(targetRate);
        try
        {
            while (!entered)
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                    return;
                entered = _routeLifecycle.WaitForGate(50);
            }

            if (_disposed || version != Volatile.Read(ref _loadVersion) || _player.Status == Status.Stopped)
                return;

            PlaybackMediaSource? source;
            PlaybackLoadOptions? options;
            AudioRouteRequest? routeReq;
            bool fileLoaded;
            lock (_gate)
            {
                source = _currentSource;
                options = _currentOptions;
                routeReq = _currentRouteRequest;
                fileLoaded = _fileLoaded;
            }
            if (source == null || options == null || !fileLoaded)
                return;

            var prevRoute = _activeRouteKind;
            var effRate = ReadDesiredSpeed(targetRate);
            appliedRate = effRate;
            if (prevRoute == AudioRouteKind.NativeXAudio2)
            {
                _player.Speed = effRate;
                EmitSnapshot();
                return;
            }

            bool wasPlaying = _player.Status == Status.Playing;
            long curTicks = Math.Max(0, _player.CurTime);
            double curSeconds = curTicks / 10_000_000.0;
            int curMs = (int)Math.Clamp(curTicks / 10_000L, 0, int.MaxValue);

            if (wasPlaying)
                _player.Pause();
            StopExternalBackend(stopPlayerFirst: false);

            if (_disposed || version != Volatile.Read(ref _loadVersion))
                return;

            var activeLoadCt = ReadActiveLoadToken();
            if (activeLoadCt.IsCancellationRequested)
                return;

            effRate = ReadDesiredSpeed(targetRate);
            appliedRate = effRate;
            _player.Speed = effRate;

            if (allowRouteB && source.HasSeparateAudio && !source.IsLive && routeReq != null)
            {
                var decision = _audioRouter.Decide(routeReq with { PassthroughEnabled = false, PlaybackRate = effRate });
                if (decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                {
                    var winrt = new WinRtDolbyAudioBackend(msg => SafeLog("[audio-route] " + msg));
                    Action<string> startupLog = msg => SafeLog("[audio-route] WinRT 热降级启动提示: " + msg);
                    winrt.Faulted += startupLog;
                    var ok = winrt.StartAsync(routeReq with { PassthroughEnabled = false, PlaybackRate = effRate }, activeLoadCt).GetAwaiter().GetResult();
                    winrt.Faulted -= startupLog;

                    if (ok && TryCommitExternalBackend(
                        winrt,
                        AudioRouteKind.WinRtDolbyAtmos,
                        version,
                        msg => OnExternalBackendFaulted(winrt, version, msg),
                        attachRawTap: false,
                        requireNormalSpeed: false,
                        out var committedRate))
                    {
                        appliedRate = committedRate;
                        _player.Speed = committedRate;
                        _player.Audio.Enabled = false;
                        winrt.Pause();
                        winrt.SetVolume(_volume);
                        winrt.SetMute(_mute);
                        winrt.SetPlaybackRate(committedRate);
                        if (!source.IsLive && curSeconds > 0)
                            winrt.Seek(curSeconds);
                        SetAudioRouteState("Dolby Atmos (WinRT)", "Dolby Atmos (倍速降级)");
                        SafeLog($"[audio-route] 已热降级至路由 B (WinRT Dolby Atmos): {reason}");
                        if (wasPlaying && !_seekCoordinator.UserPaused)
                        {
                            _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                            _player.Play();
                        }
                        EmitSnapshot();
                        return;
                    }
                    winrt.Dispose();
                    if (_disposed || version != Volatile.Read(ref _loadVersion) || activeLoadCt.IsCancellationRequested)
                        return;
                }
            }

            // 回退至路由 A（Flyleaf 原生 XAudio2）
            _activeRouteKind = AudioRouteKind.NativeXAudio2;
            _player.Audio.Enabled = true;

            if (source.HasSeparateAudio)
            {
                if (prevRoute == AudioRouteKind.WinRtDolbyAtmos || !_player.Audio.IsOpened)
                {
                    var extAudio = BuildExternalAudioStream(source, options);
                    var audioArgs = _player.Open(extAudio, resync: false, defaultAudio: true);
                    if (!audioArgs.Success)
                    {
                        lock (_gate) _optionFailures.Add("HotDowngradeAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                        SafeLog("[audio-route] 热降级重开外挂音轨失败: " + audioArgs.Error);
                    }
                }
                else
                {
                    _player.AudioDecoder.Flush();
                }
            }
            else if (!_player.Audio.IsOpened && _player.Audio.Streams is { Count: > 0 })
            {
                _player.Open(_player.Audio.Streams[0], resync: false);
            }

            if (!source.IsLive && curMs > 0)
                _player.Seek(curMs);

            effRate = ReadDesiredSpeed(targetRate);
            appliedRate = effRate;
            _player.Speed = effRate;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(_volume), 0, 100);
            _player.Audio.Mute = _mute;
            RefreshAudioTrackIds();

            var badge = allowRouteB ? "XAudio2 (倍速降级)" : "XAudio2 (热降级)";
            SetAudioRouteState("XAudio2", badge);
            SafeLog($"[audio-route] 已热降级至路由 A (XAudio2): {reason}");

            if (wasPlaying && !_seekCoordinator.UserPaused && !_disposed && version == Volatile.Read(ref _loadVersion))
                _player.Play();

            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[audio-route] 热降级异常: " + ex.Message);
        }
        finally
        {
            if (entered)
                ReleaseRouteGate();
            Interlocked.Exchange(ref _hotDowngradeInProgress, 0);

            if (!_disposed && version == Volatile.Read(ref _loadVersion))
            {
                var latestRate = ReadDesiredSpeed(null);
                if (Math.Abs(latestRate - appliedRate) > 0.001)
                {
                    try
                    {
                        _player.Speed = latestRate;
                        Volatile.Read(ref _externalBackend)?.SetPlaybackRate(latestRate);
                        EmitSnapshot();
                    }
                    catch { }
                }
            }
        }
    }

    private void OpenCore(PlaybackMediaSource source, PlaybackLoadOptions options, int version, CancellationTokenSource loadCts)
    {
        var ct = loadCts.Token;
        bool entered = false;
        try
        {
            while (!entered)
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                    return;
                entered = _routeLifecycle.WaitForGate(50);
            }

            DrainRetiredLoadCts();
            if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                return;

            StopExternalBackend(stopPlayerFirst: true);
            Volatile.Write(ref _activeMediaLoadVersion, version);
            _seekCoordinator.ClearUserPaused();

            try
            {
                FlyleafOptionsBuilder.ApplyLoadOptions(_config, source, options);
            }
            catch (Exception ex)
            {
                lock (_gate) _optionFailures.Add("ApplyLoadOptions: " + ex.Message);
                SafeLog("[flyleaf] 应用加载参数失败: " + ex.Message);
            }

            bool allowExternalRoutes = source.HasSeparateAudio && !source.IsLive;

            // 1) 通过 AudioSinkRouter 决定三路音频路由（仅点播分离流杜比音轨尝试 B/C）
            var routeRequest = new AudioRouteRequest
            {
                AudioTrackId = source.AudioTrackId,
                AudioCodecs = source.AudioCodecs,
                SampleRate = source.AudioSampleRate > 0 ? source.AudioSampleRate : 48_000,
                PlaybackRate = ReadDesiredSpeed(null),
                IsLive = source.IsLive,
                PassthroughEnabled = allowExternalRoutes && Svc.Settings.EnableDolbyPassthrough,
                WinRtAtmosEnabled = allowExternalRoutes && Svc.Settings.EnableWinRtDolbyAtmos,
                ProxyAudioUrl = source.HasSeparateAudio ? source.AudioUrl : null,
                OriginalAudioUrl = source.HasSeparateAudio ? source.OriginalAudioUrl : null,
                Referrer = options.Referrer ?? FlyleafOptionsBuilder.DefaultReferrer,
                UserAgent = options.UserAgent ?? FlyleafOptionsBuilder.DefaultUserAgent,
                PlayCacheDisabled = PlaybackCacheService.Instance.IsDisabled,
            };
            lock (_gate) _currentRouteRequest = routeRequest;

            IAudioSinkBackend? activatedBackend = null;
            bool mediaOpened = false;
            bool flyleafAudioOpened = false;
            AudioRouteDecision decision;

            if (allowExternalRoutes && routeRequest.PassthroughEnabled && AudioSinkRouter.IsDolbyEac3(routeRequest))
            {
                // 路由 C 前先用 Flyleaf 探测外挂音轨的真实采样率/声道数/编码，避免写死 48kHz 误协商
                SyncFlyleafAudioEnabled(true);
                var openArgs = _player.Open(
                    source.VideoUrl,
                    defaultPlaylistItem: true,
                    defaultVideo: true,
                    defaultAudio: false,
                    defaultSubtitles: false,
                    forceSubtitles: false);

                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    StopExternalBackend();
                    return;
                }

                if (!openArgs.Success)
                {
                    StopExternalBackend();
                    FailLoad(openArgs.Error ?? "打开媒体源失败");
                    return;
                }
                mediaOpened = true;

                var extAudio = BuildExternalAudioStream(source, options);
                var audioArgs = _player.Open(extAudio, resync: false, defaultAudio: true);
                if (audioArgs.Success)
                {
                    flyleafAudioOpened = true;
                    var probedStream = _player.Audio.Stream;
                    int probedSampleRate = probedStream?.SampleRate > 0 ? probedStream.SampleRate : _player.Audio.SampleRate;
                    int probedChannels = probedStream?.Channels > 0 ? probedStream.Channels : _player.Audio.Channels;
                    string? probedCodec = !string.IsNullOrWhiteSpace(probedStream?.Codec) ? probedStream.Codec : _player.Audio.Codec;
                    var probedCodecId = probedStream?.CodecID ?? AVCodecID.None;

                    if (probedCodecId != AVCodecID.None && probedCodecId != AVCodecID.Eac3)
                    {
                        SafeLog($"[audio-route] 实测音频编码 {probedCodecId} 非 E-AC-3，禁用 WASAPI 直通");
                        routeRequest = routeRequest with
                        {
                            PassthroughEnabled = false,
                            SampleRate = probedSampleRate > 0 ? probedSampleRate : routeRequest.SampleRate,
                            Channels = probedChannels > 0 ? probedChannels : routeRequest.Channels,
                            AudioCodecs = probedCodec ?? routeRequest.AudioCodecs,
                        };
                    }
                    else
                    {
                        routeRequest = routeRequest with
                        {
                            SampleRate = probedSampleRate > 0 ? probedSampleRate : routeRequest.SampleRate,
                            Channels = probedChannels > 0 ? probedChannels : routeRequest.Channels,
                            AudioCodecs = probedCodec ?? routeRequest.AudioCodecs,
                        };
                    }
                    lock (_gate) _currentRouteRequest = routeRequest;
                }
                else
                {
                    lock (_gate) _optionFailures.Add("ExternalAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                    SafeLog("[flyleaf] 外挂音轨打开失败，跳过 WASAPI 直通: " + audioArgs.Error);
                    routeRequest = routeRequest with { PassthroughEnabled = false };
                    lock (_gate) _currentRouteRequest = routeRequest;
                }

                decision = _audioRouter.Decide(routeRequest);
                if (!string.IsNullOrEmpty(decision.FallbackReason))
                    SafeLog($"[audio-route] {decision.FallbackReason}");

                if (decision.Route == AudioRouteKind.WasapiExclusivePassthrough && flyleafAudioOpened)
                {
                    var wasapi = new WasapiExclusiveDolbyBackend();
                    Action<string> startupLog = msg => SafeLog("[audio-route] WASAPI 启动提示: " + msg);
                    wasapi.Faulted += startupLog;
                    var ok = wasapi.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                    wasapi.Faulted -= startupLog;
                    if (ok && TryCommitExternalBackend(
                        wasapi,
                        AudioRouteKind.WasapiExclusivePassthrough,
                        version,
                        msg => OnExternalBackendFaulted(wasapi, version, msg),
                        attachRawTap: true,
                        requireNormalSpeed: true,
                        out var committedSpeed))
                    {
                        activatedBackend = wasapi;
                        SetAudioRouteState("Dolby Passthrough (WASAPI)", decision.StatusBadge);
                    }
                    else
                    {
                        wasapi.Dispose();
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                            return;
                        var latestSpeed = ReadDesiredSpeed(null);
                        SafeLog("[audio-route] WASAPI 独占直通启动失败或倍速已变更，尝试降级至路由 B/A");
                        routeRequest = routeRequest with { PassthroughEnabled = false, PlaybackRate = latestSpeed };
                        lock (_gate) _currentRouteRequest = routeRequest;
                        decision = _audioRouter.Decide(routeRequest);
                    }
                }

                if (activatedBackend == null && decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                {
                    var winrt = new WinRtDolbyAudioBackend(msg => SafeLog("[audio-route] " + msg));
                    Action<string> startupLog = msg => SafeLog("[audio-route] WinRT 启动提示: " + msg);
                    winrt.Faulted += startupLog;
                    var ok = winrt.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                    winrt.Faulted -= startupLog;
                    if (ok && TryCommitExternalBackend(
                        winrt,
                        AudioRouteKind.WinRtDolbyAtmos,
                        version,
                        msg => OnExternalBackendFaulted(winrt, version, msg),
                        attachRawTap: false,
                        requireNormalSpeed: false,
                        out _))
                    {
                        _player.Audio.Enabled = false;
                        flyleafAudioOpened = false;
                        activatedBackend = winrt;
                        SetAudioRouteState("Dolby Atmos (WinRT)", decision.StatusBadge);
                    }
                    else
                    {
                        winrt.Dispose();
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                            return;
                        decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
                        SafeLog("[audio-route] " + decision.FallbackReason);
                    }
                }

                if (activatedBackend == null)
                {
                    lock (_gate) _activeRouteKind = AudioRouteKind.NativeXAudio2;
                    SetAudioRouteState("XAudio2", ResolveFallbackAudioRouteBadge(decision));
                }
            }
            else
            {
                decision = !allowExternalRoutes
                    ? new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2")
                    : _audioRouter.Decide(routeRequest);
                if (!string.IsNullOrEmpty(decision.FallbackReason))
                    SafeLog($"[audio-route] {decision.FallbackReason}");

                if (allowExternalRoutes && decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                {
                    var winrt = new WinRtDolbyAudioBackend(msg => SafeLog("[audio-route] " + msg));
                    Action<string> startupLog = msg => SafeLog("[audio-route] WinRT 启动提示: " + msg);
                    winrt.Faulted += startupLog;
                    var ok = winrt.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                    winrt.Faulted -= startupLog;
                    if (ok && TryCommitExternalBackend(
                        winrt,
                        AudioRouteKind.WinRtDolbyAtmos,
                        version,
                        msg => OnExternalBackendFaulted(winrt, version, msg),
                        attachRawTap: false,
                        requireNormalSpeed: false,
                        out _))
                    {
                        activatedBackend = winrt;
                        SetAudioRouteState("Dolby Atmos (WinRT)", decision.StatusBadge);
                    }
                    else
                    {
                        winrt.Dispose();
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                            return;
                        decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
                        SafeLog("[audio-route] " + decision.FallbackReason);
                    }
                }

                if (activatedBackend == null)
                {
                    lock (_gate) _activeRouteKind = AudioRouteKind.NativeXAudio2;
                    SetAudioRouteState("XAudio2", ResolveFallbackAudioRouteBadge(decision));
                }
            }

            bool isRouteB = _activeRouteKind == AudioRouteKind.WinRtDolbyAtmos;
            bool needFlyleafAudio = !isRouteB;

            if (!mediaOpened)
            {
                SyncFlyleafAudioEnabled(needFlyleafAudio);

                var openDefaultAudio = !source.HasSeparateAudio && needFlyleafAudio;
                var openArgs = _player.Open(
                    source.VideoUrl,
                    defaultPlaylistItem: true,
                    defaultVideo: true,
                    defaultAudio: openDefaultAudio,
                    defaultSubtitles: false,
                    forceSubtitles: false);

                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    StopExternalBackend();
                    return;
                }

                if (!openArgs.Success)
                {
                    StopExternalBackend();
                    FailLoad(openArgs.Error ?? "打开媒体源失败");
                    return;
                }
            }

            if (source.HasSeparateAudio && needFlyleafAudio && !flyleafAudioOpened)
            {
                var extAudio = BuildExternalAudioStream(source, options);
                var audioArgs = _player.Open(extAudio, resync: false, defaultAudio: true);
                if (!audioArgs.Success)
                {
                    lock (_gate) _optionFailures.Add("ExternalAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                    SafeLog("[flyleaf] 外挂音轨打开失败: " + audioArgs.Error);
                }
            }

            RefreshAudioTrackIds();

            bool canStart;
            double commitVolume;
            bool commitMute;
            double commitSpeed;
            lock (_gate)
            {
                canStart = !_disposed && version == Volatile.Read(ref _loadVersion) && !ct.IsCancellationRequested;
                if (canStart)
                {
                    _fileLoaded = true;
                    _fileEnded = false;
                    _endReason = PlaybackEndReason.Unknown;
                    _endError = 0;
                    _lastError = null;
                    _buffering = true;
                    _pendingPlaybackRestart = true;
                    _externalAudioTrackDisabled = false;
                }
                commitVolume = _volume;
                commitMute = _mute;
                commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
            }

            if (!canStart)
            {
                StopExternalBackend();
                return;
            }

            SafeInvoke(() => FileLoaded?.Invoke());
            SafeInvoke(() => VideoReconfig?.Invoke());

            var startMs = FlyleafOptionsBuilder.ShouldApplyStartSeconds(options.StartSeconds) && !source.IsLive
                ? (int)Math.Round(options.StartSeconds * 1000.0)
                : 0;

            _player.Speed = _activeRouteKind == AudioRouteKind.WasapiExclusivePassthrough ? 1.0 : commitSpeed;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
            _player.Audio.Mute = commitMute;
            if (activatedBackend != null)
            {
                // 起播阶段先保持外部音频暂停；路由 B 非精确起播等待视频关键帧就绪后单次对齐，避免双次 Seek
                activatedBackend.Pause();
                if (startMs > 0 && ShouldPreSeekExternalBackend(_activeRouteKind, options.StartSeekExact, source.IsLive))
                    activatedBackend.Seek(options.StartSeconds);
                activatedBackend.SetVolume(commitVolume);
                activatedBackend.SetMute(commitMute);
                activatedBackend.SetPlaybackRate(_player.Speed > 0 ? _player.Speed : 1.0);
                _seekCoordinator.OnOpenStartSeek(hasExternalBackend: true, startMs);
            }
            else if (startMs > 0)
            {
                _seekCoordinator.OnOpenStartSeek(hasExternalBackend: false, startMs);
            }

            if (startMs > 0)
            {
                if (options.StartSeekExact && !_player.IsLive)
                    _player.SeekAccurate(startMs);
                else
                    _player.Seek(startMs);
            }

            _player.Play();

            // PlaybackRestart 不在此处同步早发，改由 OnBufferingCompleted（首帧/缓冲就绪）或暂停恢复时发射
            EmitSnapshot();
        }
        catch (OperationCanceledException)
        {
            StopExternalBackend();
        }
        catch (Exception ex)
        {
            StopExternalBackend();
            if (_disposed || version != Volatile.Read(ref _loadVersion)) return;
            FailLoad(ex.Message);
        }
        finally
        {
            if (entered)
                ReleaseRouteGate();
        }
    }

    private void ReleaseRouteGate()
        => _routeLifecycle.ReleaseGateAndFinalize(
            () => _disposed,
            () => Volatile.Read(ref _loadVersion),
            PerformStopUnderGate,
            PerformDisposeUnderGate,
            DrainRetiredLoadCts);

    private void PerformStopUnderGate()
    {
        _seekCoordinator.ClearUserPaused();
        StopExternalBackend(stopPlayerFirst: true);
        lock (_gate)
        {
            _currentSource = null;
            _currentOptions = null;
            _currentRouteRequest = null;
            _fileLoaded = false;
            _fileEnded = true;
            _buffering = false;
            _pendingPlaybackRestart = false;
            _externalAudioTrackDisabled = false;
            _endReason = PlaybackEndReason.Stop;
            _endError = 0;
            _lastError = null;
        }
        EmitSnapshot();
    }

    private void PerformDisposeUnderGate()
    {
        try { UnhookPlayerEvents(); } catch { }
        try { StopExternalBackend(stopPlayerFirst: true); } catch { }
        try { _player.Dispose(); } catch { }
    }

    private void FailLoad(string error)
    {
        lock (_gate)
        {
            _fileLoaded = false;
            _fileEnded = true;
            _buffering = false;
            _endReason = PlaybackEndReason.Error;
            _endError = -1;
            _lastError = error;
        }
        var info = new PlaybackEndInfo(PlaybackEndReason.Error, -1, PlaybackEndReasonText.Describe(PlaybackEndReason.Error), error);
        SafeLog("[flyleaf] 加载失败: " + error);
        SafeInvoke(() => EndFile?.Invoke(info));
        EmitSnapshot();
    }

    public void Play() => SetPause(false);

    public void Pause() => SetPause(true);

    public void SetPause(bool paused)
    {
        if (_disposed) return;
        try
        {
            if (paused)
            {
                _seekCoordinator.OnUserPaused();
                Volatile.Read(ref _externalBackend)?.Pause();
                _player.Pause();
            }
            else
            {
                var ext = Volatile.Read(ref _externalBackend);
                bool buffering;
                lock (_gate) buffering = _buffering;
                bool resumeExtNow = _seekCoordinator.OnUserResumed(_player.Status == Status.Playing, buffering);
                if (ext != null && resumeExtNow)
                    AlignExternalAudioAndPlay(ext);
                _player.Play();
            }
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetPause 异常: " + ex.Message);
        }
    }

    public void Seek(double seconds, bool exact = false)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0) return;
        var ms = (int)Math.Clamp(Math.Round(seconds * 1000.0), 0, int.MaxValue);
        try
        {
            var status = _player.Status;
            // 非可播/未就绪态下 Flyleaf 内部会静默丢弃 Seek 且不会发 SeekStarted；
            // 若在此登记 pending seek，后续 OnBufferingCompleted 会被永久当成 stale 吞掉。
            if (!IsSeekablePlayerState(status, _player.CanPlay))
                return;

            var ext = Volatile.Read(ref _externalBackend);
            var (_, pauseExternal) = _seekCoordinator.OnSeekRequested(
                hasExternalBackend: ext != null,
                isPlayerPlaying: status == Status.Playing,
                trackPendingSeek: true,
                targetMs: ms);
            if (ext != null && pauseExternal)
            {
                ext.Pause();
                // 路由 B 非精确关键帧跳转：只暂停外部后端，待视频落位 OnBufferingCompleted 拿到真实 videoTicks 后单次对齐
                if (ShouldPreSeekExternalBackend(_activeRouteKind, exact, _player.IsLive))
                    ext.Seek(seconds);
            }
            if (exact && !_player.IsLive) _player.SeekAccurate(ms);
            else _player.Seek(ms);
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] Seek 异常: " + ex.Message);
        }
    }

    public void SetSpeed(double rate)
    {
        if (_disposed || !double.IsFinite(rate) || rate <= 0) return;
        try
        {
            // 路由 C（WASAPI IEC 61937 源码直通）压缩比特流不支持变速，切至非 1.0x 时自动热降级至路由 B/A
            bool shouldDowngrade;
            lock (_gate)
            {
                _desiredSpeed = rate;
                shouldDowngrade = _activeRouteKind == AudioRouteKind.WasapiExclusivePassthrough && Math.Abs(rate - 1.0) > 0.01;
            }

            if (shouldDowngrade)
            {
                var version = Volatile.Read(ref _loadVersion);
                SafeLog($"[audio-route] 源码直通模式不支持 {rate:0.##}x 倍速，自动热降级至本地解码");
                _ = Task.Run(() => HotDowngradeExternalAudio(
                    version,
                    $"倍速切换至 {rate:0.##}x（源码直通仅支持 1.0x）",
                    allowRouteB: true,
                    targetRate: rate));
                return;
            }

            if (Volatile.Read(ref _hotDowngradeInProgress) != 0)
            {
                EmitSnapshot();
                return;
            }

            _player.Speed = rate;
            Volatile.Read(ref _externalBackend)?.SetPlaybackRate(rate);
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetSpeed 异常: " + ex.Message);
        }
    }

    public void SetVolume(double volume)
    {
        var clamped = Math.Clamp(volume, 0, 100);
        bool mute;
        lock (_gate)
        {
            _volume = clamped;
            mute = _mute;
        }
        if (_disposed) return;
        try
        {
            _player.Audio.Volume = (int)Math.Round(clamped);
            _player.Audio.Mute = mute;
            Volatile.Read(ref _externalBackend)?.SetVolume(clamped);
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetVolume 异常: " + ex.Message);
        }
    }

    public void SetMute(bool mute)
    {
        bool effectiveExternalMute;
        lock (_gate)
        {
            _mute = mute;
            effectiveExternalMute = mute || _externalAudioTrackDisabled;
        }
        if (_disposed) return;
        try
        {
            _player.Audio.Mute = mute;
            Volatile.Read(ref _externalBackend)?.SetMute(effectiveExternalMute);
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetMute 异常: " + ex.Message);
        }
    }

    public bool SetAudioTrack(int trackId)
    {
        if (_disposed) return false;
        try
        {
            AudioRouteKind routeKind;
            bool extClockActive;
            bool userMute;
            lock (_gate)
            {
                routeKind = _activeRouteKind;
                extClockActive = _externalAudioClock is { IsActive: true } || _externalBackend != null;
                userMute = _mute;
            }

            var action = ResolveSetAudioTrackAction(routeKind, extClockActive, trackId);

            if (action == SetAudioTrackAction.MuteExternal)
            {
                var ext = Volatile.Read(ref _externalBackend);
                // 路由 B 禁轨时仅静音而不暂停 WinRT 会话，避免冻结外部主时钟与视频画面
                lock (_gate) _externalAudioTrackDisabled = true;
                ext?.SetMute(true);
                EmitSnapshot();
                return true;
            }

            if (action == SetAudioTrackAction.UnmuteExternal)
            {
                var ext = Volatile.Read(ref _externalBackend);
                lock (_gate) _externalAudioTrackDisabled = false;
                ext?.SetMute(userMute);
                if (!_seekCoordinator.UserPaused && _player.Status == Status.Playing)
                    ext?.Play();
                EmitSnapshot();
                return true;
            }

            if (action == SetAudioTrackAction.TeardownPassthroughAndDisableAudio)
            {
                // 契约（方案 A）：Route C（WASAPI 独占直通）禁用音轨为单向退回原生 Flyleaf 音频路径。
                // 停止并释放独占后端后 _activeRouteKind 回到 NativeXAudio2；后续 SetAudioTrack(0) 将走原生启用逻辑，不再尝试假恢复直通。
                bool wasPlaying = _player.Status == Status.Playing;
                if (wasPlaying)
                    try { _player.Pause(); } catch { }
                StopExternalBackend(stopPlayerFirst: false);
                lock (_gate)
                {
                    _externalAudioTrackDisabled = true;
                    _activeAudioRoute = "XAudio2";
                    _audioRouteBadge = null;
                }
                _player.Audio.Enabled = false;
                if (wasPlaying && !_seekCoordinator.UserPaused)
                    try { _player.Play(); } catch { }
                EmitSnapshot();
                return true;
            }

            if (action == SetAudioTrackAction.Reject)
                return false;

            if (trackId < 0)
            {
                lock (_gate) _externalAudioTrackDisabled = false;
                _player.Audio.Enabled = false;
                EmitSnapshot();
                return true;
            }

            AudioStream? target = null;
            if (_player.Audio.Streams is { } embedded)
            {
                foreach (var s in embedded)
                    if (s.StreamIndex == trackId) { target = s; break; }
            }
            if (target == null && !_player.AudioDemuxer.Disposed && _player.AudioDemuxer.AudioStreams is { } externalStreams)
            {
                foreach (var s in externalStreams)
                    if (s.StreamIndex == trackId) { target = s; break; }
            }

            if (target != null)
            {
                bool wasPlaying = _player.Status == Status.Playing;
                bool needRestart = !_player.Audio.IsOpened && wasPlaying;
                if (needRestart) _player.Pause();
                lock (_gate) _externalAudioTrackDisabled = false;
                _player.Audio.Enabled = true;
                var res = _player.Open(target, resync: true);
                if (needRestart && !_seekCoordinator.UserPaused) _player.Play();
                RefreshAudioTrackIds();
                EmitSnapshot();
                return res.Success || _player.Audio.IsOpened;
            }

            // 外挂 DASH 音轨在 SetAudioTrack(-1)（含从 Route C 单向退回原生）后已被禁用或释放，从当前源按原生 Flyleaf 音轨重开
            PlaybackMediaSource? source;
            PlaybackLoadOptions? options;
            lock (_gate)
            {
                source = _currentSource;
                options = _currentOptions;
            }
            if (source is { HasSeparateAudio: true } && options != null)
            {
                bool wasPlaying = _player.Status == Status.Playing;
                if (wasPlaying) _player.Pause();
                lock (_gate) _externalAudioTrackDisabled = false;
                _player.Audio.Enabled = true;
                var extAudio = BuildExternalAudioStream(source, options);
                var res = _player.Open(extAudio, resync: true, defaultAudio: true, streamIndex: trackId);
                if (!res.Success)
                    _player.Open(BuildExternalAudioStream(source, options), resync: true, defaultAudio: true);
                if (wasPlaying && !_seekCoordinator.UserPaused) _player.Play();
                RefreshAudioTrackIds();
                EmitSnapshot();
                return _player.Audio.IsOpened;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> SwitchExternalAudioAsync(
        string audioUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int sampleRate = 48_000,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(audioUrl) || cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);

        var version = Volatile.Read(ref _loadVersion);
        return Task.Run(() => SwitchExternalAudioCore(
            audioUrl,
            originalAudioUrl,
            audioTrackId,
            audioCodecs,
            sampleRate,
            version,
            cancellationToken), cancellationToken);
    }

    private bool SwitchExternalAudioCore(
        string audioUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int sampleRate,
        int version,
        CancellationToken cancellationToken)
    {
        bool entered = false;
        try
        {
            while (!entered)
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion) || cancellationToken.IsCancellationRequested)
                    return false;
                entered = _routeLifecycle.WaitForGate(50);
            }

            if (_disposed || version != Volatile.Read(ref _loadVersion) || cancellationToken.IsCancellationRequested)
                return false;

            PlaybackMediaSource? currentSource;
            PlaybackLoadOptions? options;
            bool fileLoaded;
            lock (_gate)
            {
                currentSource = _currentSource;
                options = _currentOptions;
                fileLoaded = _fileLoaded;
            }

            if (options == null || !CanHotSwitchExternalAudio(
                    _disposed,
                    fileLoaded,
                    currentSource,
                    _player.Status,
                    _player.Video.IsOpened,
                    audioUrl))
            {
                return false;
            }

            var newSource = WithSwitchedAudio(
                currentSource!,
                audioUrl,
                originalAudioUrl,
                audioTrackId,
                audioCodecs,
                sampleRate);

            bool wasPlaying = _player.Status == Status.Playing;
            long curTicks = Math.Max(0, _player.CurTime);
            double curSec = curTicks / 10_000_000.0;
            double effRate = ReadDesiredSpeed(null);
            double initVolume;
            bool initMute;
            lock (_gate)
            {
                initVolume = _volume;
                initMute = _mute;
            }

            var activeLoadCt = ReadActiveLoadToken();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activeLoadCt);
            var ct = linkedCts.Token;

            var routeRequest = new AudioRouteRequest
            {
                AudioTrackId = audioTrackId,
                AudioCodecs = audioCodecs,
                SampleRate = sampleRate > 0 ? sampleRate : 48_000,
                PlaybackRate = effRate,
                IsLive = false,
                PassthroughEnabled = Svc.Settings.EnableDolbyPassthrough,
                WinRtAtmosEnabled = Svc.Settings.EnableWinRtDolbyAtmos,
                ProxyAudioUrl = newSource.AudioUrl,
                OriginalAudioUrl = newSource.OriginalAudioUrl,
                Referrer = options.Referrer ?? FlyleafOptionsBuilder.DefaultReferrer,
                UserAgent = options.UserAgent ?? FlyleafOptionsBuilder.DefaultUserAgent,
                PlayCacheDisabled = PlaybackCacheService.Instance.IsDisabled,
            };

            IAudioSinkBackend? activatedBackend = null;
            bool flyleafAudioOpened = false;
            bool pausedAndStoppedOld = false;
            bool preWarmedWinRt = false;
            AudioRouteDecision decision;

            if (routeRequest.PassthroughEnabled && AudioSinkRouter.IsDolbyEac3(routeRequest))
            {
                if (wasPlaying)
                    _player.Pause();
                // 仅停用并释放外置音频后端，绝不调用 _player.Stop()，保持视频解码器与渲染器不断开
                StopExternalBackend(stopPlayerFirst: false);
                pausedAndStoppedOld = true;

                if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                    return false;

                var extAudio = BuildExternalAudioStream(newSource, options);
                var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                if (audioArgs.Success)
                {
                    flyleafAudioOpened = true;
                    var probedStream = _player.Audio.Stream;
                    int probedSampleRate = probedStream?.SampleRate > 0 ? probedStream.SampleRate : _player.Audio.SampleRate;
                    int probedChannels = probedStream?.Channels > 0 ? probedStream.Channels : _player.Audio.Channels;
                    string? probedCodec = !string.IsNullOrWhiteSpace(probedStream?.Codec) ? probedStream.Codec : _player.Audio.Codec;
                    var probedCodecId = probedStream?.CodecID ?? AVCodecID.None;

                    if (probedCodecId != AVCodecID.None && probedCodecId != AVCodecID.Eac3)
                    {
                        SafeLog($"[audio-route] 热切换实测音频编码 {probedCodecId} 非 E-AC-3，禁用 WASAPI 直通");
                        routeRequest = routeRequest with
                        {
                            PassthroughEnabled = false,
                            SampleRate = probedSampleRate > 0 ? probedSampleRate : routeRequest.SampleRate,
                            Channels = probedChannels > 0 ? probedChannels : routeRequest.Channels,
                            AudioCodecs = probedCodec ?? routeRequest.AudioCodecs,
                        };
                    }
                    else
                    {
                        routeRequest = routeRequest with
                        {
                            SampleRate = probedSampleRate > 0 ? probedSampleRate : routeRequest.SampleRate,
                            Channels = probedChannels > 0 ? probedChannels : routeRequest.Channels,
                            AudioCodecs = probedCodec ?? routeRequest.AudioCodecs,
                        };
                    }
                }
                else
                {
                    SafeLog("[audio-route] 热切换外挂音轨探测失败，跳过 WASAPI 直通: " + audioArgs.Error);
                    routeRequest = routeRequest with { PassthroughEnabled = false };
                }

                decision = _audioRouter.Decide(routeRequest);
                if (!string.IsNullOrEmpty(decision.FallbackReason))
                    SafeLog($"[audio-route] {decision.FallbackReason}");

                if (decision.Route == AudioRouteKind.WasapiExclusivePassthrough && flyleafAudioOpened)
                {
                    var wasapi = new WasapiExclusiveDolbyBackend();
                    Action<string> startupLog = msg => SafeLog("[audio-route] WASAPI 热切换启动提示: " + msg);
                    wasapi.Faulted += startupLog;
                    var ok = wasapi.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                    wasapi.Faulted -= startupLog;
                    if (ok && TryCommitExternalBackend(
                        wasapi,
                        AudioRouteKind.WasapiExclusivePassthrough,
                        version,
                        msg => OnExternalBackendFaulted(wasapi, version, msg),
                        attachRawTap: true,
                        requireNormalSpeed: true,
                        out _))
                    {
                        activatedBackend = wasapi;
                    }
                    else
                    {
                        wasapi.Dispose();
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                            return false;
                        SafeLog("[audio-route] WASAPI 独占直通热切换失败或倍速已变更，尝试降级至路由 B/A");
                        routeRequest = routeRequest with { PassthroughEnabled = false, PlaybackRate = ReadDesiredSpeed(null) };
                        decision = _audioRouter.Decide(routeRequest);
                    }
                }

                if (activatedBackend == null && decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                {
                    var winrt = PrepareWinRtBackendForHotSwitch(
                        routeRequest,
                        curSec,
                        initVolume,
                        initMute,
                        ReadDesiredSpeed(null),
                        version,
                        ct);
                    if (winrt != null && TryCommitExternalBackend(
                        winrt,
                        AudioRouteKind.WinRtDolbyAtmos,
                        version,
                        msg => OnExternalBackendFaulted(winrt, version, msg),
                        attachRawTap: false,
                        requireNormalSpeed: false,
                        out _))
                    {
                        // 直接关闭内部音频解码/输出，绝不调用 SyncFlyleafAudioEnabled（它会 Stop 视频）
                        _player.Audio.Enabled = false;
                        flyleafAudioOpened = false;
                        activatedBackend = winrt;
                        preWarmedWinRt = true;
                    }
                    else
                    {
                        winrt?.Dispose();
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                            return false;
                        decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
                        SafeLog("[audio-route] " + decision.FallbackReason);
                    }
                }
            }
            else
            {
                decision = _audioRouter.Decide(routeRequest);
                if (!string.IsNullOrEmpty(decision.FallbackReason))
                    SafeLog($"[audio-route] {decision.FallbackReason}");

                if (decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                {
                    // 先在后台预热新 WinRT 后端并完成 Seek(cur) 就绪，期间保持原音轨/视频平稳播放不冻结主时钟
                    var warmSec = curSec;
                    var winrt = PrepareWinRtBackendForHotSwitch(
                        routeRequest,
                        warmSec,
                        initVolume,
                        initMute,
                        effRate,
                        version,
                        ct);
                    if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                    {
                        winrt?.Dispose();
                        return false;
                    }

                    wasPlaying = wasPlaying || _player.Status == Status.Playing;
                    if (wasPlaying)
                        _player.Pause();
                    StopExternalBackend(stopPlayerFirst: false);
                    pausedAndStoppedOld = true;

                    if (winrt != null)
                    {
                        var handoffSec = Math.Max(0, _player.CurTime) / 10_000_000.0;
                        if (Math.Abs(handoffSec - warmSec) > 0.35)
                        {
                            var aligned = winrt.SeekAndWaitReadyAsync(handoffSec, TimeSpan.FromMilliseconds(1000), ct)
                                .GetAwaiter().GetResult();
                            if (!aligned && !ct.IsCancellationRequested)
                                SafeLog($"[audio-route] WinRT 热切换衔接微调 Seek 超时(target={handoffSec:0.###}s)");
                        }
                        curSec = handoffSec;

                        if (TryCommitExternalBackend(
                            winrt,
                            AudioRouteKind.WinRtDolbyAtmos,
                            version,
                            msg => OnExternalBackendFaulted(winrt, version, msg),
                            attachRawTap: false,
                            requireNormalSpeed: false,
                            out _))
                        {
                            _player.Audio.Enabled = false;
                            activatedBackend = winrt;
                            preWarmedWinRt = true;
                        }
                        else
                        {
                            winrt.Dispose();
                            if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                                return false;
                            decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 切换提交未通过，已自动回退至原生解码");
                            SafeLog("[audio-route] " + decision.FallbackReason);
                        }
                    }
                    else
                    {
                        decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
                        SafeLog("[audio-route] " + decision.FallbackReason);
                    }
                }
            }

            if (!pausedAndStoppedOld)
            {
                if (wasPlaying)
                    _player.Pause();
                StopExternalBackend(stopPlayerFirst: false);
            }

            if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
            {
                if (activatedBackend != null)
                    StopExternalBackend(stopPlayerFirst: false);
                return false;
            }

            double commitVolume;
            bool commitMute;
            double commitSpeed;
            if (activatedBackend == null)
            {
                // 切入或降级至路由 A：直接 Open(ExternalAudioStream)（内部会调用 Audio.SetEnabled(true) 并 ReSync），
                // 避免手动置 Audio.Enabled = true 触发 Enable() 打开旧音轨与重复 Play()。
                if (!flyleafAudioOpened)
                {
                    var extAudio = BuildExternalAudioStream(newSource, options);
                    var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                    if (!audioArgs.Success)
                    {
                        lock (_gate) _optionFailures.Add("HotSwitchAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                        SafeLog("[audio-route] 热切换外挂音轨打开失败: " + audioArgs.Error);
                        return false;
                    }
                }

                lock (_gate)
                {
                    _activeRouteKind = AudioRouteKind.NativeXAudio2;
                    _currentSource = newSource;
                    _currentRouteRequest = routeRequest;
                    _externalAudioTrackDisabled = false;
                    commitVolume = _volume;
                    commitMute = _mute;
                    commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                }

                _player.Speed = commitSpeed;
                _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                _player.Audio.Mute = commitMute;
                RefreshAudioTrackIds();

                var (routeName, badge) = ResolveAudioRouteState(AudioRouteKind.NativeXAudio2, decision);
                SetAudioRouteState(routeName, badge);
                SafeLog($"[audio-route] 已热切换音轨至路由 A ({routeName}): track={audioTrackId} cur={curSec:0.###}s");

                if (wasPlaying && !_seekCoordinator.UserPaused && !_disposed && version == Volatile.Read(ref _loadVersion))
                    _player.Play();
                return true;
            }

            AudioRouteKind committedRoute;
            lock (_gate)
            {
                committedRoute = _activeRouteKind;
                _currentSource = newSource;
                _currentRouteRequest = routeRequest;
                _externalAudioTrackDisabled = false;
                commitVolume = _volume;
                commitMute = _mute;
                commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
            }

            double appliedRate = committedRoute == AudioRouteKind.WasapiExclusivePassthrough ? 1.0 : commitSpeed;
            _player.Speed = appliedRate;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
            _player.Audio.Mute = commitMute;

            activatedBackend.Pause();
            activatedBackend.SetVolume(commitVolume);
            activatedBackend.SetMute(commitMute);
            activatedBackend.SetPlaybackRate(appliedRate);
            if (!preWarmedWinRt && curSec > 0)
                activatedBackend.Seek(curSec);

            RefreshAudioTrackIds();
            var (extRouteName, extBadge) = ResolveAudioRouteState(committedRoute, decision);
            SetAudioRouteState(extRouteName, extBadge);
            SafeLog($"[audio-route] 已热切换音轨至 {extRouteName}: track={audioTrackId} cur={curSec:0.###}s");

            if (wasPlaying && !_seekCoordinator.UserPaused && !_disposed && version == Volatile.Read(ref _loadVersion))
            {
                _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                _player.Play();
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SafeLog("[audio-route] 热切换音轨异常: " + ex.Message);
            return false;
        }
        finally
        {
            if (entered)
                ReleaseRouteGate();
        }
    }

    private WinRtDolbyAudioBackend? PrepareWinRtBackendForHotSwitch(
        AudioRouteRequest routeRequest,
        double warmTargetSec,
        double volume,
        bool mute,
        double rate,
        int version,
        CancellationToken ct)
    {
        var winrt = new WinRtDolbyAudioBackend(msg => SafeLog("[audio-route] " + msg));
        Action<string> startupLog = msg => SafeLog("[audio-route] WinRT 热切换启动提示: " + msg);
        winrt.Faulted += startupLog;
        bool ok;
        try
        {
            ok = winrt.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
        }
        finally
        {
            winrt.Faulted -= startupLog;
        }

        if (!ok || _disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
        {
            winrt.Dispose();
            return null;
        }

        winrt.Pause();
        winrt.SetVolume(volume);
        winrt.SetMute(mute);
        winrt.SetPlaybackRate(rate);

        if (warmTargetSec > 0.05)
        {
            var ready = winrt.SeekAndWaitReadyAsync(warmTargetSec, TimeSpan.FromMilliseconds(2500), ct)
                .GetAwaiter().GetResult();
            if (!ready && !ct.IsCancellationRequested)
                SafeLog($"[audio-route] WinRT 热切换预缓冲超时(target={warmTargetSec:0.###}s)，继续原子切换");
        }

        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
        {
            winrt.Dispose();
            return null;
        }

        return winrt;
    }

    public void Stop()
    {
        var stopVersion = Interlocked.Increment(ref _loadVersion);
        CancellationTokenSource? cts;
        lock (_gate) cts = _loadCts;
        try { cts?.Cancel(); } catch { }
        if (_disposed) return;

        try
        {
            _routeLifecycle.StopWithGate(
                stopVersion,
                TimeSpan.FromSeconds(5),
                () => _disposed,
                () => Volatile.Read(ref _loadVersion),
                PerformStopUnderGate,
                PerformDisposeUnderGate,
                DrainRetiredLoadCts,
                SafeLog);
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] Stop 异常: " + ex.Message);
        }
    }

    public long ReadEstimatedFrameNumber()
    {
        if (_disposed) return -1;
        try { return _player.Video.FramesPresented; }
        catch { return -1; }
    }

    public IReadOnlyList<PlaybackTrackInfo> GetTracks()
    {
        if (_disposed) return Array.Empty<PlaybackTrackInfo>();
        var list = new List<PlaybackTrackInfo>();
        try
        {
            var seenAudio = new HashSet<int>();
            var currentAudioIdx = _player.Audio.StreamIndex;
            if (_player.Audio.Streams is { } audioStreams)
            {
                foreach (var s in audioStreams)
                {
                    if (!seenAudio.Add(s.StreamIndex)) continue;
                    list.Add(new PlaybackTrackInfo(
                        s.StreamIndex,
                        "audio",
                        s.Title,
                        s.Language?.ToString(),
                        _player.Audio.Enabled && s.StreamIndex == currentAudioIdx));
                }
            }
            if (!_player.AudioDemuxer.Disposed && _player.AudioDemuxer.AudioStreams is { } extAudioStreams)
            {
                foreach (var s in extAudioStreams)
                {
                    if (!seenAudio.Add(s.StreamIndex)) continue;
                    list.Add(new PlaybackTrackInfo(
                        s.StreamIndex,
                        "audio",
                        s.Title,
                        s.Language?.ToString(),
                        _player.Audio.Enabled && s.StreamIndex == currentAudioIdx));
                }
            }
            if (seenAudio.Count == 0 && _activeRouteKind == AudioRouteKind.WinRtDolbyAtmos && _externalAudioClock is { IsActive: true })
            {
                bool disabled;
                lock (_gate) disabled = _externalAudioTrackDisabled;
                list.Add(new PlaybackTrackInfo(0, "audio", _activeAudioRoute, null, !disabled));
            }

            var currentVideoIdx = _player.Video.StreamIndex;
            if (_player.Video.Streams is { } videoStreams)
            {
                foreach (var s in videoStreams)
                {
                    list.Add(new PlaybackTrackInfo(
                        s.StreamIndex,
                        "video",
                        s.Title,
                        s.Language?.ToString(),
                        s.StreamIndex == currentVideoIdx));
                }
            }
        }
        catch { }
        return list;
    }

    internal void SetAudioRouteState(string routeName, string? badge)
    {
        lock (_gate)
        {
            _activeAudioRoute = routeName;
            _audioRouteBadge = badge;
        }
        EmitSnapshot();
    }

    private void HookPlayerEvents()
    {
        _player.PlaybackStopped += OnPlaybackStopped;
        _player.SeekStarted += OnSeekStarted;
        _player.BufferingStarted += OnBufferingStarted;
        _player.BufferingCompleted += OnBufferingCompleted;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _player.Audio.PropertyChanged += OnAudioPropertyChanged;
        _player.Video.PropertyChanged += OnVideoPropertyChanged;
    }

    private void UnhookPlayerEvents()
    {
        _player.ExternalClockResyncHandler = null;
        _player.PlaybackStopped -= OnPlaybackStopped;
        _player.SeekStarted -= OnSeekStarted;
        _player.BufferingStarted -= OnBufferingStarted;
        _player.BufferingCompleted -= OnBufferingCompleted;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player.Audio.PropertyChanged -= OnAudioPropertyChanged;
        _player.Video.PropertyChanged -= OnVideoPropertyChanged;
    }

    private void OnSeekStarted(object? sender, int ms)
    {
        if (_disposed) return;
        _seekCoordinator.OnSeekStarted(ms);
    }

    private bool HandleExternalClockResyncRequest(long videoPositionTicks)
    {
        if (_disposed || videoPositionTicks < 0 || _player.IsLive) return false;
        if (_seekCoordinator.UserPaused || _seekCoordinator.HasPendingSeekStart) return false;
        if (_player.Status != Status.Playing) return false;
        if (Volatile.Read(ref _externalBackend) is not WinRtDolbyAudioBackend winrt) return false;
        if (Interlocked.CompareExchange(ref _externalResyncInFlight, 1, 0) != 0) return true;

        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed || _seekCoordinator.UserPaused || _player.Status != Status.Playing)
                    return;
                if (!ReferenceEquals(Volatile.Read(ref _externalBackend), winrt))
                    return;
                long audioTicks = winrt.Clock.GetPositionTicks();
                long diffMs = (videoPositionTicks - audioTicks) / 10_000L;
                double targetSec = Math.Max(0, videoPositionTicks) / 10_000_000.0;
                SafeLog($"[audio-route] 运行中音画偏差过大触发再同步: videoMs={videoPositionTicks / 10_000L}, audioMs={audioTicks / 10_000L}, diffMs={diffMs}");
                winrt.Seek(targetSec);
                winrt.Play();
            }
            catch (Exception ex)
            {
                SafeLog("[audio-route] 运行中再同步异常: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _externalResyncInFlight, 0);
            }
        });
        return true;
    }

    private void OnPlaybackStopped(object? sender, PlaybackStoppedArgs e)
    {
        if (_disposed) return;

        var status = _player.Status;
        if (status == Status.Opening || Volatile.Read(ref _loadVersion) != Volatile.Read(ref _activeMediaLoadVersion))
            return;

        // Flyleaf 暂停时 PlayThread 正常退出也会触发 PlaybackStopped，不能误报为播放结束
        if (e.Success && string.IsNullOrEmpty(e.Error) && status == Status.Paused)
        {
            lock (_gate) _buffering = false;
            EmitSnapshot();
            return;
        }

        PlaybackEndReason reason;
        if (!e.Success || !string.IsNullOrEmpty(e.Error))
            reason = PlaybackEndReason.Error;
        else if (status == Status.Ended)
            reason = PlaybackEndReason.Eof;
        else
            reason = PlaybackEndReason.Stop;

        if (reason is PlaybackEndReason.Eof or PlaybackEndReason.Error)
            StopExternalBackend(stopPlayerFirst: false);

        int endError = reason == PlaybackEndReason.Error ? -1 : 0;
        lock (_gate)
        {
            _fileEnded = true;
            _buffering = false;
            _endReason = reason;
            _endError = endError;
            _lastError = e.Error;
        }

        var info = new PlaybackEndInfo(reason, endError, PlaybackEndReasonText.Describe(reason), e.Error);
        SafeInvoke(() => EndFile?.Invoke(info));
        EmitSnapshot();
    }

    private void OnBufferingStarted(object? sender, EventArgs e)
    {
        if (_disposed) return;
        lock (_gate)
        {
            _buffering = true;
            _pendingPlaybackRestart = true;
        }
        var ext = Volatile.Read(ref _externalBackend);
        if (_seekCoordinator.OnBufferingStarted(ext != null, _player.Status == Status.Playing) && ext != null)
        {
            try { ext.Pause(); } catch { }
        }
        EmitSnapshot();
    }

    private void OnBufferingCompleted(object? sender, BufferingCompletedArgs e)
    {
        if (_disposed) return;
        bool isPlaying = _player.Status == Status.Playing;
        var (shouldResumeExternal, isStaleSeekCompletion) = _seekCoordinator.OnBufferingCompleted(e.Success, isPlaying);

        bool emitRestart = false;
        lock (_gate)
        {
            _buffering = isStaleSeekCompletion;
            if (e.Success && !isStaleSeekCompletion)
            {
                emitRestart = _pendingPlaybackRestart;
                _pendingPlaybackRestart = false;
            }
        }
        if (e.Success && !isStaleSeekCompletion)
        {
            if (shouldResumeExternal)
            {
                var ext = Volatile.Read(ref _externalBackend);
                if (ext != null)
                    AlignExternalAudioAndPlay(ext);
            }
            if (emitRestart)
                EmitPlaybackRestartAfterFirstFrame(_player.Video.FramesPresented, Volatile.Read(ref _loadVersion));
        }
        EmitSnapshot();
    }

    private void AlignExternalAudioAndPlay(IAudioSinkBackend ext)
    {
        if (ext is WinRtDolbyAudioBackend winrt)
        {
            long videoTicks = _player.CurTime;
            long audioTicks = winrt.Clock.GetPositionTicks();
            if (ShouldAlignExternalAudioOnBufferingCompleted(
                canSeekExternal: true,
                isLive: _player.IsLive,
                videoPositionTicks: videoTicks,
                audioPositionTicks: audioTicks,
                out var diffMs))
            {
                double videoSeconds = Math.Max(0, videoTicks) / 10_000_000.0;
                SafeLog($"[audio-route] 缓冲完成音画偏差对齐: videoMs={videoTicks / 10_000L}, audioMs={audioTicks / 10_000L}, diffMs={diffMs}");
                try { winrt.Seek(videoSeconds); } catch { }
            }
        }
        try { ext.Play(); } catch { }
    }

    private void EmitPlaybackRestartAfterFirstFrame(long presentedBaseline, int version)
    {
        if (_disposed || version != Volatile.Read(ref _loadVersion))
            return;

        if (_player.IsLive || !_player.Video.IsOpened || _player.Video.FramesPresented > presentedBaseline)
        {
            SafeInvoke(() => PlaybackRestart?.Invoke());
            return;
        }

        // OnBufferingCompleted 触发时 RenderPlay 已完成 HDR 交换链切换，等待紧随其后的 PresentPlay 送显首帧后再揭幕遮罩
        _ = Task.Run(async () =>
        {
            var deadline = Environment.TickCount64 + 300;
            while (!_disposed
                   && version == Volatile.Read(ref _loadVersion)
                   && _player.Status == Status.Playing
                   && Environment.TickCount64 < deadline)
            {
                if (_player.Video.FramesPresented > presentedBaseline)
                    break;
                try { await Task.Delay(10).ConfigureAwait(false); }
                catch { break; }
            }

            if (!_disposed && version == Volatile.Read(ref _loadVersion))
                SafeInvoke(() => PlaybackRestart?.Invoke());
        });
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName is nameof(Player.Status))
        {
            var status = _player.Status;
            bool emitRestart = false;
            lock (_gate)
            {
                var prev = _lastPlayerStatus;
                _lastPlayerStatus = status;
                if (status == Status.Playing)
                {
                    _fileEnded = false;
                    // 仅在“从暂停恢复且当前无在途缓冲”时发射 PlaybackRestart，避免起播/缓冲三处重叠发射
                    if (prev == Status.Paused && !_buffering)
                    {
                        emitRestart = true;
                        _pendingPlaybackRestart = false;
                    }
                }
            }
            if (emitRestart)
                SafeInvoke(() => PlaybackRestart?.Invoke());
            EmitSnapshot();
        }
        else if (e.PropertyName is nameof(Player.CurTime) or nameof(Player.Duration) or nameof(Player.Speed))
        {
            EmitSnapshot();
        }
    }

    private void OnAudioPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName is nameof(FlyleafLib.MediaPlayer.Audio.IsOpened) or nameof(FlyleafLib.MediaPlayer.Audio.StreamIndex) or nameof(FlyleafLib.MediaPlayer.Audio.Enabled))
            RefreshAudioTrackIds();
        EmitSnapshot();
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName is nameof(Video.Width) or nameof(Video.Height) or nameof(Video.IsOpened))
            SafeInvoke(() => VideoReconfig?.Invoke());
        EmitSnapshot();
    }

    private void RefreshAudioTrackIds()
    {
        try
        {
            var seen = new HashSet<int>();
            var ids = new List<int>();
            if (_player.Audio.Streams is { } streams)
            {
                foreach (var s in streams)
                    if (s.StreamIndex >= 0 && seen.Add(s.StreamIndex)) ids.Add(s.StreamIndex);
            }
            // 外挂 DASH 音轨挂载在 AudioDemuxer 上，不在 VideoDemuxer.AudioStreams 中
            if (!_player.AudioDemuxer.Disposed && _player.AudioDemuxer.AudioStreams is { } extStreams)
            {
                foreach (var s in extStreams)
                    if (s.StreamIndex >= 0 && seen.Add(s.StreamIndex)) ids.Add(s.StreamIndex);
            }
            if (ids.Count == 0 && _player.Audio.IsOpened && _player.Audio.StreamIndex >= 0)
                ids.Add(_player.Audio.StreamIndex);

            lock (_gate) _audioTrackIds = ids.ToArray();
        }
        catch { }
    }

    private PlaybackSnapshot BuildSnapshotLocked()
    {
        var curTicks = _player.CurTime;
        var durTicks = _player.Duration;
        var status = _player.Status;
        var audioOpened = _player.Audio.IsOpened;
        var externalActive = _externalAudioClock is { IsActive: true }
            || (_activeRouteKind == AudioRouteKind.WinRtDolbyAtmos && _externalBackend != null);
        var (effectiveAudioTrackIds, audioTrackId) = ResolveSnapshotAudioTracks(
            externalActive,
            _audioTrackIds,
            _player.Audio.Enabled,
            _player.Audio.StreamIndex,
            _externalAudioTrackDisabled);

        bool superResActive = false;
        bool trueHdrActive = false;
        try
        {
            superResActive = _player.Renderer?.SuperResolution ?? false;
            trueHdrActive = _player.Renderer?.TrueHDR ?? false;
        }
        catch { }

        return new PlaybackSnapshot
        {
            TimePos = curTicks >= 0 ? curTicks / 10_000_000.0 : double.NaN,
            Duration = durTicks > 0 ? durTicks / 10_000_000.0 : double.NaN,
            Paused = status == Status.Paused,
            PausedForCache = _buffering,
            EofReached = status == Status.Ended,
            CoreIdle = status != Status.Playing || _buffering,
            Speed = _player.Speed > 0 ? _player.Speed : 1.0,
            Volume = _volume,
            Mute = _mute,
            EstimatedFrameNumber = _player.Video.FramesPresented,
            TrackCount = effectiveAudioTrackIds.Length + (_player.Video.IsOpened ? 1 : 0),
            AudioTrackIds = effectiveAudioTrackIds,
            ContainerFps = _player.Video.FPS > 0 ? _player.Video.FPS : double.NaN,
            EstimatedVfFps = _player.Video.FPSCurrent > 0 ? _player.Video.FPSCurrent : double.NaN,
            CurrentAo = externalActive ? _activeAudioRoute : (audioOpened ? "xaudio2" : null),
            AudioTrackId = audioTrackId,
            VideoCodec = _player.Video.Codec,
            AudioCodec = _player.Audio.Codec,
            HwdecCurrent = _player.Video.HWAcceleration ? "d3d11va" : "no",
            CurrentVo = "flyleaf-d3d11-scrgb",
            FileLoaded = _fileLoaded,
            FileEnded = _fileEnded,
            EndReason = _endReason,
            EndError = _endError,
            EndReasonText = _fileEnded ? PlaybackEndReasonText.Describe(_endReason) : null,
            ErrorText = _fileEnded && _endError != 0 ? _lastError : null,
            ActiveAudioRoute = _activeAudioRoute,
            AudioRouteBadge = _audioRouteBadge,
            SuperResolutionActive = superResActive,
            TrueHdrActive = trueHdrActive,
        };
    }

    private void EmitSnapshot()
    {
        if (_disposed) return;
        var handler = SnapshotChanged;
        if (handler == null) return;
        PlaybackSnapshot snap;
        lock (_gate)
        {
            if (_disposed) return;
            snap = BuildSnapshotLocked();
        }
        SafeInvoke(() => handler(snap));
    }

    private void SafeLog(string message)
    {
        var handler = LogLine;
        if (handler != null) SafeInvoke(() => handler(message));
    }

    private static void SafeInvoke(Action action)
    {
        try { action(); }
        catch { }
    }

    public void Dispose()
    {
        if (!_routeLifecycle.TryRequestDispose()) return;
        _disposed = true;
        Interlocked.Increment(ref _loadVersion);
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _currentSource = null;
            _currentOptions = null;
            _currentRouteRequest = null;
            cts = _loadCts;
            _loadCts = null;
            if (cts != null)
                _retiredLoadCts.Add(cts);
        }
        try { cts?.Cancel(); } catch { }

        _routeLifecycle.DisposeWithGate(
            TimeSpan.FromSeconds(5),
            () => _disposed,
            () => Volatile.Read(ref _loadVersion),
            PerformStopUnderGate,
            PerformDisposeUnderGate,
            DrainRetiredLoadCts,
            SafeLog);

        GC.SuppressFinalize(this);
    }
}
