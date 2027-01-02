using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.Services.Playback;
using BiliDesk.Views.Controls;

namespace BiliDesk.Views;

public partial class PlayerWindow
{
    // ------------------------------------------------------------ Flyleaf 播放引擎

    /// <summary>本窗口唯一的播放引擎实例（基于 FlyleafLib）。宿主加载完成后惰性创建。</summary>
    private IPlayerEngine? _engine;

    /// <summary>引擎创建失败：不再反复重试。</summary>
    private bool _engineCreationFailed;

    /// <summary>引擎创建失败时的异常，用于统一格式化 UI 失败提示。</summary>
    private Exception? _engineCreationError;

    /// <summary>宿主窗口尚未就绪时先挂起的起播请求；窗口 Loaded 后兑现。</summary>
    private PlaybackRequest? _pendingPlay;

    /// <summary>是否已在 <see cref="PlayerRuntime"/> 登记本窗口（构造末尾登记、OnClosed 注销）。</summary>
    private bool _runtimeRegistered;

    private enum PlayerEngineState
    {
        None,
        Opening,
        Buffering,
        Playing,
        Paused,
        Ended,
        Error,
    }

    /// <summary>一次起播请求：媒体源 + 起始秒（仅远端流）+ 可选 Referer + 缓冲选项 + 是否精确起播定位。</summary>
    private sealed record PlaybackRequest(
        PlaybackMediaSource Source,
        double StartSeconds = 0,
        string? Referrer = null,
        BufferPolicy.PlaybackBufferOptions? BufferOptions = null,
        bool StartSeekExact = false);

    // ---------- 快照读取器（供各 partial 的播放逻辑使用；全部基于 IPlayerEngine.Snapshot）

    private PlaybackSnapshot? EngineSnapshot
    {
        get
        {
            var e = _engine;
            if (e == null) return null;
            try { return e.Snapshot; }
            catch { return null; }
        }
    }

