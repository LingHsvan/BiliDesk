using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 路由 B：基于 WinRT Windows.Media.Playback.MediaPlayer 的本地 Dolby Atmos（E-AC-3 JOC）解码后端。
/// 优先直接消费 PlaybackCacheService 暴露的 127.0.0.1 本地 Range 代理 URL，零重复下载；
/// 若本地回环代理直开触发 MediaFailed（例如裸 .m4s 缺少 Content-Type: audio/mp4），
/// 自动回退一次改用 HttpRangeRandomAccessStream("audio/mp4") + MediaSource.CreateFromStream（仍走本地缓存）。
/// 仅在 BILIDESK_PLAY_CACHE=0 时直接走带 B 站 Referer/UA 的远端 HttpRangeRandomAccessStream。
/// 打开后检查 AudioTrackSupportInfo.DecoderStatus，若非 FullySupported 则返回 false 以便自动回退至路由 A。
/// </summary>
public sealed class WinRtDolbyAudioBackend : IAudioSinkBackend
{
    internal enum SeekRequestAction
    {
        Ignored,
        Dispatch,
        Coalesce,
        TimeoutDispatch,
    }

    internal readonly record struct SeekCompletedDecision(
        long? CoalescedTargetTicks,
        bool NotifyClockSeekCompleted,
        bool ShouldRetryPlay,
        int RetryAttempt,
        bool LogRetryExhausted,
        bool ShouldResumeDeferredPlay = false);

    internal readonly record struct StateRetryDecision(
        MediaPlaybackState OldState,
        MediaPlaybackState NewState,
        bool ShouldRetryPlay,
        int RetryAttempt,
        bool LogRetryExhausted);

    /// <summary>
    /// 跟踪后台静音预热进度：仅当脱离 Seek、处于 Playing 状态且位置相对基线实际推进后，才判定真正缓冲就绪。
    /// </summary>
    internal struct PrewarmProgressTracker
    {
        public const long MinAdvanceTicks = 15L * 10_000;          // 15ms
        public const long LargeTargetTicks = 2_000L * 10_000;      // 2s
        public const long UnseekedPositionTicks = 500L * 10_000;   // 0.5s
        private long? _playingBaselineTicks;

        public readonly bool HasBaseline => _playingBaselineTicks.HasValue;

        public bool Evaluate(bool isSeekInFlight, MediaPlaybackState state, long positionTicks, long targetTicks)
        {
            if (isSeekInFlight || state != MediaPlaybackState.Playing || positionTicks < 0)
            {
                _playingBaselineTicks = null;
                return false;
            }

            if (targetTicks > LargeTargetTicks && positionTicks < UnseekedPositionTicks)
            {
                _playingBaselineTicks = null;
                return false;
            }

            if (!_playingBaselineTicks.HasValue)
            {
                _playingBaselineTicks = positionTicks;
                return false;
            }

            return positionTicks - _playingBaselineTicks.Value >= MinAdvanceTicks;
        }

        public void Reset() => _playingBaselineTicks = null;
    }

    /// <summary>
    /// 跟踪预热或对齐期间“非 Seek 在途但仍停滞在 Paused”的持续时长，按节流与上限补发 Play()。
    /// </summary>
    internal struct PrewarmPausedNudgeTracker
    {
        public const long InitialDelayMs = 200;
        public const long RepeatIntervalMs = 300;
        public const int MaxNudges = 4;

        private bool _trackingPaused;
        private long _pausedSinceMs;
        private bool _hasNudged;
        private long _lastNudgeMs;
        private int _nudgeCount;

        public readonly int NudgeCount => _nudgeCount;

        public bool ShouldNudge(
            bool isSeekInFlight,
            bool desiredPlaying,
            MediaPlaybackState state,
            long nowMs,
            out int attempt)
        {
            attempt = 0;
            if (isSeekInFlight || !desiredPlaying || state != MediaPlaybackState.Paused)
            {
                _trackingPaused = false;
                return false;
            }

            if (_nudgeCount >= MaxNudges)
                return false;

            if (!_trackingPaused)
            {
                _trackingPaused = true;
                _pausedSinceMs = nowMs;
                return false;
            }

            if (nowMs - _pausedSinceMs < InitialDelayMs)
                return false;

            if (_hasNudged && nowMs - _lastNudgeMs < RepeatIntervalMs)
                return false;

            _nudgeCount++;
            _lastNudgeMs = nowMs;
            _hasNudged = true;
            attempt = _nudgeCount;
            return true;
        }
    }

    /// <summary>
    /// 将 SeekCompleted 中暂缓的 Play() 脱离 WinRT 回调栈异步派发，并在执行前二次校验状态。
    /// </summary>
    internal static void DispatchDeferredPlayAsync(
        Func<bool> canResume,
        Action playAction,
        Action<Action>? queueWorkItem = null)
    {
        Action work = () =>
        {
            if (!canResume()) return;
            try { playAction(); } catch { }
        };

        if (queueWorkItem != null)
            queueWorkItem(work);
        else
            ThreadPool.UnsafeQueueUserWorkItem(static w => w(), work, preferLocal: false);
    }

