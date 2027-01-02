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
        bool ShouldResumeDeferredPlay = false,
        bool IsStale = false,
        long DispatchedGeneration = 0);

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
        public const long MinAdvanceTicks = 15L * 10_000;            // 15ms
        public const long ShortTargetThresholdTicks = 50L * 10_000;  // 0.05s
        public const long ShortTargetEpsilonTicks = 250L * 10_000;   // 250ms
        public const long LargeTargetTicks = 2_000L * 10_000;        // 2s
        public const long UnseekedPositionTicks = 500L * 10_000;     // 0.5s
        private long? _playingBaselineTicks;

        public readonly bool HasBaseline => _playingBaselineTicks.HasValue;

        public bool Evaluate(bool isSeekInFlight, MediaPlaybackState state, long positionTicks, long targetTicks)
        {
            if (isSeekInFlight || state != MediaPlaybackState.Playing || positionTicks < 0)
            {
                _playingBaselineTicks = null;
                return false;
            }

            if (targetTicks > LargeTargetTicks)
            {
                if (positionTicks < UnseekedPositionTicks)
                {
                    _playingBaselineTicks = null;
                    return false;
                }
            }
            else if (targetTicks > ShortTargetThresholdTicks)
            {
                long epsilon = Math.Min(ShortTargetEpsilonTicks, targetTicks / 2);
                if (positionTicks < targetTicks - epsilon)
                {
                    _playingBaselineTicks = null;
                    return false;
                }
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

    internal enum PausedNudgeAction
    {
        None,
        PlayOnly,
        PauseThenPlay,
        NudgePositionThenPlay,
    }

    /// <summary>
    /// 跟踪预热或对齐期间“非 Seek 在途但仍停滞在 Paused”的持续时长，按节流、上限与动作升级补发恢复。
    /// 第 1 次仅补发 Play()；第 2~3 次执行 Pause() → 短暂让出 → Play()；第 4 次执行微调 Position 后再 Play()。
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

        public static PausedNudgeAction ResolveActionForAttempt(int attempt)
            => attempt switch
            {
                <= 0 => PausedNudgeAction.None,
                1 => PausedNudgeAction.PlayOnly,
                2 or 3 => PausedNudgeAction.PauseThenPlay,
                _ => PausedNudgeAction.NudgePositionThenPlay,
            };

        public bool ShouldNudge(
            bool isSeekInFlight,
            bool desiredPlaying,
            MediaPlaybackState state,
            long nowMs,
            out int attempt)
            => ShouldNudge(isSeekInFlight, desiredPlaying, state, nowMs, out attempt, out _);

        public bool ShouldNudge(
            bool isSeekInFlight,
            bool desiredPlaying,
            MediaPlaybackState state,
            long nowMs,
            out int attempt,
            out PausedNudgeAction action)
        {
            attempt = 0;
            action = PausedNudgeAction.None;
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
            action = ResolveActionForAttempt(_nudgeCount);
            return true;
        }
    }

    /// <summary>
    /// 跟踪预热期间 <c>seekInFlight=true &amp;&amp; state=Playing</c> 且位置冻结的卡滞时长，
    /// 触发有界 <c>Pause -> Play</c> 刷新以促发 Media Foundation 释放 <c>SeekCompleted</c>。
    /// </summary>
    internal struct PrewarmSeekStallNudgeTracker
    {
        public const long InitialDelayMs = 500;
        public const long RepeatIntervalMs = 700;
        public const int MaxNudges = 2;
        public const long AdvanceEpsilonTicks = 15L * 10_000;

        private bool _tracking;
        private long _anchorPosTicks;
        private long _frozenSinceMs;
        private bool _hasNudged;
        private long _lastNudgeMs;
        private int _nudgeCount;

        public readonly int NudgeCount => _nudgeCount;

        public bool ShouldNudge(
            bool isSeekInFlight,
            bool desiredPlaying,
            MediaPlaybackState state,
            long positionTicks,
            long nowMs,
            out int attempt)
        {
            attempt = 0;
            if (!isSeekInFlight || !desiredPlaying || state != MediaPlaybackState.Playing || positionTicks < 0)
            {
                _tracking = false;
                return false;
            }

            if (_nudgeCount >= MaxNudges)
                return false;

            if (!_tracking || Math.Abs(positionTicks - _anchorPosTicks) >= AdvanceEpsilonTicks)
            {
                _tracking = true;
                _anchorPosTicks = positionTicks;
                _frozenSinceMs = nowMs;
                return false;
            }

            if (nowMs - _frozenSinceMs < InitialDelayMs)
                return false;

            if (_hasNudged && nowMs - _lastNudgeMs < RepeatIntervalMs)
                return false;

            _nudgeCount++;
            _hasNudged = true;
            _lastNudgeMs = nowMs;
            attempt = _nudgeCount;
            return true;
        }
    }

    internal static double ComputePositionNudgeTargetSeconds(double currentSeconds, double fallbackTargetSeconds)
    {
        double baseSec = double.IsFinite(currentSeconds) && currentSeconds >= 0
            ? currentSeconds
            : (double.IsFinite(fallbackTargetSeconds) && fallbackTargetSeconds >= 0 ? fallbackTargetSeconds : 0);
        // 优先向回微调 15ms，避免在片尾附近向前微调触发越界 EOF
        return baseSec > 0.05
            ? Math.Max(0, baseSec - 0.015)
            : baseSec + 0.015;
    }

    internal static async Task<bool> ExecutePausedNudgeAsync(
        PausedNudgeAction action,
        bool canSeek,
        double currentSeconds,
        double fallbackTargetSeconds,
        Func<bool> canContinue,
        Action rawPlay,
        Action rawPause,
        Action<double> seekAndPlay,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken cancellationToken)
    {
        if (action == PausedNudgeAction.None || !canContinue())
            return false;

        if (action == PausedNudgeAction.PlayOnly)
        {
            rawPlay();
            return true;
        }

        if (action == PausedNudgeAction.PauseThenPlay)
        {
            rawPause();
            try { await delayAsync(30, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            if (!canContinue()) return false;
            rawPlay();
            return true;
        }

        rawPause();
        try { await delayAsync(25, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        if (!canContinue()) return false;

        if (canSeek)
        {
            double nudged = ComputePositionNudgeTargetSeconds(currentSeconds, fallbackTargetSeconds);
            seekAndPlay(nudged);
        }
        else
        {
            rawPlay();
        }
        return true;
    }

    internal static bool ExecuteStalledPlayRecovery(
        int attempt,
        bool canSeek,
        double currentSeconds,
        double fallbackTargetSeconds,
        Func<bool> canContinue,
        Action rawPlay,
        Action rawPause,
        Action<double> seekAndPlay,
        Action<int> sleep,
        out PausedNudgeAction action)
    {
        action = attempt <= 2
            ? PausedNudgeAction.PauseThenPlay
            : PausedNudgeAction.NudgePositionThenPlay;
        if (!canContinue())
            return false;

        rawPause();
        sleep(action == PausedNudgeAction.PauseThenPlay ? 30 : 25);
        if (!canContinue())
            return false;

        if (action == PausedNudgeAction.NudgePositionThenPlay && canSeek)
        {
            double nudged = ComputePositionNudgeTargetSeconds(currentSeconds, fallbackTargetSeconds);
            seekAndPlay(nudged);
        }
        else
        {
            rawPlay();
        }
        return true;
    }

    /// <summary>
    /// 执行冷启动安全预热：若会话尚未进入过 Playing 且目标位置大于 0.05s，
    /// 先在静音态调用 Play() 唤醒管线并等待脱离冷态，再执行 Seek 与后续推进校验；避免 Seek-before-Play 假死。
    /// </summary>
    internal static async Task<bool> ExecuteColdStartWarmPlayAsync(
        bool isColdStart,
        double targetSeconds,
        Func<bool> canSeekProvider,
        Func<MediaPlaybackState> readState,
        Func<long> readPositionTicks,
        Func<bool> readSeekInFlight,
        Func<bool> readDesiredPlaying,
        Func<bool> shouldContinue,
        Action play,
        Action rawPlay,
        Action rawPause,
        Action<double> seek,
        Func<long> nowMsProvider,
        Func<int, CancellationToken, Task> delayAsync,
        Action<string>? log,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action? onAbortPause = null,
        Action? onSeekDispatched = null,
        Func<bool>? beginInternalPause = null,
        Action? endInternalPause = null,
        Func<long>? readSeekGeneration = null,
        Func<long, bool>? beginSeekStallNudge = null,
        Func<long, bool, bool>? endSeekStallNudge = null)
    {
        if (!shouldContinue() || cancellationToken.IsCancellationRequested || !double.IsFinite(targetSeconds) || targetSeconds < 0)
            return false;

        long totalBudgetMs = Math.Max(200L, (long)timeout.TotalMilliseconds);
        long startMs = nowMsProvider();
        long deadlineMs = startMs + totalBudgetMs;
        long targetTicks = TimeSpan.FromSeconds(targetSeconds).Ticks;
        long targetMs = targetTicks / 10_000L;
        bool needSeek = targetSeconds > 0.05;
        bool awakened = !isColdStart;
        bool playIssued = false;
        bool succeeded = false;

        try
        {
            if (isColdStart && needSeek)
            {
                var initState = readState();
                long initPosTicks = readPositionTicks();
                long initPosMs = initPosTicks >= 0 ? initPosTicks / 10_000L : -1;
                log?.Invoke($"WinRT 冷启动静音唤醒(先 Play 后 Seek): coldStart=True, state={initState}, posMs={initPosMs}, targetMs={targetMs}");
                playIssued = true;
                play();

                long wakeWindowMs = Math.Clamp(totalBudgetMs / 3, 250L, 900L);
                long wakeDeadlineMs = Math.Min(deadlineMs, startMs + wakeWindowMs);
                bool wakeBounceTried = false;
                bool sawBuffering = false;

                while (shouldContinue() && !cancellationToken.IsCancellationRequested)
                {
                    var wakeState = readState();
                    long wakePosTicks = readPositionTicks();
                    if (wakeState == MediaPlaybackState.Buffering)
                        sawBuffering = true;
                    if (wakeState == MediaPlaybackState.Playing || wakePosTicks > 0)
                    {
                        awakened = true;
                        break;
                    }

                    long nowWakeMs = nowMsProvider();
                    if (!wakeBounceTried && nowWakeMs - startMs >= 180L && wakeState == MediaPlaybackState.Paused)
                    {
                        wakeBounceTried = true;
                        bool internalPause = beginInternalPause?.Invoke() ?? false;
                        try
                        {
                            rawPause();
                            try { await delayAsync(25, cancellationToken).ConfigureAwait(false); }
                            catch (OperationCanceledException) { return false; }
                        }
                        finally
                        {
                            if (internalPause) endInternalPause?.Invoke();
                        }
                        if (!shouldContinue() || cancellationToken.IsCancellationRequested) return false;
                        if (readDesiredPlaying())
                            rawPlay();
                    }

                    if (nowWakeMs >= wakeDeadlineMs)
                    {
                        awakened = sawBuffering;
                        break;
                    }

                    try { await delayAsync(20, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                }

                if (!shouldContinue() || cancellationToken.IsCancellationRequested)
                    return false;

                if (!canSeekProvider())
                {
                    log?.Invoke($"WinRT 后台静音预热跳过: 当前会话不可 Seek (coldStart=True, awakened={awakened}, targetMs={targetMs})");
                    return false;
                }

                // 管线唤醒后先短暂 Pause 再在 Paused 态执行目标 Seek，避免 Media Foundation 在 Playing 态下长期不派发 SeekCompleted
                bool preSeekPause = beginInternalPause?.Invoke() ?? false;
                try
                {
                    rawPause();
                    try { await delayAsync(25, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                }
                finally
                {
                    if (preSeekPause) endInternalPause?.Invoke();
                }
                if (!shouldContinue() || cancellationToken.IsCancellationRequested)
                    return false;

                var postWakeState = readState();
                long postWakePosTicks = readPositionTicks();
                long postWakePosMs = postWakePosTicks >= 0 ? postWakePosTicks / 10_000L : -1;
                log?.Invoke($"WinRT 冷启动唤醒完成，执行目标 Seek(coldStart=True, awakened={awakened}, state={postWakeState}, posMs={postWakePosMs}, targetMs={targetMs})");
                seek(targetSeconds);
                onSeekDispatched?.Invoke();
                playIssued = true;
                play();
            }
            else
            {
                if (needSeek)
                {
                    if (!canSeekProvider())
                    {
                        log?.Invoke($"WinRT 后台静音预热跳过: 当前会话不可 Seek (coldStart={isColdStart}, target={targetSeconds:0.###}s)");
                        return false;
                    }
                    seek(targetSeconds);
                    onSeekDispatched?.Invoke();
                }

                // WinRT 在 Paused 态不会真正下载/解码音频数据，必须在静音态下调用 Play() 触发缓冲并推进
                playIssued = true;
                play();
            }

            var tracker = new PrewarmProgressTracker();
            var nudgeTracker = new PrewarmPausedNudgeTracker();
            var seekStallTracker = new PrewarmSeekStallNudgeTracker();
            while (shouldContinue() && !cancellationToken.IsCancellationRequested)
            {
                var state = readState();
                long posTicks = readPositionTicks();
                bool seekInFlight = readSeekInFlight();
                if (state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering)
                    awakened = true;

                if (tracker.Evaluate(seekInFlight, state, posTicks, targetTicks))
                {
                    succeeded = true;
                    return true;
                }

                long nowMs = nowMsProvider();
                if (seekStallTracker.ShouldNudge(seekInFlight, readDesiredPlaying(), state, posTicks, nowMs, out var seekNudgeAttempt))
                {
                    long seekGen = readSeekGeneration?.Invoke() ?? 0;
                    bool enteredNudge = beginSeekStallNudge == null || beginSeekStallNudge(seekGen);
                    if (enteredNudge)
                    {
                        long curPosMs = posTicks >= 0 ? posTicks / 10_000L : -1;
                        log?.Invoke($"WinRT 预热 Seek 卡滞刷新(attempt={seekNudgeAttempt}/{PrewarmSeekStallNudgeTracker.MaxNudges}, coldStart={isColdStart}, state={state}, posMs={curPosMs}, targetMs={targetMs})");
                        bool aborted = false;
                        bool shouldResume = false;
                        try
                        {
                            rawPause();
                            try { await delayAsync(30, cancellationToken).ConfigureAwait(false); }
                            catch (OperationCanceledException)
                            {
                                aborted = true;
                                return false;
                            }
                            aborted = !shouldContinue() || cancellationToken.IsCancellationRequested;
                        }
                        finally
                        {
                            shouldResume = endSeekStallNudge != null
                                ? endSeekStallNudge(seekGen, aborted)
                                : (!aborted && readDesiredPlaying());
                        }
                        if (aborted)
                            return false;
                        if (shouldResume || (readDesiredPlaying() && readState() == MediaPlaybackState.Paused))
                            rawPlay();
                    }
                }
                else if (nudgeTracker.ShouldNudge(seekInFlight, readDesiredPlaying(), state, nowMs, out var nudgeAttempt, out var nudgeAction))
                {
                    long curPosMs = posTicks >= 0 ? posTicks / 10_000L : -1;
                    double curSec = posTicks >= 0 ? posTicks / 10_000_000.0 : targetSeconds;
                    log?.Invoke($"WinRT 预热停滞恢复(action={nudgeAction}, attempt={nudgeAttempt}/{PrewarmPausedNudgeTracker.MaxNudges}, coldStart={isColdStart}, awakened={awakened}, posMs={curPosMs}, targetMs={targetMs}, state={state})");
                    bool nudged = await ExecutePausedNudgeAsync(
                        nudgeAction,
                        canSeekProvider(),
                        curSec,
                        targetSeconds,
                        () => shouldContinue() && !cancellationToken.IsCancellationRequested && readDesiredPlaying() && !readSeekInFlight(),
                        rawPlay,
                        rawPause,
                        sec =>
                        {
                            seek(sec);
                            onSeekDispatched?.Invoke();
                            play();
                        },
                        delayAsync,
                        cancellationToken).ConfigureAwait(false);
                    if (!nudged && (!shouldContinue() || cancellationToken.IsCancellationRequested))
                        return false;
                }

                if (nowMs >= deadlineMs)
                {
                    long finalPosMs = posTicks >= 0 ? posTicks / 10_000L : -1;
                    log?.Invoke($"WinRT 后台静音预热超时(coldStart={isColdStart}, awakened={awakened}, state={state}, posMs={finalPosMs}, targetMs={targetMs}, seekInFlight={seekInFlight}, hasBaseline={tracker.HasBaseline}, nudges={nudgeTracker.NudgeCount})");
                    return false;
                }

                try { await delayAsync(25, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            return false;
        }
        finally
        {
            if (playIssued && !succeeded)
                onAbortPause?.Invoke();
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
    /// 维护冷唤醒/预热会话的单飞互斥与代次归属，确保并发调用不重入且只有持有当前代次的会话恢复音量/静音。
    /// </summary>
    internal sealed class ColdWakeSessionGate
    {
        private readonly object _gate = new();
        private long _generation;
        private long _activeGeneration;
        private bool _active;

        public bool IsActive
        {
            get { lock (_gate) return _active; }
        }

        public long CurrentGeneration
        {
            get { lock (_gate) return _active ? _activeGeneration : 0; }
        }

        public bool TryEnter(out long generation)
        {
            lock (_gate)
            {
                if (_active)
                {
                    generation = 0;
                    return false;
                }
                _active = true;
                _activeGeneration = ++_generation;
                generation = _activeGeneration;
                return true;
            }
        }

        public bool IsOwner(long generation)
        {
            lock (_gate) return _active && generation > 0 && _activeGeneration == generation;
        }

        public bool TryExit(long generation)
        {
            lock (_gate)
            {
                if (!_active || generation <= 0 || _activeGeneration != generation)
                    return false;
                _active = false;
                _activeGeneration = 0;
                return true;
            }
        }
    }

    /// <summary>
    /// 维护 WinRT 后端期望播放态、在途 Seek 合并与有限重试 Play 补发策略（纯状态机，便于单元测试）。
    /// </summary>
    internal sealed class PlaybackStateMachine
    {
        internal const int MaxPlayRetries = 3;
        internal const long SeekCoalesceThresholdTicks = 50L * 10_000;      // 50ms
        internal const long SeekInFlightTimeoutTicks = WinRtAudioClock.SeekPendingTimeoutTicks; // 4s（与 WinRtAudioClock 统一）
        internal const long SeekSupersededMatchToleranceTicks = 1_000L * 10_000; // 1s
        internal const long StablePlayingResetTicks = 1_000L * 10_000;      // 1s

        internal readonly record struct SeekTimeoutExpiryResult(
            bool Expired,
            bool NotifyClockSeekCompleted,
            bool ShouldResumePlay,
            long? CoalescedTargetTicks = null,
            long DispatchedGeneration = 0);

        private readonly object _gate = new();
        private readonly Func<long> _qpcTicksProvider;
        private readonly Action<SeekTimeoutExpiryResult>? _onSeekExpired;

        private bool _desiredPlaying;
        private bool _deferredPlayPending;
        private bool _seekInFlight;
        private long _seekGeneration;
        private long _activeSeekGeneration;
        private int _supersededSeekCount;
        private bool _prewarmInternalPauseActive;
        private long? _activeSeekTargetTicks;
        private long? _pendingSeekTargetTicks;
        private long _seekDeadlineQpcTicks;
        private int _playRetryCount;
        private bool _retryExhaustedLogged;
        private long _lastPlayRetryQpcTicks;
        private bool _hasPlayRetryQpc;
        private MediaPlaybackState _lastState = MediaPlaybackState.None;
        private bool _hasEnteredPlaying;
        private bool _disposed;

        public PlaybackStateMachine(
            Func<long>? qpcTicksProvider = null,
            Action<SeekTimeoutExpiryResult>? onSeekExpired = null)
        {
            _qpcTicksProvider = qpcTicksProvider ?? DefaultQpcTicks;
            _onSeekExpired = onSeekExpired;
        }

        public bool DesiredPlaying
        {
            get { lock (_gate) return _desiredPlaying; }
        }

        public bool HasEnteredPlaying
        {
            get { lock (_gate) return _hasEnteredPlaying; }
        }

        public long ActiveSeekGeneration
        {
            get { lock (_gate) return _activeSeekGeneration; }
        }

        public int SupersededSeekCount
        {
            get { lock (_gate) return _supersededSeekCount; }
        }

        public bool PrewarmInternalPauseActive
        {
            get { lock (_gate) return _prewarmInternalPauseActive; }
        }

        public void NoteObservedState(MediaPlaybackState state)
        {
            if (state != MediaPlaybackState.Playing) return;
            lock (_gate) _hasEnteredPlaying = true;
        }

        public bool SeekInFlight
        {
            get
            {
                long now = _qpcTicksProvider();
                SeekTimeoutExpiryResult expired;
                bool inFlight;
                lock (_gate)
                {
                    expired = ExpireSeekIfTimedOutLocked(now);
                    inFlight = _seekInFlight;
                }
                if (expired.Expired)
                    _onSeekExpired?.Invoke(expired);
                return inFlight;
            }
        }

        /// <summary>幂等检查并清理已超过 4s 上限的在途 Seek 状态（锁外通知时钟与补发 Play）。</summary>
        public SeekTimeoutExpiryResult TryExpireSeekTimeout()
        {
            long now = _qpcTicksProvider();
            SeekTimeoutExpiryResult expired;
            lock (_gate)
                expired = ExpireSeekIfTimedOutLocked(now);
            if (expired.Expired)
                _onSeekExpired?.Invoke(expired);
            return expired;
        }

        /// <summary>强制清理指定代次（或任意当前）在途 Seek，不受 4s 截止时间限制；存在合并目标时回传派发。</summary>
        internal SeekTimeoutExpiryResult ForceExpireSeek(long expectedGeneration = 0)
        {
            long now = _qpcTicksProvider();
            SeekTimeoutExpiryResult expired;
            lock (_gate)
            {
                if (_disposed || !_seekInFlight)
                    return default;
                if (expectedGeneration > 0 && _activeSeekGeneration != expectedGeneration)
                    return default;
                expired = ExpireActiveSeekLocked(now);
            }
            if (expired.Expired)
                _onSeekExpired?.Invoke(expired);
            return expired;
        }

        private SeekTimeoutExpiryResult ExpireSeekIfTimedOutLocked(long now)
        {
            if (_disposed || !_seekInFlight || now < _seekDeadlineQpcTicks)
                return default;

            return ExpireActiveSeekLocked(now);
        }

        private SeekTimeoutExpiryResult ExpireActiveSeekLocked(long now)
        {
            if (_pendingSeekTargetTicks is { } pending)
            {
                _pendingSeekTargetTicks = null;
                _supersededSeekCount++;
                _activeSeekGeneration = ++_seekGeneration;
                _activeSeekTargetTicks = pending;
                _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                return new SeekTimeoutExpiryResult(
                    Expired: true,
                    NotifyClockSeekCompleted: false,
                    ShouldResumePlay: false,
                    CoalescedTargetTicks: pending,
                    DispatchedGeneration: _activeSeekGeneration);
            }

            bool shouldResumePlay = _desiredPlaying && !_prewarmInternalPauseActive;
            _seekInFlight = false;
            _activeSeekGeneration = 0;
            _supersededSeekCount = 0;
            _deferredPlayPending = false;
            _activeSeekTargetTicks = null;
            _seekDeadlineQpcTicks = 0;
            return new SeekTimeoutExpiryResult(Expired: true, NotifyClockSeekCompleted: true, ShouldResumePlay: shouldResumePlay);
        }

        public int PlayRetryCount
        {
            get { lock (_gate) return _playRetryCount; }
        }

        public long? PendingSeekTargetTicks
        {
            get { lock (_gate) return _pendingSeekTargetTicks; }
        }

        public bool BeginInternalPause()
        {
            lock (_gate)
            {
                if (_disposed || _prewarmInternalPauseActive)
                    return false;
                _prewarmInternalPauseActive = true;
                return true;
            }
        }

        public void EndInternalPause()
        {
            lock (_gate) _prewarmInternalPauseActive = false;
        }

        public bool TryBeginSeekStallNudge(long expectedSeekGeneration)
        {
            lock (_gate)
            {
                if (_disposed || !_seekInFlight || !_desiredPlaying || _activeSeekGeneration != expectedSeekGeneration)
                    return false;
                _prewarmInternalPauseActive = true;
                return true;
            }
        }

        public bool EndSeekStallNudge(long expectedSeekGeneration, bool aborted)
        {
            lock (_gate)
            {
                _prewarmInternalPauseActive = false;
                if (aborted || _disposed || !_desiredPlaying)
                    return false;
                if (_seekInFlight)
                {
                    if (_activeSeekGeneration != expectedSeekGeneration)
                        _deferredPlayPending = true;
                    return true;
                }
                return _lastState != MediaPlaybackState.Playing;
            }
        }

        public bool RequestPlay(out bool isSeeking)
        {
            long now = _qpcTicksProvider();
            SeekTimeoutExpiryResult expired;
            bool accepted;
            lock (_gate)
            {
                if (_disposed)
                {
                    isSeeking = false;
                    return false;
                }
                expired = ExpireSeekIfTimedOutLocked(now);
                _desiredPlaying = true;
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
                isSeeking = _seekInFlight;
                _deferredPlayPending = _seekInFlight;
                accepted = true;
            }
            if (expired.Expired)
                _onSeekExpired?.Invoke(expired with { ShouldResumePlay = false });
            return accepted;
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
            => RequestSeek(targetTicks, out _);

        public SeekRequestAction RequestSeek(long targetTicks, out long seekGeneration)
        {
            long clamped = Math.Max(0, targetTicks);
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                if (_disposed)
                {
                    seekGeneration = 0;
                    return SeekRequestAction.Ignored;
                }

                if (!_seekInFlight)
                {
                    _seekInFlight = true;
                    _activeSeekGeneration = ++_seekGeneration;
                    _supersededSeekCount = 0;
                    _activeSeekTargetTicks = clamped;
                    _pendingSeekTargetTicks = null;
                    _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                    seekGeneration = _activeSeekGeneration;
                    return SeekRequestAction.Dispatch;
                }

                if (now >= _seekDeadlineQpcTicks)
                {
                    _supersededSeekCount++;
                    _activeSeekGeneration = ++_seekGeneration;
                    _activeSeekTargetTicks = clamped;
                    _pendingSeekTargetTicks = null;
                    _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                    seekGeneration = _activeSeekGeneration;
                    return SeekRequestAction.TimeoutDispatch;
                }

                _pendingSeekTargetTicks = clamped;
                seekGeneration = _activeSeekGeneration;
                return SeekRequestAction.Coalesce;
            }
        }

        public bool MarkSeekDispatchFailed(long? expectedGeneration = null)
        {
            lock (_gate)
            {
                if (expectedGeneration.HasValue && _activeSeekGeneration != expectedGeneration.Value)
                    return false;

                bool hadDeferredPlay = _deferredPlayPending;
                _seekInFlight = false;
                _activeSeekGeneration = 0;
                _supersededSeekCount = 0;
                _deferredPlayPending = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                return hadDeferredPlay;
            }
        }

        public SeekCompletedDecision OnSeekCompleted(
            MediaPlaybackState currentState,
            long? completedGeneration = null,
            long? actualPositionTicks = null)
        {
            long now = _qpcTicksProvider();
            lock (_gate)
            {
                if (_disposed)
                    return new SeekCompletedDecision(null, false, false, 0, false, false, IsStale: true);

                if (currentState == MediaPlaybackState.Playing)
                    _hasEnteredPlaying = true;

                if (!_seekInFlight)
                    return new SeekCompletedDecision(null, false, false, 0, false, false, IsStale: true);

                if (completedGeneration.HasValue && completedGeneration.Value != _activeSeekGeneration)
                    return new SeekCompletedDecision(null, false, false, 0, false, false, IsStale: true);

                if (!completedGeneration.HasValue && _supersededSeekCount > 0)
                {
                    if (actualPositionTicks.HasValue
                        && _activeSeekTargetTicks.HasValue
                        && Math.Abs(actualPositionTicks.Value - _activeSeekTargetTicks.Value) > SeekSupersededMatchToleranceTicks)
                    {
                        _supersededSeekCount--;
                        return new SeekCompletedDecision(null, false, false, 0, false, false, IsStale: true);
                    }
                    _supersededSeekCount = 0;
                }

                if (_pendingSeekTargetTicks is { } pending)
                {
                    _pendingSeekTargetTicks = null;
                    bool exceedsThreshold = !_activeSeekTargetTicks.HasValue
                        || Math.Abs(pending - _activeSeekTargetTicks.Value) > SeekCoalesceThresholdTicks;
                    if (exceedsThreshold)
                    {
                        _seekInFlight = true;
                        _activeSeekGeneration = ++_seekGeneration;
                        _supersededSeekCount = 0;
                        _activeSeekTargetTicks = pending;
                        _seekDeadlineQpcTicks = now + SeekInFlightTimeoutTicks;
                        return new SeekCompletedDecision(pending, false, false, 0, false, false, IsStale: false, DispatchedGeneration: _activeSeekGeneration);
                    }
                }

                bool deferredPlay = _deferredPlayPending;
                bool internalPauseActive = _prewarmInternalPauseActive;
                _deferredPlayPending = false;
                _seekInFlight = false;
                _activeSeekGeneration = 0;
                _supersededSeekCount = 0;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                _lastState = currentState;

                if (currentState == MediaPlaybackState.Playing)
                {
                    _hasEnteredPlaying = true;
                    TryResetRetryBudgetLocked(now);
                    return new SeekCompletedDecision(null, true, false, 0, false, false);
                }

                // 预热 Seek 卡滞刷新正持有内部暂停门控时，交由 EndSeekStallNudge 单次恢复，避免与 DispatchDeferredPlayAsync 竞态
                if (internalPauseActive)
                    return new SeekCompletedDecision(null, true, false, 0, false, false);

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
                    _hasEnteredPlaying = true;
                    TryResetRetryBudgetLocked(now);
                    return new StateRetryDecision(oldState, newState, false, 0, false);
                }

                if (_seekInFlight || _prewarmInternalPauseActive)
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
                    _hasEnteredPlaying = true;
                    TryResetRetryBudgetLocked(now);
                    return new StateRetryDecision(oldState, currentState, false, 0, false);
                }

                if (_seekInFlight || _prewarmInternalPauseActive)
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
                _seekGeneration++;
                _activeSeekGeneration = 0;
                _supersededSeekCount = 0;
                _prewarmInternalPauseActive = false;
                _activeSeekTargetTicks = null;
                _pendingSeekTargetTicks = null;
                _seekDeadlineQpcTicks = 0;
                _playRetryCount = 0;
                _retryExhaustedLogged = false;
                _hasPlayRetryQpc = false;
                _lastState = MediaPlaybackState.None;
                _hasEnteredPlaying = false;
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
                _seekGeneration++;
                _activeSeekGeneration = 0;
                _supersededSeekCount = 0;
                _prewarmInternalPauseActive = false;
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
    private readonly PlaybackStateMachine _state;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly object _sourceGate = new();
    private readonly object _diagGate = new();
    private readonly Dictionary<string, (string Signature, long TickMs)> _diagHistory = new(StringComparer.Ordinal);
    private MediaSource? _mediaSource;
    private HttpRangeRandomAccessStream? _rangeStream;
    private readonly ColdWakeSessionGate _coldWakeGate = new();
    private event Action<PlaybackStateMachine.SeekTimeoutExpiryResult>? _seekTimeoutExpired;
    private volatile bool _starting;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal CancellationToken DisposeTokenForTest => _disposeToken;

    private CancellationTokenSource? TryCreateLinkedDisposeCts(CancellationToken cancellationToken)
    {
        lock (_sourceGate)
        {
            if (IsDisposed) return null;
            try
            {
                return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    internal static bool ShouldSignalStartFault(bool disposed, bool cancellationRequested)
        => !disposed && !cancellationRequested;

    public AudioRouteKind Route => AudioRouteKind.WinRtDolbyAtmos;
    public IAudioClock Clock => _clock;
    public bool IsSeekInFlight => _state.SeekInFlight;
    public bool DesiredPlaying => _state.DesiredPlaying;
    public bool HasEnteredPlaying => _state.HasEnteredPlaying;
    public bool IsColdWakeInFlight => _coldWakeGate.IsActive;
    public bool IsBufferingState => !IsDisposed && ReadPlaybackStateSafe() is MediaPlaybackState.Buffering or MediaPlaybackState.Opening;
    public bool IsPlayingState => !IsDisposed && ReadPlaybackStateSafe() == MediaPlaybackState.Playing;
    public bool IsPausedOrStalled => !IsDisposed && (!_state.DesiredPlaying || ReadPlaybackStateSafe() == MediaPlaybackState.Paused);
    public event Action<string>? Faulted;

    private MediaPlaybackState ReadPlaybackStateSafe()
    {
        try
        {
            var state = _player.PlaybackSession.PlaybackState;
            _state.NoteObservedState(state);
            return state;
        }
        catch { return MediaPlaybackState.None; }
    }

    public long ReadCurrentPositionTicks()
    {
        if (IsDisposed) return -1;
        try { return _player.PlaybackSession.Position.Ticks; }
        catch { return -1; }
    }

    public WinRtDolbyAudioBackend(Action<string>? log = null)
    {
        _log = log;
        _disposeToken = _disposeCts.Token;
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AutoPlay = false,
            Volume = 1.0,
            IsMuted = false,
        };
        _clock = new WinRtAudioClock(new MediaPlaybackSessionProvider(_player.PlaybackSession));
        _state = new PlaybackStateMachine(onSeekExpired: HandleSeekTimeoutExpired);
        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.SeekCompleted += OnSeekCompleted;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _player.PlaybackSession.BufferingStarted += OnBufferingStarted;
        _player.PlaybackSession.BufferingEnded += OnBufferingEnded;
    }

    private void HandleSeekTimeoutExpired(PlaybackStateMachine.SeekTimeoutExpiryResult expiry)
    {
        if (expiry.CoalescedTargetTicks is { } nextTicks)
        {
            long nextMs = nextTicks / 10_000L;
            LogDiag(
                "seek-timeout-coalesced",
                $"{nextMs}:{expiry.DispatchedGeneration}",
                $"WinRT 在途 Seek 超时清理，立即派发最后合并目标(targetMs={nextMs}, gen={expiry.DispatchedGeneration})",
                minIntervalMs: 100);
            if (IsDisposed) return;
            _clock.NotifySeek(nextTicks);
            try
            {
                _player.PlaybackSession.Position = TimeSpan.FromTicks(nextTicks);
            }
            catch
            {
                bool hadDeferredPlay = _state.MarkSeekDispatchFailed(expiry.DispatchedGeneration);
                if (!_state.SeekInFlight)
                    _clock.NotifySeekTimedOut();
                _seekTimeoutExpired?.Invoke(expiry with { CoalescedTargetTicks = null, NotifyClockSeekCompleted = true, ShouldResumePlay = hadDeferredPlay });
                if (hadDeferredPlay && !IsDisposed)
                {
                    DispatchDeferredPlayAsync(
                        canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
                        playAction: () => _player.Play());
                }
            }
            return;
        }

        if (expiry.NotifyClockSeekCompleted)
            _clock.NotifySeekTimedOut();
        _seekTimeoutExpired?.Invoke(expiry);
        LogDiag(
            "seek-timeout-expired",
            $"{expiry.ShouldResumePlay}:{IsDisposed}",
            $"WinRT 在途 Seek 超过 {PlaybackStateMachine.SeekInFlightTimeoutTicks / 10_000}ms 自动过期清理(resumePlay={expiry.ShouldResumePlay})",
            minIntervalMs: 100);
        if (expiry.ShouldResumePlay && !IsDisposed)
        {
            DispatchDeferredPlayAsync(
                canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
                playAction: () => _player.Play());
        }
    }

    public async Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested) return false;

        try
        {
            var probe = await WinRtDolbyCapabilityDetector.ProbeAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDisposed) return false;
            if (!probe.Supported)
            {
                if (ShouldSignalStartFault(IsDisposed, cancellationToken.IsCancellationRequested))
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
                if (ShouldSignalStartFault(IsDisposed, cancellationToken.IsCancellationRequested))
                    Faulted?.Invoke("WinRT 杜比后端无可用音轨地址");
                return false;
            }

            var effRef = string.IsNullOrWhiteSpace(request.Referrer)
                ? FlyleafOptionsBuilder.DefaultReferrer
                : request.Referrer!.Trim();
            var effUa = string.IsNullOrWhiteSpace(request.UserAgent)
                ? FlyleafOptionsBuilder.DefaultUserAgent
                : request.UserAgent!.Trim();

            _starting = true;
            try
            {
                ReleaseSources();
                _state.ResetForStop();

                MediaPlaybackItem item;
                if (sourceMode == WinRtAudioSourceMode.LoopbackProxy)
                {
                    var uriText = !string.IsNullOrWhiteSpace(request.ProxyAudioUrl)
                        && Uri.TryCreate(request.ProxyAudioUrl, UriKind.Absolute, out var pUri)
                        && (pUri.IsFile || (!request.PlayCacheDisabled && pUri.IsLoopback))
                        ? request.ProxyAudioUrl!
                        : request.OriginalAudioUrl!;
                    var proxyUri = new Uri(uriText);
                    var createdSource = MediaSource.CreateFromUri(proxyUri);
                    if (!SwapMediaSource(createdSource))
                    {
                        ReleaseSources();
                        return false;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsDisposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    try
                    {
                        item = await OpenAndWaitAsync(createdSource, cancellationToken).ConfigureAwait(false);
                    }
                    catch (MediaOpenFailedException ex) when (
                        !IsDisposed
                        && !cancellationToken.IsCancellationRequested
                        && IsLoopbackHttpUri(proxyUri))
                    {
                        Log($"WinRT 回环代理直开失败，自动回退 HttpRangeRandomAccessStream(audio/mp4): {ex.Message}");
                        ReleaseSources();
                        var fallbackStream = await HttpRangeRandomAccessStream.OpenAsync(
                            proxyUri,
                            effRef,
                            effUa,
                            "audio/mp4",
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        if (!SwapRangeStream(fallbackStream))
                        {
                            ReleaseSources();
                            return false;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        if (IsDisposed)
                        {
                            ReleaseSources();
                            return false;
                        }

                        var fallbackSource = MediaSource.CreateFromStream(fallbackStream, fallbackStream.ContentType);
                        if (!SwapMediaSource(fallbackSource))
                        {
                            ReleaseSources();
                            return false;
                        }
                        item = await OpenAndWaitAsync(fallbackSource, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    var url = request.OriginalAudioUrl ?? request.ProxyAudioUrl!;
                    var stream = await HttpRangeRandomAccessStream.OpenAsync(
                        new Uri(url),
                        effRef,
                        effUa,
                        "audio/mp4",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!SwapRangeStream(stream))
                    {
                        ReleaseSources();
                        return false;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsDisposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    var source = MediaSource.CreateFromStream(stream, stream.ContentType);
                    if (!SwapMediaSource(source))
                    {
                        ReleaseSources();
                        return false;
                    }
                    item = await OpenAndWaitAsync(source, cancellationToken).ConfigureAwait(false);
                }

                if (IsDisposed)
                {
                    ReleaseSources();
                    return false;
                }

                var audioTracks = item.AudioTracks;
                if (audioTracks.Count == 0)
                {
                    if (ShouldSignalStartFault(IsDisposed, cancellationToken.IsCancellationRequested))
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
                    if (ShouldSignalStartFault(IsDisposed, cancellationToken.IsCancellationRequested))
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
            if (ShouldSignalStartFault(IsDisposed, cancellationToken.IsCancellationRequested))
                Faulted?.Invoke($"WinRT 杜比后端启动失败: {ex.Message}");
            ReleaseSources();
            return false;
        }
    }

    private bool SwapMediaSource(MediaSource next)
    {
        MediaSource? prev;
        lock (_sourceGate)
        {
            if (IsDisposed)
            {
                try { next.Dispose(); } catch { }
                return false;
            }
            prev = _mediaSource;
            _mediaSource = next;
        }
        if (prev != null && !ReferenceEquals(prev, next))
        {
            try { prev.Dispose(); } catch { }
        }
        return true;
    }

    private bool SwapRangeStream(HttpRangeRandomAccessStream next)
    {
        HttpRangeRandomAccessStream? prev;
        lock (_sourceGate)
        {
            if (IsDisposed)
            {
                try { next.Dispose(); } catch { }
                return false;
            }
            prev = _rangeStream;
            _rangeStream = next;
        }
        if (prev != null && !ReferenceEquals(prev, next))
        {
            try { prev.Dispose(); } catch { }
        }
        return true;
    }

    private static bool IsLoopbackHttpUri(Uri uri)
        => uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task<MediaPlaybackItem> OpenAndWaitAsync(MediaSource mediaSource, CancellationToken cancellationToken)
    {
        using var linkedCts = TryCreateLinkedDisposeCts(cancellationToken)
            ?? throw new OperationCanceledException(cancellationToken);
        var effectiveToken = linkedCts.Token;
        if (IsDisposed || effectiveToken.IsCancellationRequested)
            throw new OperationCanceledException(effectiveToken);

        var openedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleOpened(MediaPlayer s, object a) => openedTcs.TrySetResult(true);
        void HandleFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => openedTcs.TrySetException(new MediaOpenFailedException($"WinRT MediaPlayer 打开失败: {a.Error} ({a.ErrorMessage})"));

        try { _player.MediaOpened += HandleOpened; }
        catch when (IsDisposed) { throw new OperationCanceledException(effectiveToken); }
        try { _player.MediaFailed += HandleFailed; }
        catch when (IsDisposed)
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
        try
        {
            state = session.PlaybackState;
            _state.NoteObservedState(state);
        }
        catch { }
        try { posMs = session.Position.Ticks / 10_000L; } catch { }
        return (canSeek, state, posMs);
    }

    private void TryRetryPlay(string reason, int attempt, long posMs, MediaPlaybackState state)
    {
        if (IsDisposed) return;
        LogDiag(
            "retry-play",
            $"{reason}:{attempt}:{state}",
            $"WinRT 补发 Play(reason={reason}, attempt={attempt}/{PlaybackStateMachine.MaxPlayRetries}, posMs={posMs}, state={state})",
            minIntervalMs: 50);
        try { _player.Play(); } catch { }
    }

    public void Play()
    {
        if (IsDisposed) return;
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
        if (IsDisposed || !double.IsFinite(targetSeconds) || targetSeconds < 0) return false;
        if (!_coldWakeGate.TryEnter(out var wakeGen)) return false;
        try
        {
            return await WarmPlayAndWaitReadyCoreAsync(targetSeconds, rate, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _coldWakeGate.TryExit(wakeGen);
        }
    }

    private async Task<bool> WarmPlayAndWaitReadyCoreAsync(
        double targetSeconds,
        double rate,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action? onSeekDispatched = null)
    {
        if (IsDisposed || !double.IsFinite(targetSeconds) || targetSeconds < 0) return false;

        // 后台预热全程强制静音，绝不在切换提交前抢跑出声
        SetMute(true);
        SetVolume(0);
        SetPlaybackRate(double.IsFinite(rate) && rate > 0 ? rate : 1.0);

        using var linkedCts = TryCreateLinkedDisposeCts(cancellationToken);
        if (linkedCts == null) return false;
        var effectiveToken = linkedCts.Token;
        if (effectiveToken.IsCancellationRequested) return false;

        var session = _player.PlaybackSession;
        int failed = 0;
        void HandleMediaFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => Interlocked.Exchange(ref failed, 1);

        try { _player.MediaFailed += HandleMediaFailed; }
        catch { return false; }

        try
        {
            bool isColdStart = !_state.HasEnteredPlaying;
            return await ExecuteColdStartWarmPlayAsync(
                isColdStart,
                targetSeconds,
                canSeekProvider: () => ReadSessionSnapshot(session).CanSeek,
                readState: () => ReadSessionSnapshot(session).State,
                readPositionTicks: ReadCurrentPositionTicks,
                readSeekInFlight: () => _state.SeekInFlight,
                readDesiredPlaying: () => _state.DesiredPlaying,
                shouldContinue: () => !IsDisposed && Volatile.Read(ref failed) == 0,
                play: Play,
                rawPlay: () => { try { _player.Play(); } catch { } },
                rawPause: () => { try { _player.Pause(); } catch { } },
                seek: Seek,
                nowMsProvider: () => Environment.TickCount64,
                delayAsync: static (ms, ct) => Task.Delay(ms, ct),
                log: msg => LogDiag("prewarm-diag", msg, msg, minIntervalMs: 50),
                timeout,
                effectiveToken,
                onAbortPause: Pause,
                onSeekDispatched: onSeekDispatched,
                beginInternalPause: _state.BeginInternalPause,
                endInternalPause: _state.EndInternalPause,
                readSeekGeneration: () => _state.ActiveSeekGeneration,
                beginSeekStallNudge: _state.TryBeginSeekStallNudge,
                endSeekStallNudge: _state.EndSeekStallNudge).ConfigureAwait(false);
        }
        finally
        {
            try { _player.MediaFailed -= HandleMediaFailed; } catch { }
        }
    }

    /// <summary>
    /// 在全程静音态下通过先 Play 后 Seek 完成冷启动管线唤醒并定位到目标时间，完成后保持 Paused 等待后续放音。
    /// </summary>
    public async Task<bool> PrimeColdStartForTargetAsync(
        double targetSeconds,
        double rate,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed || !double.IsFinite(targetSeconds) || targetSeconds < 0) return false;
        if (!_coldWakeGate.TryEnter(out var wakeGen)) return false;
        try
        {
            bool ready = await WarmPlayAndWaitReadyCoreAsync(targetSeconds, rate, timeout, cancellationToken).ConfigureAwait(false);
            Pause();
            return ready;
        }
        finally
        {
            _coldWakeGate.TryExit(wakeGen);
        }
    }

    /// <summary>
    /// 起播对齐时的冷启动安全唤醒：先用目标位置遮罩时钟避免 ScreamerVASD 误判大偏差，
    /// 静音完成先 Play 后 Seek 唤醒后，按最新音量/静音状态与播放意图收尾。
    /// </summary>
    public async Task<bool> StartColdAtTargetAsync(
        double targetSeconds,
        double rate,
        Func<double> readVolume,
        Func<bool> readMute,
        Func<bool> shouldStillPlay,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed || !double.IsFinite(targetSeconds) || targetSeconds < 0) return false;
        if (!_coldWakeGate.TryEnter(out var wakeGen)) return false;

        long targetTicks = TimeSpan.FromSeconds(targetSeconds).Ticks;
        bool seekDispatched = false;
        _clock.NotifySeek(targetTicks);
        try
        {
            bool ready = await WarmPlayAndWaitReadyCoreAsync(
                targetSeconds,
                rate,
                timeout,
                cancellationToken,
                onSeekDispatched: () => seekDispatched = true).ConfigureAwait(false);
            if (!shouldStillPlay())
                Pause();
            return ready;
        }
        finally
        {
            if (!seekDispatched || cancellationToken.IsCancellationRequested || IsDisposed)
                _clock.NotifySeekCompleted();

            if (!IsDisposed && _coldWakeGate.IsOwner(wakeGen))
            {
                try { SetVolume(readVolume()); } catch { }
                try { SetMute(readMute()); } catch { }
            }

            _coldWakeGate.TryExit(wakeGen);
        }
    }

    /// <summary>
    /// 针对 DesiredPlaying=true 但无事件静默停滞在 Paused 的外部兜底唤醒（不改动 DesiredPlaying）。
    /// </summary>
    public bool RecoverStalledPlay(int attempt, double? fallbackTargetSeconds = null)
    {
        if (IsDisposed || !_state.DesiredPlaying || _state.SeekInFlight)
            return false;

        var session = _player.PlaybackSession;
        var (canSeek, state, posMs) = ReadSessionSnapshot(session);
        if (state != MediaPlaybackState.Paused)
            return false;

        double currentSec = posMs >= 0 ? posMs / 1000.0 : -1;
        double fallbackSec = fallbackTargetSeconds is { } fb && double.IsFinite(fb) && fb >= 0
            ? fb
            : (currentSec >= 0 ? currentSec : 0);

        bool recovered = ExecuteStalledPlayRecovery(
            attempt,
            canSeek,
            currentSec,
            fallbackSec,
            canContinue: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight && ReadPlaybackStateSafe() == MediaPlaybackState.Paused,
            rawPlay: () => { try { _player.Play(); } catch { } },
            rawPause: () => { try { _player.Pause(); } catch { } },
            seekAndPlay: sec => { Seek(sec); Play(); },
            sleep: Thread.Sleep,
            out var action);

        if (recovered)
        {
            LogDiag(
                "stalled-play-recover",
                $"{attempt}:{action}:{state}",
                $"WinRT 静默停滞兜底唤醒(attempt={attempt}, action={action}, hasEnteredPlaying={_state.HasEnteredPlaying}, posMs={posMs}, targetMs={(long)(fallbackSec * 1000.0)}, state={state})",
                minIntervalMs: 50);
        }
        return recovered;
    }

    internal static bool HasRemainingAlignBudget(long nowMs, long deadlineMs)
        => nowMs < deadlineMs;

    public async Task<bool> AlignToLivePositionAsync(
        Func<double> readLiveTargetSeconds,
        double toleranceSeconds,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed || readLiveTargetSeconds == null) return false;
        double tolerance = Math.Max(0.05, toleranceSeconds);
        var session = _player.PlaybackSession;
        var deadline = Environment.TickCount64 + Math.Max(150L, (long)timeout.TotalMilliseconds);
        var nudgeTracker = new PrewarmPausedNudgeTracker();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (IsDisposed || cancellationToken.IsCancellationRequested)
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

            if (!_state.HasEnteredPlaying && liveSec > 0.05)
            {
                long remainMs = Math.Max(200L, deadline - Environment.TickCount64);
                await WarmPlayAndWaitReadyAsync(liveSec, _clock.PlaybackRate, TimeSpan.FromMilliseconds(remainMs), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            long targetTicks = TimeSpan.FromSeconds(liveSec).Ticks;
            Seek(liveSec);
            Play();

            var tracker = new PrewarmProgressTracker();
            long passDeadline = Math.Min(deadline, Environment.TickCount64 + 1_200L);
            while (!IsDisposed && !cancellationToken.IsCancellationRequested)
            {
                var (canSeekNow, state, _) = ReadSessionSnapshot(session);
                long curTicks = ReadCurrentPositionTicks();
                bool seekInFlight = _state.SeekInFlight;
                if (tracker.Evaluate(seekInFlight, state, curTicks, targetTicks))
                    break;

                long nowMs = Environment.TickCount64;
                if (nudgeTracker.ShouldNudge(seekInFlight, _state.DesiredPlaying, state, nowMs, out var nudgeAttempt, out var nudgeAction))
                {
                    long curPosMs = curTicks >= 0 ? curTicks / 10_000L : -1;
                    double curSec = curTicks >= 0 ? curTicks / 10_000_000.0 : liveSec;
                    LogDiag(
                        "prewarm-nudge-play",
                        $"align:{nudgeAttempt}:{nudgeAction}:{state}",
                        $"WinRT 对齐停滞恢复(action={nudgeAction}, attempt={nudgeAttempt}/{PrewarmPausedNudgeTracker.MaxNudges}, hasEnteredPlaying={_state.HasEnteredPlaying}, posMs={curPosMs}, targetMs={targetTicks / 10_000L}, state={state})",
                        minIntervalMs: 50);
                    await ExecutePausedNudgeAsync(
                        nudgeAction,
                        canSeekNow,
                        curSec,
                        liveSec,
                        () => !IsDisposed && !cancellationToken.IsCancellationRequested && _state.DesiredPlaying && !_state.SeekInFlight,
                        () => { try { _player.Play(); } catch { } },
                        () => { try { _player.Pause(); } catch { } },
                        sec => { Seek(sec); Play(); },
                        static (ms, ct) => Task.Delay(ms, ct),
                        cancellationToken).ConfigureAwait(false);
                }

                if (nowMs >= passDeadline)
                    break;

                try { await Task.Delay(20, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
        }

        return !IsDisposed && !_state.SeekInFlight && IsPlayingState;
    }

    public async Task<bool> SeekAndWaitReadyAsync(double seconds, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (IsDisposed || !double.IsFinite(seconds) || seconds < 0) return false;
        if (seconds <= 0.05) return true;

        var session = _player.PlaybackSession;
        if (!_state.HasEnteredPlaying)
        {
            if (!_coldWakeGate.TryEnter(out var wakeGen)) return false;
            bool savedMute = false;
            double savedVol = 100;
            try { savedMute = _player.IsMuted; } catch { }
            try { savedVol = Math.Clamp(_player.Volume * 100.0, 0, 100); } catch { }
            try
            {
                bool ready = await WarmPlayAndWaitReadyCoreAsync(seconds, _clock.PlaybackRate, timeout, cancellationToken)
                    .ConfigureAwait(false);
                Pause();
                return ready;
            }
            finally
            {
                if (!IsDisposed && _coldWakeGate.IsOwner(wakeGen))
                {
                    SetVolume(savedVol);
                    SetMute(savedMute);
                }
                _coldWakeGate.TryExit(wakeGen);
            }
        }

        var (canSeek, _, _) = ReadSessionSnapshot(session);
        if (!canSeek)
        {
            Log($"WinRT 预缓冲 Seek 跳过: 当前会话不可 Seek (target={seconds:0.###}s)");
            return false;
        }

        using var linkedCts = TryCreateLinkedDisposeCts(cancellationToken);
        if (linkedCts == null) return false;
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
        void HandleSeekExpired(PlaybackStateMachine.SeekTimeoutExpiryResult expiry)
        {
            if (expiry.CoalescedTargetTicks == null)
                readyTcs.TrySetResult(false);
        }

        try { session.SeekCompleted += HandleSeekCompleted; }
        catch { return false; }
        try { _player.MediaFailed += HandleMediaFailed; }
        catch
        {
            try { session.SeekCompleted -= HandleSeekCompleted; } catch { }
            return false;
        }
        _seekTimeoutExpired += HandleSeekExpired;
        long seekGen = 0;
        try
        {
            seekGen = SeekCore(seconds);
            if (!_state.SeekInFlight)
                return readyTcs.Task.IsCompletedSuccessfully && readyTcs.Task.Result;

            return await readyTcs.Task.WaitAsync(timeout, effectiveToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _state.ForceExpireSeek(seekGen);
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
            _seekTimeoutExpired -= HandleSeekExpired;
            try { session.SeekCompleted -= HandleSeekCompleted; } catch { }
            try { _player.MediaFailed -= HandleMediaFailed; } catch { }
        }
    }

    public void Pause()
    {
        if (IsDisposed) return;
        if (!_state.RequestPause()) return;
        _clock.NotifyPauseResume();
        try { _player.Pause(); } catch { }
    }

    public void Seek(double seconds) => SeekCore(seconds);

    private long SeekCore(double seconds)
    {
        if (IsDisposed || !double.IsFinite(seconds) || seconds < 0) return 0;
        try
        {
            var target = TimeSpan.FromSeconds(seconds);
            long targetMs = target.Ticks / 10_000L;
            var session = _player.PlaybackSession;
            var (canSeek, state, _) = ReadSessionSnapshot(session);

            var action = _state.RequestSeek(target.Ticks, out var seekGen);
            if (action == SeekRequestAction.Ignored) return 0;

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
                    bool hadDeferredPlay = _state.MarkSeekDispatchFailed(seekGen);
                    if (!_state.SeekInFlight)
                        _clock.NotifySeekCompleted();
                    if (hadDeferredPlay)
                    {
                        DispatchDeferredPlayAsync(
                            canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
                            playAction: () => _player.Play());
                    }
                }
            }
            return seekGen;
        }
        catch
        {
            return 0;
        }
    }

    public void SetVolume(double volume)
    {
        if (IsDisposed) return;
        try { _player.Volume = Math.Clamp(volume / 100.0, 0.0, 1.0); } catch { }
    }

    public void SetMute(bool mute)
    {
        if (IsDisposed) return;
        try { _player.IsMuted = mute; } catch { }
    }

    public void SetPlaybackRate(double rate)
    {
        if (IsDisposed || !double.IsFinite(rate) || rate <= 0) return;
        try { _player.PlaybackSession.PlaybackRate = rate; } catch { }
    }

    public void Stop()
    {
        _state.ResetForStop();
        _clock.IsActive = false;
        if (IsDisposed) return;
        try { _player.Pause(); } catch { }
        try { _player.Source = null; } catch { }
        ReleaseSources();
    }

    private void OnSeekCompleted(MediaPlaybackSession sender, object args)
    {
        if (IsDisposed) return;
        var (_, state, actualMs) = ReadSessionSnapshot(sender);
        long? actualTicks = actualMs >= 0 ? actualMs * 10_000L : null;
        var decision = _state.OnSeekCompleted(state, actualPositionTicks: actualTicks);

        if (decision.IsStale)
        {
            LogDiag(
                "seek-completed-stale",
                $"{actualMs}:{state}",
                $"WinRT 忽略陈旧 SeekCompleted(actualMs={actualMs}, state={state}, seekInFlight={_state.SeekInFlight})",
                minIntervalMs: 100);
            return;
        }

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
                bool hadDeferredPlay = _state.MarkSeekDispatchFailed(decision.DispatchedGeneration);
                if (!_state.SeekInFlight)
                    _clock.NotifySeekCompleted();
                if (hadDeferredPlay)
                {
                    DispatchDeferredPlayAsync(
                        canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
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
                canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
                playAction: () => _player.Play());
        }
        else if (decision.ShouldRetryPlay)
        {
            LogDiag(
                "retry-play",
                $"SeekCompleted:{decision.RetryAttempt}:{state}",
                $"WinRT 补发 Play(reason=SeekCompleted, attempt={decision.RetryAttempt}/{PlaybackStateMachine.MaxPlayRetries}, posMs={actualMs}, state={state})",
                minIntervalMs: 50);
            DispatchDeferredPlayAsync(
                canResume: () => !IsDisposed && _state.DesiredPlaying && !_state.SeekInFlight,
                playAction: () => _player.Play());
        }
        else if (decision.LogRetryExhausted)
            Log($"WinRT 补发 Play 已达上限({PlaybackStateMachine.MaxPlayRetries}), reason=SeekCompleted, posMs={actualMs}, state={state}");
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        if (IsDisposed || _starting) return;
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
        if (IsDisposed || _starting) return;
        var (_, state, posMs) = ReadSessionSnapshot(sender);
        LogDiag(
            "buffering-started",
            $"{state}",
            $"WinRT BufferingStarted(posMs={posMs}, state={state}, desiredPlaying={_state.DesiredPlaying})",
            minIntervalMs: 500);
    }

    private void OnBufferingEnded(MediaPlaybackSession sender, object args)
    {
        if (IsDisposed || _starting) return;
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
        if (IsDisposed || _starting) return;
        Faulted?.Invoke($"WinRT MediaPlayer 播放失败: {args.Error} ({args.ErrorMessage})");
    }

    private void ReleaseSources(bool clearPlayerSource = true)
    {
        if (clearPlayerSource)
        {
            try { _player.Source = null; } catch { }
        }
        MediaSource? mediaSource;
        HttpRangeRandomAccessStream? rangeStream;
        lock (_sourceGate)
        {
            mediaSource = _mediaSource;
            _mediaSource = null;
            rangeStream = _rangeStream;
            _rangeStream = null;
        }
        try { mediaSource?.Dispose(); } catch { }
        try { rangeStream?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _state.MarkDisposed();
        lock (_sourceGate)
        {
            try { _disposeCts.Cancel(); } catch { }
            try { _disposeCts.Dispose(); } catch { }
        }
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