    /// <summary>播放位置(毫秒)：不可用返回 -1。提交态跳转走精确帧定位（exact: true；直播流在引擎内自动忽略精确标志）。</summary>
    private long EngineTimeMs
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null || double.IsNaN(s.TimePos) || double.IsInfinity(s.TimePos)) return -1;
            return (long)Math.Round(s.TimePos * 1000.0);
        }
        set
        {
            var e = _engine;
            if (e == null || value < 0) return;
            try { e.Seek(value / 1000.0, exact: true); } catch { }
        }
    }

    /// <summary>总时长(毫秒)：未知/直播返回 0。</summary>
    private long EngineLengthMs
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return 0;
            var d = s.Duration;
            return double.IsFinite(d) && d > 0 ? (long)Math.Round(d * 1000.0) : 0;
        }
    }

    /// <summary>是否真的在出帧/出声。</summary>
    private bool EngineIsPlaying
    {
        get
        {
            var s = EngineSnapshot;
            return s != null && s.FileLoaded && !s.FileEnded && !s.Paused && !s.CoreIdle && !s.EofReached;
        }
    }

    /// <summary>播放速率（未知按 1.0）。</summary>
    private float EngineRate
    {
        get
        {
            var r = EngineSnapshot?.Speed ?? 1.0;
            return (float)(double.IsFinite(r) && r > 0 ? r : 1.0);
        }
    }

    private void SetEngineRate(double rate)
    {
        try { _engine?.SetSpeed(rate); } catch { }
    }

    /// <summary>音量 0-100；有音频链路时返回当前值，没有音频输出/音轨时返回 -1。</summary>
    private int EngineVolume
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return -1;
            if (string.IsNullOrEmpty(s.CurrentAo) && string.IsNullOrEmpty(s.AudioCodec)) return -1;
            return (int)Math.Round(s.Volume);
        }
        set
        {
            try { _engine?.SetVolume(Math.Clamp(value, 0, 100)); } catch { }
        }
    }

    private bool EngineMute
    {
        get => EngineSnapshot?.Mute ?? false;
        set
        {
            try { _engine?.SetMute(value); } catch { }
        }
    }

    /// <summary>音轨数（兼容旧口径：有真实音轨时 = 真实音轨数 + 1 个 Disable 项，纯视频为 0）。</summary>
    private int EngineAudioTrackCount
    {
        get
        {
            var n = EngineSnapshot?.AudioTrackIds.Count ?? 0;
            return n <= 0 ? 0 : n + 1;
        }
    }

    /// <summary>当前选中的音频 track id（未选/禁用返回 -1）。</summary>
    private int EngineAudioTrack
    {
        get
        {
            var aid = EngineSnapshot?.AudioTrackId;
            if (string.IsNullOrWhiteSpace(aid) || string.Equals(aid, "no", StringComparison.OrdinalIgnoreCase))
                return -1;
            return int.TryParse(aid!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0
                ? id : -1;
        }
    }

    /// <summary>可恢复音轨 ID 列表（含 -1 Disable 哨兵）。</summary>
    private List<int> EngineAudioTrackIds()
    {
        var ids = new List<int> { AudioTrackSelection.DisableTrackId };
        if (EngineSnapshot?.AudioTrackIds is { } tracks)
            foreach (var id in tracks) ids.Add(id);
        return ids;
    }

    /// <summary>选音轨：id &lt; 0 表示禁用。</summary>
    private bool EngineSetAudioTrack(int id)
    {
        var e = _engine;
        if (e == null) return false;
        try { return e.SetAudioTrack(id); }
        catch { return false; }
    }

    /// <summary>异步执行音频链路软重置（避免 UI 线程阻塞在 SetAudioTrack(-1) -&gt; (id)）。</summary>
    private Task<bool> EngineSoftResetAudioAsync(CancellationToken cancellationToken = default)
    {
        var e = _engine;
        if (e == null) return Task.FromResult(false);
        try { return e.SoftResetAudioAsync(cancellationToken); }
        catch { return Task.FromResult(false); }
    }

    private PlayerEngineState EngineState
    {
        get
        {
            var s = EngineSnapshot;
            if (s == null) return _engineCreationFailed ? PlayerEngineState.Error : PlayerEngineState.None;
            if (s.FileEnded)
                return s.EndReason == PlaybackEndReason.Error ? PlayerEngineState.Error : PlayerEngineState.Ended;
            if (!s.FileLoaded) return PlayerEngineState.Opening;
            if (s.Paused) return PlayerEngineState.Paused;
            if (s.EofReached) return PlayerEngineState.Ended;
            if (s.PausedForCache || s.CoreIdle) return PlayerEngineState.Buffering;
            return PlayerEngineState.Playing;
        }
    }

    private void EnginePlay()
    {
        try { _engine?.Play(); } catch { }
    }

    private void EnginePause()
    {
        try { _engine?.Pause(); } catch { }
    }

    private void EngineStop()
    {
        try { _engine?.Stop(); } catch { }
    }

    // ---------- 引擎生命周期

    /// <summary>宿主就绪后创建 Flyleaf 引擎（只建一次）。</summary>
    private IPlayerEngine? EnsurePlayerEngine()
    {
        if (_engine != null) return _engine;
        if (_closing || _engineCreationFailed) return null;

        if (VideoView is not FlyleafVideoView fv || !IsLoaded) return null;

        try
        {
            var engine = new FlyleafPlayerEngine();
            engine.AttachHost(fv);
            _engine = engine;
            HookEngineEvents(engine);
            WritePlayerDebug(
                $"[flyleaf] engine initialized surface=0x{fv.HostHandle.ToInt64():X}\n");
            engine.SetVolume(_volumeCache);
            engine.SetMute(false);
            ApplyVideoEnhancementSettings(engine);
            return engine;
        }
        catch (Exception ex)
        {
            _engineCreationFailed = true;
            _engineCreationError = ex;
            WritePlayerDebug($"[flyleaf] engine init failed: {ex}\n");
            return null;
        }
    }

    private void OnVideoEnhancementSettingsChanged()
    {
        if (_closing || _engine == null) return;
        ApplyVideoEnhancementSettings(_engine);
    }

    private static void ApplyVideoEnhancementSettings(IPlayerEngine engine)
    {
        try
        {
            engine.TrueHdrEnabled = Svc.Settings.RtxTrueHdrEnabled;
            if (engine is FlyleafPlayerEngine fle)
                _ = fle.ApplyRtxVsrModeAsync(Svc.Settings.RtxVsrEnabled, Svc.Settings.RtxVsrQuality);
            else
                engine.VideoSuperResolutionEnabled = Svc.Settings.RtxVsrEnabled;
        }
        catch { }
    }

    /// <summary>窗口加载完成时调用：建引擎并兑现加载前挂起的起播请求。</summary>
    private void InitEngineOnLoaded()
    {
        EnsurePlayerEngine();
        var pending = _pendingPlay;
        if (pending == null) return;
        _pendingPlay = null;
        if (_closing) return;
        if (EnsurePlayerEngine() == null)
        {
            ShowFail(FlyleafBootstrap.FormatEngineInitFailureMessage(_engineCreationError));
            return;
        }
        PlayMedia(pending);
    }

    /// <summary>当前引擎实例所绑定的媒体代次（-1 表示停流/换片未绑定，丢弃旧 input 残留事件）。</summary>
    private int _engineBoundEpoch = -1;

    private void HookEngineEvents(IPlayerEngine engine)
    {
        engine.LogLine += line =>
        {
            try { WritePlayerDebug(line + "\n"); } catch { }
        };
        engine.PlaybackRestart += () =>
        {
            var epoch = Volatile.Read(ref _engineBoundEpoch);
            if (epoch <= 0) return;
            try { Dispatcher.BeginInvoke(new Action(() => OnEnginePlaybackRestart(epoch))); } catch { }
        };
        engine.EndFile += info =>
        {
            var epoch = Volatile.Read(ref _engineBoundEpoch);
            if (epoch <= 0) return;
            try { Dispatcher.BeginInvoke(new Action(() => OnEngineEndFile(info, epoch))); } catch { }
        };
        engine.VideoReconfig += () =>
        {
            if (_closing) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing) return;
                    RestoreVideoAreaBackground();
                }));
            }
            catch { }
        };
        engine.SnapshotChanged += snap =>
        {
            try { OnEngineSnapshotChanged(snap); } catch { }
        };
    }

    // ---------- 快照 → 事件语义

    private readonly object _engineTrackingLock = new();
    private long _engineLastTimeDispatchTick;
    private long _engineLastDispatchedMs = -1;
    private long _engineLastDurationMs = -1;
    private string? _engineLastAudioRouteStatus;
    private bool _enginePauseObserved;
    private bool _enginePlayingObserved;

    private static bool SnapshotIsPlaying(PlaybackSnapshot snap)
        => snap.FileLoaded && !snap.FileEnded && !snap.Paused && !snap.CoreIdle && !snap.EofReached;

    private void OnEngineSnapshotChanged(PlaybackSnapshot snap)
    {
        bool dispatchPaused = false;
        bool dispatchPlayingChanged = false;
        long dispatchDurationMs = -1;
        long dispatchTimeMs = -1;
        string? dispatchAudioRouteStatus = null;
        var epoch = Volatile.Read(ref _engineBoundEpoch);
        if (epoch <= 0) return;

        lock (_engineTrackingLock)
        {
            var paused = snap.Paused;
            if (paused && !_enginePauseObserved)
                dispatchPaused = true;
            _enginePauseObserved = paused;

            var playing = SnapshotIsPlaying(snap);
            if (playing != _enginePlayingObserved)
            {
                _enginePlayingObserved = playing;
                dispatchPlayingChanged = true;
            }

            if (double.IsFinite(snap.Duration) && snap.Duration > 0)
            {
                var durMs = (long)Math.Round(snap.Duration * 1000.0);
                if (durMs != _engineLastDurationMs)
                {
                    _engineLastDurationMs = durMs;
                    dispatchDurationMs = durMs;
                }
            }

            if (double.IsFinite(snap.TimePos) && snap.TimePos >= 0 && !snap.FileEnded)
            {
                var ms = (long)Math.Round(snap.TimePos * 1000.0);
                var now = Environment.TickCount64;
                var jumped = _engineLastDispatchedMs < 0 || Math.Abs(ms - _engineLastDispatchedMs) > 800
                             || ms < _engineLastDispatchedMs;
                if (jumped || now - _engineLastTimeDispatchTick >= 180)
                {
                    _engineLastTimeDispatchTick = now;
                    _engineLastDispatchedMs = ms;
                    dispatchTimeMs = ms;
                }
            }

            var routeStatus = AudioTrackMenuPolicy.FormatRouteStatus(
                snap.ActiveAudioRoute, snap.AudioRouteBadge, snap.CurrentAo);
            if (!string.Equals(routeStatus, _engineLastAudioRouteStatus, StringComparison.Ordinal))
            {
                _engineLastAudioRouteStatus = routeStatus;
                dispatchAudioRouteStatus = routeStatus;
            }
        }

        if (dispatchAudioRouteStatus != null)
        {
            var statusText = dispatchAudioRouteStatus;
            try { Dispatcher.BeginInvoke(new Action(() => ApplyAudioRouteStatusText(statusText, epoch))); } catch { }
        }

        if (dispatchPaused)
        {
            try { Dispatcher.BeginInvoke(new Action(() => OnEnginePaused(epoch))); } catch { }
        }
        if (dispatchPlayingChanged)
        {
            try { Dispatcher.BeginInvoke(new Action(() => OnEnginePlayingStateChanged(epoch))); } catch { }
        }
        if (dispatchDurationMs >= 0)
        {
            var dur = dispatchDurationMs;
            try { Dispatcher.BeginInvoke(new Action(() => OnEngineLengthChanged(dur, epoch))); } catch { }
        }
        if (dispatchTimeMs >= 0)
        {
            var ms = dispatchTimeMs;
            try { Dispatcher.BeginInvoke(new Action(() => OnEngineTimeChanged(ms, epoch))); } catch { }
        }
    }

    private void ResetEngineTimeTrackingForLoad()
    {
        lock (_engineTrackingLock)
        {
            _engineLastTimeDispatchTick = 0;
            _engineLastDispatchedMs = -1;
            _engineLastDurationMs = -1;
            _engineLastAudioRouteStatus = null;
            _enginePauseObserved = false;
            _enginePlayingObserved = false;
        }
    }

    private void OnEnginePlayingStateChanged(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        UpdatePlayButton();
    }

    private void OnEnginePaused(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        _pausedAtTick = Environment.TickCount64;
        try { SetDanmakuClockRunning(EngineIsPlaying); } catch { }
        UpdatePlayButton();
        if (!_endPageVisible) ShowControls();
    }

    private void OnEnginePlaybackRestart(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        _pausedAtTick = 0;
        _longPauseResumeInFlight = false;
        if (_playWatch != null)
        {
            WritePlayerDebug($"[Timing] first-frame={_playWatch.ElapsedMilliseconds}ms\n");
            _playWatch = null;
        }
        if (_seekMuteSavedVolume < 0 && !EngineMute)
            EngineVolume = _volumeCache;
        if (EngineVolume >= 0) _audioOutagePolicy.NoteAoutReady();
        var restartSnap = EngineSnapshot;
        if (restartSnap != null &&
            (restartSnap.ExternalAudioAligning ||
             (!string.IsNullOrEmpty(restartSnap.ActiveAudioRoute) &&
              !string.Equals(restartSnap.ActiveAudioRoute, "XAudio2", StringComparison.OrdinalIgnoreCase))))
        {
            BeginExternalAudioStartupGrace(
                Environment.TickCount64,
                out _externalAudioStartupGraceUntil,
                out _hasObservedPlaybackAdvance,
                out _stallAdvanceBaselineMs);
        }
        LogAudioStateOnce();

        var resumeTarget = _resumeAfterSwitchMs;
        var resumeByStartTime = _resumeByStartTime;
        var resumeIsSeekTarget = _resumeIsSeekTarget;
        _resumeAfterSwitchMs = 0;
        _resumeByStartTime = false;
        _resumeIsSeekTarget = false;
        var effectiveLength = EngineLengthMs;
        if (effectiveLength <= 0) effectiveLength = _totalMs;

        if (resumeTarget > 0 && effectiveLength <= 0)
        {
            WritePlayerDebug($"[Resume] 时长未知, 跳过续播 pos={resumeTarget}ms\n");
            resumeTarget = 0;
        }
        else if (resumeTarget > 0 && resumeIsSeekTarget &&
                 resumeTarget > Math.Max(0, effectiveLength - ResumePolicy.TailGuardMs))
        {
            var seekUpper = Math.Max(0, effectiveLength - 500);
            var clampedSeek = Math.Min(resumeTarget, seekUpper);
            WritePlayerDebug(
                $"[Seek] 跳转目标在片尾附近 {resumeTarget}→{clampedSeek}ms " +
                $"length={effectiveLength}ms → 只夹取, 不从头播\n");
            resumeTarget = clampedSeek;
        }
        else if (resumeTarget > 0 && !ResumePolicy.IsResumable(resumeTarget, effectiveLength))
        {
            WritePlayerDebug(
                $"[Resume] 跳过续播 pos={resumeTarget}ms length={effectiveLength}ms (片尾/越界)\n");
            if (!_isLive && !_isLocalPlayback)
                Svc.PlaybackProgress.MarkCompleted(_currentBvid, _currentCid);
            resumeTarget = 0;
        }
        else if (resumeTarget > 0)
        {
            var clamped = ResumePolicy.ClampResumeMs(resumeTarget, effectiveLength);
            if (clamped != resumeTarget)
            {
                WritePlayerDebug(
                    $"[Resume] 夹取续播位置 {resumeTarget}→{clamped}ms length={effectiveLength}ms\n");
                resumeTarget = clamped;
            }
        }

        // Flyleaf 的 OpenCore 已在 Play() 前直接应用 StartSeconds，且 OnBufferingCompleted
        // 等待首帧就绪后才发射 PlaybackRestart，此处无需再重复 ShowLoading + MarkSeekIssued 造成遮罩闪烁。
        var skipPostOpenSeek = resumeByStartTime && _engine is FlyleafPlayerEngine;
        var willResumeSeek = resumeTarget > 0 && !skipPostOpenSeek;
        if (!willResumeSeek) HideLoading();
        if (SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
                willResumeSeek, skipPostOpenSeek, _seekAfterEndedGuard, _ended))
        {
            // 跳过 MarkSeekIssued（或本次重启不再后置 seek）时必须同步复位播完后跳转闸门与瞬时基线，
            // 避免 _seekAfterEndedGuard 永久滞留导致后续跳转全部被忽略。
            _seekAfterEndedGuard = false;
            _ended = false;
            _anchorMs = -1;
            _displayedMs = -1;
            HideEndPage();
        }
        if (skipPostOpenSeek && resumeTarget > 0 && !_isSeeking)
        {
            // 先把进度条/时间文案对齐到 StartSeconds 目标位置，避免心跳接管前短暂回闪到 0。
            ShowSeekTargetUi(resumeTarget);
        }
        RestoreVideoAreaBackground();
        WritePlayerDebug(
            $"\n[Playing] eofBlack={_eofBlackActive} ended={_ended} " +
            $"bg={DescribeVideoAreaBg()} time={SafeReadTime()} state={EngineState}\n");
        UpdatePlayButton();
        if (_isLive) StartLiveDanmakuClock();
        if (_isLive) NoteLivePlaying();
        StartControlsHideCountdown();
        if (_isListenMode)
        {
            UpdateListenLabel();
            StartListenWave();
        }
        if (willResumeSeek)
        {
            if (!resumeByStartTime) { EngineTimeMs = resumeTarget; }
            ShowLoading(BufferingText);
            MarkSeekIssued(resumeTarget);
        }
    }

    private void OnEngineEncounteredError(int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        WritePlayerDebug(
            $"\n[EncounteredError] bvid={_currentBvid} cid={_currentCid} lastUrl={_lastPlayUrl}\n");
        DiagnosticsState.Note($"播放出错 bvid={_currentBvid}");
        if (TryAutoRecoverFromError()) return;
        HideLoading();
        FailOverlay.Visibility = Visibility.Visible;
        FailText.Text = "视频播放出错, 请检查网络或尝试其他清晰度";
    }

    private void OnEngineEndFile(PlaybackEndInfo info, int epoch)
    {
        if (_closing || epoch != _mediaEpoch) return;
        if (info.Reason == PlaybackEndReason.Eof)
        {
            OnEnginePaused(epoch);
            HandleEndReached();
        }
        else if (info.Reason == PlaybackEndReason.Error)
        {
            OnEngineEncounteredError(epoch);
        }
    }
}