    /// <summary>
    /// 维护 WinRT 后端期望播放态、在途 Seek 合并与有限重试 Play 补发策略（纯状态机，便于单元测试）。
    /// </summary>
    internal sealed class PlaybackStateMachine
    {
        internal const int MaxPlayRetries = 3;
        internal const long SeekCoalesceThresholdTicks = 50L * 10_000;      // 50ms
        internal const long SeekInFlightTimeoutTicks = 4_000L * 10_000;     // 4s
        internal const long StablePlayingResetTicks = 1_000L * 10_000;      // 1s

        private readonly object _gate = new();
        private readonly Func<long> _qpcTicksProvider;

        private bool _desiredPlaying;
        private bool _deferredPlayPending;
        private bool _seekInFlight;
        private long? _activeSeekTargetTicks;
        private long? _pendingSeekTargetTicks;
        private long _seekDeadlineQpcTicks;
        private int _playRetryCount;
        private bool _retryExhaustedLogged;
        private long _lastPlayRetryQpcTicks;
        private bool _hasPlayRetryQpc;
        private MediaPlaybackState _lastState = MediaPlaybackState.None;
        private bool _disposed;

        public PlaybackStateMachine(Func<long>? qpcTicksProvider = null)
        {
            _qpcTicksProvider = qpcTicksProvider ?? DefaultQpcTicks;
        }

        public bool DesiredPlaying
        {
            get { lock (_gate) return _desiredPlaying; }
        }

        public bool SeekInFlight
        {
            get { lock (_gate) return _seekInFlight; }
        }

        public int PlayRetryCount
        {
            get { lock (_gate) return _playRetryCount; }
        }

        public long? PendingSeekTargetTicks
        {
            get { lock (_gate) return _pendingSeekTargetTicks; }
        }

