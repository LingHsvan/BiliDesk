using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services.Playback.Audio;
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
    private readonly object _gate = new();
    private readonly List<string> _optionFailures = new();
    private readonly Config _config;
    private readonly Player _player;
    private readonly AudioSinkRouter _audioRouter;
    private IAudioSinkBackend? _externalBackend;
    private AudioRouteKind _activeRouteKind = AudioRouteKind.NativeXAudio2;
    private CancellationTokenSource? _loadCts;

    private IAudioClock? _externalAudioClock;
    private bool _fileLoaded;
    private bool _fileEnded;
    private bool _buffering;
    private PlaybackEndReason _endReason = PlaybackEndReason.Unknown;
    private int _endError;
    private string? _lastError;
    private int[] _audioTrackIds = Array.Empty<int>();
    private int _loadVersion;
    private bool _disposed;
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

    internal void SetRawAudioPacketTap(RawAudioPacketTap? tap, Action? onFlushed = null)
    {
        _player.AudioDecoder.RawPacketTap = tap;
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
        _config.Video.SuperResolution = enabled;
        try
        {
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
                _player.Renderer?.RefreshNvidiaSuperResolution();
            }
        }
        catch (Exception ex)
        {
            SafeLog("[video] 设置 RTX VSR 驱动档位失败（已忽略）: " + ex.Message);
        }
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
        var version = Interlocked.Increment(ref _loadVersion);

        lock (_gate)
        {
            _fileLoaded = false;
            _fileEnded = false;
            _buffering = true;
            _endReason = PlaybackEndReason.Unknown;
            _endError = 0;
            _lastError = null;
            _audioTrackIds = Array.Empty<int>();
            _optionFailures.Clear();
        }

        try
        {
            FlyleafOptionsBuilder.ApplyLoadOptions(_config, source, options);
        }
        catch (Exception ex)
        {
            lock (_gate) _optionFailures.Add("ApplyLoadOptions: " + ex.Message);
            SafeLog("[flyleaf] 应用加载参数失败: " + ex.Message);
        }

        // 在后台线程执行打开，避免 FFmpeg 探测/网络握手阻塞 UI 线程
        var prevCts = Interlocked.Exchange(ref _loadCts, new CancellationTokenSource());
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        var ct = _loadCts!.Token;
        _ = Task.Run(() => OpenCore(source, options, version, ct), ct);
        return true;
    }

    private void StopExternalBackend()
    {
        var backend = Interlocked.Exchange(ref _externalBackend, null);
        if (backend != null)
        {
            backend.Faulted -= OnExternalBackendFaulted;
            try { backend.Stop(); } catch { }
            try { backend.Dispose(); } catch { }
        }
        SetRawAudioPacketTap(null, null);
        ExternalAudioClock = null;
        _activeRouteKind = AudioRouteKind.NativeXAudio2;
    }

    private void OnExternalBackendFaulted(string reason)
    {
        SafeLog("[audio-route] 外部音频后端异常: " + reason);
    }

    private void OpenCore(PlaybackMediaSource source, PlaybackLoadOptions options, int version, CancellationToken ct)
    {
        if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested) return;

        try
        {
            StopExternalBackend();

            // 1) 通过 AudioSinkRouter 决定三路音频路由（仅点播杜比音轨尝试 B/C）
            var routeRequest = new AudioRouteRequest
            {
                AudioTrackId = source.AudioTrackId,
                AudioCodecs = source.AudioCodecs,
                SampleRate = 48_000,
                IsLive = source.IsLive,
                PassthroughEnabled = Svc.Settings.EnableDolbyPassthrough,
                WinRtAtmosEnabled = Svc.Settings.EnableWinRtDolbyAtmos,
                ProxyAudioUrl = source.HasSeparateAudio ? source.AudioUrl : null,
                OriginalAudioUrl = source.HasSeparateAudio ? source.OriginalAudioUrl : null,
                Referrer = options.Referrer ?? FlyleafOptionsBuilder.DefaultReferrer,
                UserAgent = options.UserAgent ?? FlyleafOptionsBuilder.DefaultUserAgent,
                PlayCacheDisabled = PlaybackCacheService.Instance.IsDisabled,
            };

            var decision = _audioRouter.Decide(routeRequest);
            if (!string.IsNullOrEmpty(decision.FallbackReason))
                SafeLog($"[audio-route] {decision.FallbackReason}");

            IAudioSinkBackend? activatedBackend = null;
            if (decision.Route == AudioRouteKind.WasapiExclusivePassthrough)
            {
                var wasapi = new WasapiExclusiveDolbyBackend();
                wasapi.Faulted += OnExternalBackendFaulted;
                var ok = wasapi.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                if (ok && !_disposed && version == Volatile.Read(ref _loadVersion))
                {
                    activatedBackend = wasapi;
                    _externalBackend = wasapi;
                    _activeRouteKind = AudioRouteKind.WasapiExclusivePassthrough;
                    SetRawAudioPacketTap(wasapi.OnRawAudioPacket, wasapi.OnRawAudioFlushed);
                    ExternalAudioClock = wasapi.Clock;
                    SetAudioRouteState("Dolby Passthrough (WASAPI)", decision.StatusBadge);
                }
                else
                {
                    wasapi.Faulted -= OnExternalBackendFaulted;
                    wasapi.Dispose();
                    SafeLog("[audio-route] WASAPI 独占直通启动失败，尝试降级至路由 B/A");
                    decision = _audioRouter.Decide(routeRequest with { PassthroughEnabled = false });
                }
            }

            if (activatedBackend == null && decision.Route == AudioRouteKind.WinRtDolbyAtmos && source.HasSeparateAudio)
            {
                var winrt = new WinRtDolbyAudioBackend();
                winrt.Faulted += OnExternalBackendFaulted;
                var ok = winrt.StartAsync(routeRequest, ct).GetAwaiter().GetResult();
                if (ok && !_disposed && version == Volatile.Read(ref _loadVersion))
                {
                    activatedBackend = winrt;
                    _externalBackend = winrt;
                    _activeRouteKind = AudioRouteKind.WinRtDolbyAtmos;
                    ExternalAudioClock = winrt.Clock;
                    SetAudioRouteState("Dolby Atmos (WinRT)", decision.StatusBadge);
                }
                else
                {
                    winrt.Faulted -= OnExternalBackendFaulted;
                    winrt.Dispose();
                    decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
                    SafeLog("[audio-route] " + decision.FallbackReason);
                }
            }

            if (activatedBackend == null)
            {
                _activeRouteKind = AudioRouteKind.NativeXAudio2;
                SetAudioRouteState("XAudio2", decision.StatusBadge == "XAudio2" ? null : decision.StatusBadge);
            }

            bool isRouteB = _activeRouteKind == AudioRouteKind.WinRtDolbyAtmos;
            bool needFlyleafAudio = !isRouteB;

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

            if (source.HasSeparateAudio && needFlyleafAudio)
            {
                var effRef = string.IsNullOrWhiteSpace(options.Referrer)
                    ? FlyleafOptionsBuilder.DefaultReferrer
                    : options.Referrer!.Trim();
                var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
                    ? FlyleafOptionsBuilder.DefaultUserAgent
                    : options.UserAgent!.Trim();

                var extAudio = new ExternalAudioStream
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

                var audioArgs = _player.Open(extAudio, resync: false, defaultAudio: true);
                if (!audioArgs.Success)
                {
                    lock (_gate) _optionFailures.Add("ExternalAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                    SafeLog("[flyleaf] 外挂音轨打开失败: " + audioArgs.Error);
                }
            }

            if (_disposed || version != Volatile.Read(ref _loadVersion))
            {
                StopExternalBackend();
                return;
            }

            RefreshAudioTrackIds();

            lock (_gate)
            {
                _fileLoaded = true;
                _buffering = false;
            }

            SafeInvoke(() => FileLoaded?.Invoke());
            SafeInvoke(() => VideoReconfig?.Invoke());

            if (FlyleafOptionsBuilder.ShouldApplyStartSeconds(options.StartSeconds) && !source.IsLive)
            {
                var startMs = (int)Math.Round(options.StartSeconds * 1000.0);
                if (startMs > 0)
                {
                    _player.SeekAccurate(startMs);
                    activatedBackend?.Seek(options.StartSeconds);
                }
            }

            _player.Audio.Volume = (int)Math.Clamp(Math.Round(_volume), 0, 100);
            _player.Audio.Mute = _mute;
            if (activatedBackend != null)
            {
                activatedBackend.SetVolume(_volume);
                activatedBackend.SetMute(_mute);
                activatedBackend.SetPlaybackRate(_player.Speed > 0 ? _player.Speed : 1.0);
                activatedBackend.Play();
            }
            _player.Play();

            SafeInvoke(() => PlaybackRestart?.Invoke());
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
                _externalBackend?.Pause();
                _player.Pause();
            }
            else
            {
                _externalBackend?.Play();
                _player.Play();
            }
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetPause 异常: " + ex.Message);
        }
    }

    public void Seek(double seconds, bool exact = true)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0) return;
        var ms = (int)Math.Clamp(Math.Round(seconds * 1000.0), 0, int.MaxValue);
        try
        {
            _externalBackend?.Seek(seconds);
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
            _player.Speed = rate;
            _externalBackend?.SetPlaybackRate(rate);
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
        lock (_gate) _volume = clamped;
        if (_disposed) return;
        try
        {
            _player.Audio.Volume = (int)Math.Round(clamped);
            _externalBackend?.SetVolume(clamped);
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetVolume 异常: " + ex.Message);
        }
    }

    public void SetMute(bool mute)
    {
        lock (_gate) _mute = mute;
        if (_disposed) return;
        try
        {
            _player.Audio.Mute = mute;
            _externalBackend?.SetMute(mute);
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
            if (trackId < 0)
            {
                _player.Audio.Enabled = false;
                EmitSnapshot();
                return true;
            }

            var streams = _player.Audio.Streams;
            if (streams == null) return false;
            foreach (var s in streams)
            {
                if (s.StreamIndex == trackId)
                {
                    _player.Audio.Enabled = true;
                    _player.Open(s, resync: true);
                    RefreshAudioTrackIds();
                    EmitSnapshot();
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        Interlocked.Increment(ref _loadVersion);
        var cts = Interlocked.Exchange(ref _loadCts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        if (_disposed) return;
        try
        {
            StopExternalBackend();
            _player.Stop();
            lock (_gate)
            {
                _fileLoaded = false;
                _fileEnded = true;
                _buffering = false;
                _endReason = PlaybackEndReason.Stop;
                _endError = 0;
                _lastError = null;
            }
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] Stop 异常: " + ex.Message);
        }
    }

    public long ReadEstimatedFrameNumber()
    {
        if (_disposed) return -1;
        try { return _player.Video.FramesDisplayed; }
        catch { return -1; }
    }

    public IReadOnlyList<PlaybackTrackInfo> GetTracks()
    {
        if (_disposed) return Array.Empty<PlaybackTrackInfo>();
        var list = new List<PlaybackTrackInfo>();
        try
        {
            var currentAudioIdx = _player.Audio.StreamIndex;
            if (_player.Audio.Streams is { } audioStreams)
            {
                foreach (var s in audioStreams)
                {
                    list.Add(new PlaybackTrackInfo(
                        s.StreamIndex,
                        "audio",
                        s.Title,
                        s.Language?.ToString(),
                        _player.Audio.Enabled && s.StreamIndex == currentAudioIdx));
                }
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
        _player.BufferingStarted += OnBufferingStarted;
        _player.BufferingCompleted += OnBufferingCompleted;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _player.Audio.PropertyChanged += OnAudioPropertyChanged;
        _player.Video.PropertyChanged += OnVideoPropertyChanged;
    }

    private void UnhookPlayerEvents()
    {
        _player.PlaybackStopped -= OnPlaybackStopped;
        _player.BufferingStarted -= OnBufferingStarted;
        _player.BufferingCompleted -= OnBufferingCompleted;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player.Audio.PropertyChanged -= OnAudioPropertyChanged;
        _player.Video.PropertyChanged -= OnVideoPropertyChanged;
    }

    private void OnPlaybackStopped(object? sender, PlaybackStoppedArgs e)
    {
        if (_disposed) return;

        PlaybackEndReason reason;
        if (!e.Success || !string.IsNullOrEmpty(e.Error))
            reason = PlaybackEndReason.Error;
        else if (_player.Status == Status.Ended)
            reason = PlaybackEndReason.Eof;
        else
            reason = PlaybackEndReason.Stop;

        lock (_gate)
        {
            _fileEnded = true;
            _buffering = false;
            _endReason = reason;
            _endError = reason == PlaybackEndReason.Error ? -1 : 0;
            _lastError = e.Error;
        }

        var info = new PlaybackEndInfo(reason, _endError, PlaybackEndReasonText.Describe(reason), e.Error);
        SafeInvoke(() => EndFile?.Invoke(info));
        EmitSnapshot();
    }

    private void OnBufferingStarted(object? sender, EventArgs e)
    {
        if (_disposed) return;
        lock (_gate) _buffering = true;
        EmitSnapshot();
    }

    private void OnBufferingCompleted(object? sender, BufferingCompletedArgs e)
    {
        if (_disposed) return;
        lock (_gate) _buffering = false;
        if (e.Success)
            SafeInvoke(() => PlaybackRestart?.Invoke());
        EmitSnapshot();
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName is nameof(Player.Status))
        {
            if (_player.Status == Status.Playing)
            {
                lock (_gate) _fileEnded = false;
                SafeInvoke(() => PlaybackRestart?.Invoke());
            }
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
            var ids = new List<int>();
            if (_player.Audio.Streams is { } streams)
            {
                foreach (var s in streams)
                    if (s.StreamIndex >= 0) ids.Add(s.StreamIndex);
            }
            // 外挂音轨可能不在 VideoDemuxer.AudioStreams 中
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
        var externalActive = _externalAudioClock is { IsActive: true };
        var audioTrackId = externalActive
            ? "0"
            : (_player.Audio.Enabled && _player.Audio.StreamIndex >= 0
                ? _player.Audio.StreamIndex.ToString(CultureInfo.InvariantCulture)
                : "no");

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
            EstimatedFrameNumber = _player.Video.FramesDisplayed,
            TrackCount = _audioTrackIds.Length + (_player.Video.IsOpened ? 1 : 0),
            AudioTrackIds = _audioTrackIds,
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
        var handler = SnapshotChanged;
        if (handler == null) return;
        PlaybackSnapshot snap;
        lock (_gate) snap = BuildSnapshotLocked();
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
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _loadVersion);
        var cts = Interlocked.Exchange(ref _loadCts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }

        try { StopExternalBackend(); } catch { }
        try { UnhookPlayerEvents(); } catch { }
        try { _player.Stop(); } catch { }
        try { _player.Dispose(); } catch { }

        GC.SuppressFinalize(this);
    }
}