        public bool RequestPlay(out bool isSeeking)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    isSeeking = false;
                    return false;
                }
                _desiredPlaying = true;
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
                isSeeking = _seekInFlight;
                _deferredPlayPending = _seekInFlight;
                return true;
            }
        }

        public bool RequestPause()
        {
            lock (_gate)
            {
                if (_disposed) return false;
                _desiredPlaying = false;
                _deferredPlayPending = false;
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
                return true;
            }
        }

        public SeekRequestAction RequestSeek(long targetTicks)
        {
            long clamped = Math.Max(0, targetTicks);
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                if (_disposed) return SeekRequestAction.Ignored;

                if (!_seekInFlight)
                {
                    _seekInFlight = true;
                    _activeSeekTargetTicks = clamped;
                    _pendingSeekTargetTicks = null;
                    _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                    return SeekRequestAction.Dispatch;
                }

                if (now >= _seekDeadlineQpcTicks)
                {
                    _activeSeekTargetTicks = clamped;
                    _pendingSeekTargetTicks = null;
                    _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                    return SeekRequestAction.TimeoutDispatch;
                }

                _pendingSeekTargetTicks = clamped;
                return SeekRequestAction.Coalesce;
            }
        }

        public bool MarkSeekDispatchFailed()
        {
            lock (_gate)
            {
                bool hadDeferredPlay = _deferredPlayPending;
                _seekInFlight = false;
                _deferredPlayPending = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                return hadDeferredPlay;
            }
        }

        public SeekCompletedDecision OnSeekCompleted(MediaPlaybackState currentState)
        {
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                if (_disposed)
                    return new SeekCompletedDecision(null, false, false, 0, false, false);

                if (_pendingSeekTargetTicks is { } pending)
                {
                    _pendingSeekTargetTicks = null;
                    bool exceedsThreshold = !_activeSeekTargetTicks.HasValue
                        || Math.Abs(pending - _activeSeekTargetTicks.Value) > SeekCoalesceThresholdTicks;
                    if (exceedsThreshold)
                    {
                        _seekInFlight = true;
                        _activeSeekTargetTicks = pending;
                        _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                        return new SeekCompletedDecision(pending, false, false, 0, false, false);
                    }
                }

                bool deferredPlay = _deferredPlayPending;
                _deferredPlayPending = false;
                _seekInFlight = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                _lastState = currentState;

                if (currentState == MediaPlaybackState.Playing)
                {
                    TryResetRetryBudgetLocked(now);
                    return new SeekCompletedDecision(null, true, false, 0, false, false);
                }

                // Seek 在途期间被暂缓的 Play()：SeekCompleted 到达后干净地单次恢复播放，不消耗重试计数
                if (deferredPlay && _desiredPlaying && currentState == MediaPlaybackState.Paused)
                    return new SeekCompletedDecision(null, true, false, 0, false, true);

                var (retry, attempt, logExhausted) = TryConsumePlayRetryLocked(currentState, now);
                return new SeekCompletedDecision(null, true, retry, attempt, logExhausted, false);
            }
        }

        public StateRetryDecision OnPlaybackStateChanged(MediaPlaybackState newState)
        {
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                var oldState = _lastState;
                _lastState = newState;

                if (_disposed)
                    return new StateRetryDecision(oldState, newState, false, 0, false);

                if (newState == MediaPlaybackState.Playing)
                {
                    TryResetRetryBudgetLocked(now);
                    return new StateRetryDecision(oldState, newState, false, 0, false);
                }

                if (_seekInFlight)
                    return new StateRetryDecision(oldState, newState, false, 0, false);

                var (retry, attempt, logExhausted) = TryConsumePlayRetryLocked(newState, now);
                return new StateRetryDecision(oldState, newState, retry, attempt, logExhausted);
            }
        }

        public StateRetryDecision OnBufferingEnded(MediaPlaybackState currentState)
        {
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                var oldState = _lastState;
                _lastState = currentState;

                if (_disposed)
                    return new StateRetryDecision(oldState, currentState, false, 0, false);

                if (currentState == MediaPlaybackState.Playing)
                {
                    TryResetRetryBudgetLocked(now);
                    return new StateRetryDecision(oldState, currentState, false, 0, false);
                }

                if (_seekInFlight)
                    return new StateRetryDecision(oldState, currentState, false, 0, false);

                var (retry, attempt, logExhausted) = TryConsumePlayRetryLocked(currentState, now);
                return new StateRetryDecision(oldState, currentState, retry, attempt, logExhausted);
            }
        }

        public void ResetForStop()
        {
            lock (_gate)
            {
                _desiredPlaying = false;
                _deferredPlayPending = false;
                _seekInFlight = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
                _lastState = MediaPlaybackState.None;
            }
        }

        public void MarkDisposed()
        {
            lock (_gate)
            {
                _disposed = true;
                _desiredPlaying = false;
                _deferredPlayPending = false;
                _seekInFlight = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
            }
        }

        private void TryResetRetryBudgetLocked(long nowQpc)
        {
            // 若刚刚补发过 Play() 并在 1 秒内抖动回 Playing -> Paused，保留重试计数防止乒乓死循环
            if (_playRetryCount > 0 && (!_hasPlayRetryQpc || nowQpc - _lastPlayRetryQpcTicks >= StablePlayingResetTicks))
            {
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
            }
        }

        private (bool retry, int attempt, bool logExhausted) TryConsumePlayRetryLocked(MediaPlaybackState state, long nowQpc)
        {
            if (!_desiredPlaying || state != MediaPlaybackState.Paused)
                return (false, 0, false);

            if (_playRetryCount >= MaxPlayRetries)
            {
                if (_retryExhaustedLogged)
                    return (false, _playRetryCount, false);
                _retryExhaustedLogged = true;
                return (false, _playRetryCount, true);
            }

            _playRetryCount++;
            _lastPlayRetryQpcTicks = nowQpc;
            _hasPlayRetryQpc = true;
            return (true, _playRetryCount, false);
        }

        private static long DefaultQpcTicks()
            => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
    }

    private sealed class MediaOpenFailedException(string message) : InvalidOperationException(message);

    private readonly MediaPlayer _player;
    private readonly WinRtAudioClock _clock;
    private readonly Action<string>? _log;
    private readonly PlaybackStateMachine _state = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _diagGate = new();
    private readonly Dictionary<string, (string Signature, long TickMs)> _diagHistory = new(StringComparer.Ordinal);
    private MediaSource? _mediaSource;
    private HttpRangeRandomAccessStream? _rangeStream;
    private volatile bool _starting;
    private volatile bool _disposed;

    internal CancellationToken DisposeTokenForTest => _disposeCts.Token;

    internal static bool ShouldSignalStartFault(bool disposed, bool cancellationRequested)
        => !disposed && !cancellationRequested;

    public AudioRouteKind Route => AudioRouteKind.WinRtDolbyAtmos;
    public IAudioClock Clock => _clock;
    public bool IsSeekInFlight => _state.SeekInFlight;
    public bool DesiredPlaying => _state.DesiredPlaying;
    public bool IsPlayingState => !_disposed && ReadPlaybackStateSafe() == MediaPlaybackState.Playing;
    public bool IsPausedOrStalled => !_disposed && (!_state.DesiredPlaying || ReadPlaybackStateSafe() == MediaPlaybackState.Paused);
    public event Action<string>? Faulted;

    private MediaPlaybackState ReadPlaybackStateSafe()
    {
        try { return _player.PlaybackSession.PlaybackState; }
        catch { return MediaPlaybackState.None; }
    }

    public long ReadCurrentPositionTicks()
    {
        if (_disposed) return -1;
        try { return _player.PlaybackSession.Position.Ticks; }
        catch { return -1; }
    }

    public WinRtDolbyAudioBackend(Action<string>? log = null)
    {
        _log = log;
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AutoPlay = false,
            Volume = 1.0,
            IsMuted = false,
        };
        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.SeekCompleted += OnSeekCompleted;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _player.PlaybackSession.BufferingStarted += OnBufferingStarted;
        _player.PlaybackSession.BufferingEnded += OnBufferingEnded;
        _clock = new WinRtAudioClock(new MediaPlaybackSessionProvider(_player.PlaybackSession));
    }

    public async Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested) return false;

        try
        {
            var probe = await WinRtDolbyCapabilityDetector.ProbeAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return false;
            if (!probe.Supported)
            {
                if (ShouldSignalStartFault(_disposed, cancellationToken.IsCancellationRequested))
                    Faulted?.Invoke(probe.FailureReason ?? "未检测到可用 E-AC-3 解码器");
                return false;
            }

            var selectedDecoder = string.IsNullOrWhiteSpace(probe.DecoderDisplayName)
                ? "未知"
                : probe.DecoderDisplayName;
            Log($"WinRT 杜比后端探测通过，选用解码器: {selectedDecoder} (status={probe.DecoderStatusName ?? "Unknown"}, inboxOnly={probe.IsInboxFallbackOnly})");

            var sourceMode = AudioSinkRouter.ResolveWinRtSourceMode(request);
            if (sourceMode == WinRtAudioSourceMode.None)
            {
                if (ShouldSignalStartFault(_disposed, cancellationToken.IsCancellationRequested))
                    Faulted?.Invoke("WinRT 杜比后端无可用音轨地址");
                return false;
            }

            var effRef = string.IsNullOrWhiteSpace(request.Referrer)
                ? FlyleafOptionsBuilder.DefaultReferrer
                : request.Referrer!.Trim();
            var effUa = string.IsNullOrWhiteSpace(request.UserAgent)
                ? FlyleafOptionsBuilder.DefaultUserAgent
                : request.UserAgent!.Trim();

            ReleaseSources();

            _starting = true;
            try
            {
                MediaPlaybackItem item;
                if (sourceMode == WinRtAudioSourceMode.LoopbackProxy)
                {
                    var uriText = !string.IsNullOrWhiteSpace(request.ProxyAudioUrl)
                        && Uri.TryCreate(request.ProxyAudioUrl, UriKind.Absolute, out var pUri)
                        && (pUri.IsFile || (!request.PlayCacheDisabled && pUri.IsLoopback))
                        ? request.ProxyAudioUrl!
                        : request.OriginalAudioUrl!;
                    var proxyUri = new Uri(uriText);
                    _mediaSource = MediaSource.CreateFromUri(proxyUri);

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    try
                    {
                        item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                    }
                    catch (MediaOpenFailedException ex) when (
                        !_disposed
                        && !cancellationToken.IsCancellationRequested
                        && IsLoopbackHttpUri(proxyUri))
                    {
                        Log($"WinRT 回环代理直开失败，自动回退 HttpRangeRandomAccessStream(audio/mp4): {ex.Message}");
                        ReleaseSources();
                        _rangeStream = await HttpRangeRandomAccessStream.OpenAsync(
                            proxyUri,
                            effRef,
                            effUa,
                            "audio/mp4",
                            cancellationToken: cancellationToken).ConfigureAwait(false);

                        cancellationToken.ThrowIfCancellationRequested();
                        if (_disposed)
                        {
                            ReleaseSources();
                            return false;
                        }

                        _mediaSource = MediaSource.CreateFromStream(_rangeStream, _rangeStream.ContentType);
                        item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    var url = request.OriginalAudioUrl ?? request.ProxyAudioUrl!;
                    _rangeStream = await HttpRangeRandomAccessStream.OpenAsync(
                        new Uri(url),
                        effRef,
                        effUa,
                        "audio/mp4",
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    _mediaSource = MediaSource.CreateFromStream(_rangeStream, _rangeStream.ContentType);
                    item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                }

                if (_disposed)
                {
                    ReleaseSources();
                    return false;
                }

                var audioTracks = item.AudioTracks;
                if (audioTracks.Count == 0)
                {
                    if (ShouldSignalStartFault(_disposed, cancellationToken.IsCancellationRequested))
                        Faulted?.Invoke("WinRT MediaPlayer 未检测到有效音轨");
                    ReleaseSources();
                    return false;
                }

                var support = audioTracks[0].SupportInfo;
                var eval = WinRtDolbyCapabilityDetector.EvaluateTrackSupport(
                    support.DecoderStatus,
                    hasNonInboxAtmosDecoder: probe.Supported && !probe.IsInboxFallbackOnly,
                    decoderDisplayName: probe.DecoderDisplayName);
                if (!eval.Supported)
                {
                    if (ShouldSignalStartFault(_disposed, cancellationToken.IsCancellationRequested))
                        Faulted?.Invoke(eval.FailureReason ?? "音轨解码能力检查未通过");
                    ReleaseSources();
                    return false;
                }

                Log($"WinRT 音轨解码校验通过，解码器: {eval.DecoderDisplayName ?? selectedDecoder} (status={eval.DecoderStatusName ?? "Unknown"}, inboxOnly={eval.IsInboxFallbackOnly})");
            }
            finally
            {
                _starting = false;
            }

            _clock.IsActive = true;
            _clock.IsDiscontinuous = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            ReleaseSources();
            return false;
        }
        catch (Exception ex)
        {
            if (ShouldSignalStartFault(_disposed, cancellationToken.IsCancellationRequested))
                Faulted?.Invoke($"WinRT 杜比后端启动失败: {ex.Message}");
            ReleaseSources();
            return false;
        }
    }

    private static bool IsLoopbackHttpUri(Uri uri)
        => uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task<MediaPlaybackItem> OpenAndWaitAsync(MediaSource mediaSource, CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var effectiveToken = linkedCts.Token;
        if (_disposed || effectiveToken.IsCancellationRequested)
            throw new OperationCanceledException(effectiveToken);

        var openedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleOpened(MediaPlayer s, object a) => openedTcs.TrySetResult(true);
        void HandleFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => openedTcs.TrySetException(new MediaOpenFailedException($"WinRT MediaPlayer 打开失败: {a.Error} ({a.ErrorMessage})"));

        try { _player.MediaOpened += HandleOpened; }
        catch when (_disposed) { throw new OperationCanceledException(effectiveToken); }
        try { _player.MediaFailed += HandleFailed; }
        catch when (_disposed)
        {
            try { _player.MediaOpened -= HandleOpened; } catch { }
            throw new OperationCanceledException(effectiveToken);
        }
        try
        {
            var item = new MediaPlaybackItem(mediaSource);
            _player.Source = item;

            // 等待 MediaPlayer 完成管线打开后再校验音轨解码能力，确保后续 Seek/倍速立即生效
            await openedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8), effectiveToken).ConfigureAwait(false);
            return item;
        }
        finally
        {
            try { _player.MediaOpened -= HandleOpened; } catch { }
            try { _player.MediaFailed -= HandleFailed; } catch { }
        }
    }

    private void Log(string message)
    {
        var handler = _log;
        if (handler == null) return;
        try { handler(message); } catch { }
    }

    private void LogDiag(string key, string signature, string message, long minIntervalMs = 200)
    {
        long nowMs = Environment.TickCount64;
        lock (_diagGate)
        {
            if (_diagHistory.TryGetValue(key, out var prev)
                && string.Equals(prev.Signature, signature, StringComparison.Ordinal)
                && nowMs - prev.TickMs < minIntervalMs)
                return;
            _diagHistory[key] = (signature, nowMs);
        }
        Log(message);
    }

    private (bool CanSeek, MediaPlaybackState State, long PosMs) ReadSessionSnapshot(MediaPlaybackSession session)
    {
        bool canSeek = false;
        MediaPlaybackState state = MediaPlaybackState.None;
        long posMs = -1;
        try { canSeek = session.CanSeek; } catch { }
        try { state = session.PlaybackState; } catch { }
        try { posMs = session.Position.Ticks / 10_000L; } catch { }
        return (canSeek, state, posMs);
    }

    private void TryRetryPlay(string reason, int attempt, long posMs, MediaPlaybackState state)
    {
        if (_disposed) return;
        LogDiag(
            "retry-play",
            $"{reason}:{attempt}:{state}",
            $"WinRT 补发 Play(reason={reason}, attempt={attempt}/{PlaybackStateMachine.MaxPlayRetries}, posMs={posMs}, state={state})",
            minIntervalMs: 50);
        try { _player.Play(); } catch { }
    }

    public void Play()
    {
        if (_disposed) return;
        if (!_state.RequestPlay(out bool isSeeking)) return;
        _clock.NotifyPauseResume();
        if (isSeeking)
        {
            // Seek 尚未完成时绝不盲发 _player.Play()，避免触发 Paused -> Buffering -> Paused 与多次重试
            LogDiag(
                "play-deferred",
                "seek-in-flight",
                "WinRT Seek 在途，暂缓 Play() 待 SeekCompleted 后单次恢复",
                minIntervalMs: 100);
            return;
        }
        try { _player.Play(); } catch { }
    }

    public async Task<bool> WarmPlayAndWaitReadyAsync(
        double targetSeconds,
        double rate,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || !double.IsFinite(targetSeconds) || targetSeconds < 0) return false;

        // 后台预热全程强制静音，绝不在切换提交前抢跑出声
        SetMute(true);
        SetVolume(0);
        SetPlaybackRate(double.IsFinite(rate) && rate > 0 ? rate : 1.0);

        var session = _player.PlaybackSession;
        var (canSeek, _, _) = ReadSessionSnapshot(session);
        long targetTicks = TimeSpan.FromSeconds(targetSeconds).Ticks;
        if (targetSeconds > 0.05)
        {
            if (!canSeek)
            {
                Log($"WinRT 后台静音预热跳过: 当前会话不可 Seek (target={targetSeconds:0.###}s)");
                return false;
            }
            Seek(targetSeconds);
        }

        // WinRT 在 Paused 态不会真正下载/解码音频数据，必须在静音态下调用 Play() 触发缓冲并推进
        Play();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var effectiveToken = linkedCts.Token;
        if (effectiveToken.IsCancellationRequested) return false;

        int failed = 0;
        void HandleMediaFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => Interlocked.Exchange(ref failed, 1);

        try { _player.MediaFailed += HandleMediaFailed; }
        catch { return false; }
        try
        {
            var tracker = new PrewarmProgressTracker();
            var nudgeTracker = new PrewarmPausedNudgeTracker();
            var deadline = Environment.TickCount64 + Math.Max(200L, (long)timeout.TotalMilliseconds);
            while (!_disposed && !effectiveToken.IsCancellationRequested && Volatile.Read(ref failed) == 0)
            {
                var (_, state, _) = ReadSessionSnapshot(session);
                long posTicks = ReadCurrentPositionTicks();
                bool seekInFlight = _state.SeekInFlight;
                if (tracker.Evaluate(seekInFlight, state, posTicks, targetTicks))
                    return true;

                long nowMs = Environment.TickCount64;
                if (nudgeTracker.ShouldNudge(seekInFlight, _state.DesiredPlaying, state, nowMs, out var nudgeAttempt))
                {
                    long curPosMs = posTicks >= 0 ? posTicks / 10_000L : -1;
                    LogDiag(
                        "prewarm-nudge-play",
                        $"warm:{nudgeAttempt}:{state}",
                        $"WinRT 预热停滞补发 Play(attempt={nudgeAttempt}/{PrewarmPausedNudgeTracker.MaxNudges}, posMs={curPosMs}, targetMs={targetTicks / 10_000L}, state={state})",
                        minIntervalMs: 50);
                    try { _player.Play(); } catch { }
                }

                if (nowMs >= deadline)
                {
                    long finalPosMs = posTicks >= 0 ? posTicks / 10_000L : -1;
                    Log($"WinRT 后台静音预热超时(state={state}, posMs={finalPosMs}, targetMs={targetTicks / 10_000L}, seekInFlight={seekInFlight}, hasBaseline={tracker.HasBaseline}, nudges={nudgeTracker.NudgeCount})");
                    return false;
                }

                try { await Task.Delay(25, effectiveToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            return false;
        }
        finally
        {
            try { _player.MediaFailed -= HandleMediaFailed; } catch { }
        }
    }

    internal static bool HasRemainingAlignBudget(long nowMs, long deadlineMs)
        => nowMs < deadlineMs;

    public async Task<bool> AlignToLivePositionAsync(
        Func<double> readLiveTargetSeconds,
        double toleranceSeconds,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || readLiveTargetSeconds == null) return false;
        double tolerance = Math.Max(0.05, toleranceSeconds);
        var session = _player.PlaybackSession;
        var deadline = Environment.TickCount64 + Math.Max(150L, (long)timeout.TotalMilliseconds);
        var nudgeTracker = new PrewarmPausedNudgeTracker();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
                return false;
            if (!HasRemainingAlignBudget(Environment.TickCount64, deadline))
                break;

            double liveSec = readLiveTargetSeconds();
            if (!double.IsFinite(liveSec) || liveSec < 0)
                return false;

            long posTicks = ReadCurrentPositionTicks();
            double posSec = posTicks >= 0 ? posTicks / 10_000_000.0 : -1;
            if (posSec >= 0 && Math.Abs(liveSec - posSec) <= tolerance && !_state.SeekInFlight && IsPlayingState)
                return true;

            var (canSeek, _, _) = ReadSessionSnapshot(session);
            if (!canSeek)
                return IsPlayingState;

            long targetTicks = TimeSpan.FromSeconds(liveSec).Ticks;
            Seek(liveSec);
            if (!_state.DesiredPlaying)
                Play();

            var tracker = new PrewarmProgressTracker();
            long passDeadline = Math.Min(deadline, Environment.TickCount64 + 1_200L);
            while (!_disposed && !cancellationToken.IsCancellationRequested)
            {
                var (_, state, _) = ReadSessionSnapshot(session);
                long curTicks = ReadCurrentPositionTicks();
                bool seekInFlight = _state.SeekInFlight;
                if (tracker.Evaluate(seekInFlight, state, curTicks, targetTicks))
                    break;

                long nowMs = Environment.TickCount64;
                if (nudgeTracker.ShouldNudge(seekInFlight, _state.DesiredPlaying, state, nowMs, out var nudgeAttempt))
                {
                    long curPosMs = curTicks >= 0 ? curTicks / 10_000L : -1;
                    LogDiag(
                        "prewarm-nudge-play",
                        $"align:{nudgeAttempt}:{state}",
                        $"WinRT 对齐停滞补发 Play(attempt={nudgeAttempt}/{PrewarmPausedNudgeTracker.MaxNudges}, posMs={curPosMs}, targetMs={targetTicks / 10_000L}, state={state})",
                        minIntervalMs: 50);
                    try { _player.Play(); } catch { }
                }

                if (nowMs >= passDeadline)
                    break;

                try { await Task.Delay(20, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
        }

        return !_disposed && !_state.SeekInFlight && IsPlayingState;
    }

    public async Task<bool> SeekAndWaitReadyAsync(double seconds, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0) return false;
        if (seconds <= 0.05) return true;

        var session = _player.PlaybackSession;
        var (canSeek, _, _) = ReadSessionSnapshot(session);
        if (!canSeek)
        {
            Log($"WinRT 预缓冲 Seek 跳过: 当前会话不可 Seek (target={seconds:0.###}s)");
            return false;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var effectiveToken = linkedCts.Token;
        if (effectiveToken.IsCancellationRequested) return false;

        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleSeekCompleted(MediaPlaybackSession s, object a)
        {
            if (!_state.SeekInFlight)
                readyTcs.TrySetResult(true);
        }
        void HandleMediaFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => readyTcs.TrySetResult(false);

        try { session.SeekCompleted += HandleSeekCompleted; }
        catch { return false; }
        try { _player.MediaFailed += HandleMediaFailed; }
        catch
        {
            try { session.SeekCompleted -= HandleSeekCompleted; } catch { }
            return false;
        }
        try
        {
            Seek(seconds);
            if (!_state.SeekInFlight)
                return readyTcs.Task.IsCompletedSuccessfully && readyTcs.Task.Result;

            return await readyTcs.Task.WaitAsync(timeout, effectiveToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { session.SeekCompleted -= HandleSeekCompleted; } catch { }
            try { _player.MediaFailed -= HandleMediaFailed; } catch { }
        }
    }

    public void Pause()
    {
        if (_disposed) return;
        if (!_state.RequestPause()) return;
        _clock.NotifyPauseResume();
        try { _player.Pause(); } catch { }
    }

    public void Seek(double seconds)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0) return;
        try
        {
            var target = TimeSpan.FromSeconds(seconds);
            long targetMs = target.Ticks / 10_000L;
            var session = _player.PlaybackSession;
            var (canSeek, state, _) = ReadSessionSnapshot(session);

            var action = _state.RequestSeek(target.Ticks);
            if (action == SeekRequestAction.Ignored) return;

            _clock.NotifySeek(target.Ticks);
            var mode = action switch
            {
                SeekRequestAction.Dispatch => "dispatch",
                SeekRequestAction.Coalesce => "coalesce",
                SeekRequestAction.TimeoutDispatch => "timeout-dispatch",
                _ => "ignored",
            };
            LogDiag(
                "seek",
                $"{targetMs}:{canSeek}:{state}:{mode}",
                $"WinRT Seek(targetMs={targetMs}, canSeek={canSeek}, state={state}, mode={mode})",
                minIntervalMs: 250);

            if (action is SeekRequestAction.Dispatch or SeekRequestAction.TimeoutDispatch)
            {
                try
                {
                    session.Position = target;
                }
                catch
                {
                    bool hadDeferredPlay = _state.MarkSeekDispatchFailed();
                    _clock.NotifySeekCompleted();
                    if (hadDeferredPlay)
                    {
                        DispatchDeferredPlayAsync(
                            canResume: () => !_disposed && _state.DesiredPlaying && !_state.SeekInFlight,
                            playAction: () => _player.Play());
                    }
                }
            }
        }
        catch { }
    }

    public void SetVolume(double volume)
    {
        if (_disposed) return;
        try { _player.Volume = Math.Clamp(volume / 100.0, 0.0, 1.0); } catch { }
    }

    public void SetMute(bool mute)
    {
        if (_disposed) return;
        try { _player.IsMuted = mute; } catch { }
    }

    public void SetPlaybackRate(double rate)
    {
        if (_disposed || !double.IsFinite(rate) || rate <= 0) return;
        try { _player.PlaybackSession.PlaybackRate = rate; } catch { }
    }

    public void Stop()
    {
        _state.ResetForStop();
        _clock.IsActive = false;
        if (_disposed) return;
        try { _player.Pause(); } catch { }
        try { _player.Source = null; } catch { }
        ReleaseSources();
    }

    private void OnSeekCompleted(MediaPlaybackSession sender, object args)
    {
        if (_disposed) return;
        var (_, state, actualMs) = ReadSessionSnapshot(sender);
        var decision = _state.OnSeekCompleted(state);

        if (decision.CoalescedTargetTicks is { } nextTicks)
        {
            long nextMs = nextTicks / 10_000L;
            LogDiag(
                "seek-completed",
                $"{actualMs}:{state}:{_state.DesiredPlaying}:coalesced:{nextMs}",
                $"WinRT SeekCompleted(actualMs={actualMs}, state={state}, desiredPlaying={_state.DesiredPlaying}, next=coalesced:{nextMs})",
                minIntervalMs: 100);
            _clock.NotifySeek(nextTicks);
            try
            {
                sender.Position = TimeSpan.FromTicks(nextTicks);
            }
            catch
            {
                bool hadDeferredPlay = _state.MarkSeekDispatchFailed();
                _clock.NotifySeekCompleted();
                if (hadDeferredPlay)
                {
                    DispatchDeferredPlayAsync(
                        canResume: () => !_disposed && _state.DesiredPlaying && !_state.SeekInFlight,
                        playAction: () => _player.Play());
                }
            }
            return;
        }

        if (decision.NotifyClockSeekCompleted)
            _clock.NotifySeekCompleted();

        var nextText = decision.ShouldResumeDeferredPlay
            ? "resumePlay"
            : decision.ShouldRetryPlay
                ? $"retryPlay:{decision.RetryAttempt}"
                : decision.LogRetryExhausted ? "retryExhausted" : "none";
        LogDiag(
            "seek-completed",
            $"{actualMs}:{state}:{_state.DesiredPlaying}:{nextText}",
            $"WinRT SeekCompleted(actualMs={actualMs}, state={state}, desiredPlaying={_state.DesiredPlaying}, next={nextText})",
            minIntervalMs: 100);

        if (decision.ShouldResumeDeferredPlay)
        {
            DispatchDeferredPlayAsync(
                canResume: () => !_disposed && _state.DesiredPlaying && !_state.SeekInFlight,
                playAction: () => _player.Play());
        }
        else if (decision.ShouldRetryPlay)
            TryRetryPlay("SeekCompleted", decision.RetryAttempt, actualMs, state);
        else if (decision.LogRetryExhausted)
            Log($"WinRT 补发 Play 已达上限({PlaybackStateMachine.MaxPlayRetries}), reason=SeekCompleted, posMs={actualMs}, state={state}");
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        if (_disposed || _starting) return;
        var (_, state, posMs) = ReadSessionSnapshot(sender);
        var decision = _state.OnPlaybackStateChanged(state);

        if (decision.OldState != decision.NewState)
        {
            LogDiag(
                "state-changed",
                $"{decision.OldState}->{decision.NewState}:{posMs}",
                $"WinRT PlaybackStateChanged({decision.OldState} -> {decision.NewState}, posMs={posMs}, desiredPlaying={_state.DesiredPlaying})",
                minIntervalMs: 100);
        }

        if (decision.ShouldRetryPlay)
            TryRetryPlay("PlaybackStateChanged", decision.RetryAttempt, posMs, decision.NewState);
        else if (decision.LogRetryExhausted)
            Log($"WinRT 补发 Play 已达上限({PlaybackStateMachine.MaxPlayRetries}), reason=PlaybackStateChanged, posMs={posMs}, state={decision.NewState}");
    }

    private void OnBufferingStarted(MediaPlaybackSession sender, object args)
    {
        if (_disposed || _starting) return;
        var (_, state, posMs) = ReadSessionSnapshot(sender);
        LogDiag(
            "buffering-started",
            $"{state}",
            $"WinRT BufferingStarted(posMs={posMs}, state={state}, desiredPlaying={_state.DesiredPlaying})",
            minIntervalMs: 500);
    }

    private void OnBufferingEnded(MediaPlaybackSession sender, object args)
    {
        if (_disposed || _starting) return;
        var (_, state, posMs) = ReadSessionSnapshot(sender);
        var decision = _state.OnBufferingEnded(state);

        LogDiag(
            "buffering-ended",
            $"{state}:{decision.ShouldRetryPlay}",
            $"WinRT BufferingEnded(posMs={posMs}, state={state}, desiredPlaying={_state.DesiredPlaying})",
            minIntervalMs: 250);

        if (decision.ShouldRetryPlay)
            TryRetryPlay("BufferingEnded", decision.RetryAttempt, posMs, decision.NewState);
        else if (decision.LogRetryExhausted)
            Log($"WinRT 补发 Play 已达上限({PlaybackStateMachine.MaxPlayRetries}), reason=BufferingEnded, posMs={posMs}, state={decision.NewState}");
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (_disposed || _starting) return;
        Faulted?.Invoke($"WinRT MediaPlayer 播放失败: {args.Error} ({args.ErrorMessage})");
    }

    private void ReleaseSources(bool clearPlayerSource = true)
    {
        if (clearPlayerSource)
        {
            try { _player.Source = null; } catch { }
        }
        try { _mediaSource?.Dispose(); } catch { }
        _mediaSource = null;
        try { _rangeStream?.Dispose(); } catch { }
        _rangeStream = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _state.MarkDisposed();
        try { _disposeCts.Cancel(); } catch { }
        _clock.Detach();
        try { _player.MediaFailed -= OnMediaFailed; } catch { }
        try { _player.PlaybackSession.SeekCompleted -= OnSeekCompleted; } catch { }
        try { _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged; } catch { }
        try { _player.PlaybackSession.BufferingStarted -= OnBufferingStarted; } catch { }
        try { _player.PlaybackSession.BufferingEnded -= OnBufferingEnded; } catch { }
        try { _player.Pause(); } catch { }
        try { _player.Source = null; } catch { }
        ReleaseSources(clearPlayerSource: false);
        try { _player.Dispose(); } catch { }
    }

    private sealed class MediaPlaybackSessionProvider(MediaPlaybackSession session) : IWinRtPositionProvider
    {
        public TimeSpan Position => session.Position;
        public double PlaybackRate => session.PlaybackRate;
        public bool IsPlaying => session.PlaybackState == MediaPlaybackState.Playing;
    }
}
