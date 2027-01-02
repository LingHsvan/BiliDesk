using System;
using System.Collections.Concurrent;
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
            Action drainRetiredCts,
            Func<bool>? hasPendingExtra = null,
            Action? runPendingExtra = null)
        {
            bool ranDispose = false;
            try
            {
                ranDispose = RunPendingUnderGate(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts, runPendingExtra);
            }
            finally
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }

            // Dekker 配对兜底：若 Dispose/Stop 或延迟预热清理恰好在上方读取后、Release 前置位待处理标志，再非阻塞尝试一次锁内收尾
            bool needsRecheck = !ranDispose &&
                (Volatile.Read(ref _disposePending) != 0 ||
                 (!isDisposed() && Volatile.Read(ref _stopPendingVersion) == readCurrentLoadVersion()) ||
                 (!isDisposed() && (hasPendingExtra?.Invoke() ?? false)));
            if (needsRecheck && _gate.Wait(0))
            {
                try
                {
                    RunPendingUnderGate(isDisposed, readCurrentLoadVersion, stopCleanup, disposeCleanup, drainRetiredCts, runPendingExtra);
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
            Action drainRetiredCts,
            Action? runPendingExtra)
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

            if (!isDisposed())
                runPendingExtra?.Invoke();

            drainRetiredCts();
            return false;
        }
    }

    /// <summary>
    /// 登记等锁超时未能立即清理的 Route A 预热任务，确保在锁释放收尾或后续闸门内补做 DisableAudioForExternalClock。
    /// </summary>
    internal sealed class RouteAPrewarmCleanupTracker
    {
        private readonly object _gate = new();
        private bool _hasPending;
        private int _pendingLoadVersion = -1;
        private long _pendingSwitchVersion = -1;

        public bool HasPending
        {
            get { lock (_gate) return _hasPending; }
        }

        public void MarkPending(int loadVersion, long switchVersion)
        {
            lock (_gate)
            {
                if (_hasPending && loadVersion == _pendingLoadVersion && switchVersion < _pendingSwitchVersion)
                    return;
                _hasPending = true;
                _pendingLoadVersion = loadVersion;
                _pendingSwitchVersion = switchVersion;
            }
        }

        public bool TryTake(out int loadVersion, out long switchVersion)
        {
            lock (_gate)
            {
                if (!_hasPending)
                {
                    loadVersion = -1;
                    switchVersion = -1;
                    return false;
                }
                _hasPending = false;
                loadVersion = _pendingLoadVersion;
                switchVersion = _pendingSwitchVersion;
                _pendingLoadVersion = -1;
                _pendingSwitchVersion = -1;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _hasPending = false;
                _pendingLoadVersion = -1;
                _pendingSwitchVersion = -1;
            }
        }
    }

    internal static bool ShouldStopExternalBackendOnStopped(
        PlaybackEndReason reason,
        int snapshotLoadVersion,
        int currentLoadVersion,
        IAudioSinkBackend? snapshotBackend,
        IAudioSinkBackend? currentBackend,
        bool switchCommitInFlight,
        bool disposed)
        => !disposed
           && reason is PlaybackEndReason.Eof or PlaybackEndReason.Error
           && snapshotBackend != null
           && snapshotLoadVersion == currentLoadVersion
           && !switchCommitInFlight
           && ReferenceEquals(snapshotBackend, currentBackend);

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
    /// 管理动态热切音轨的版本号与取消令牌抢占，确保快速连续切轨时仅最后一次目标生效且不残留双音轨。
    /// </summary>
    internal sealed class AudioHotSwitchCoordinator
    {
        public readonly record struct SwitchTicket(long Version, CancellationToken Token, CancellationTokenSource OwnedCts);

        private readonly object _gate = new();
        private long _activeVersion;
        private CancellationTokenSource? _activeCts;

        public long ActiveVersion
        {
            get { lock (_gate) return _activeVersion; }
        }

        public SwitchTicket BeginSwitch(CancellationToken callerToken = default)
        {
            var next = callerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
                : new CancellationTokenSource();

            CancellationTokenSource? prev;
            long version;
            lock (_gate)
            {
                version = ++_activeVersion;
                prev = _activeCts;
                _activeCts = next;
            }

            SafeCancel(prev);
            return new SwitchTicket(version, next.Token, next);
        }

        public void CancelActive()
        {
            CancellationTokenSource? prev;
            lock (_gate)
            {
                _activeVersion++;
                prev = _activeCts;
                _activeCts = null;
            }

            SafeCancel(prev);
        }

        public bool IsCurrent(long version, CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return false;
            lock (_gate)
                return version == _activeVersion;
        }

        public void Complete(SwitchTicket ticket)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, ticket.OwnedCts))
                    _activeCts = null;
            }

            try { ticket.OwnedCts.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        private static void SafeCancel(CancellationTokenSource? cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal static bool CommitPrewarmedExternalBackend(
        Func<bool> isStillValid,
        Action stopOrDisableOldAudio,
        Action bindNewClockAndBackend,
        Action unmuteAndRestoreVolume,
        Action disposeNewBackend,
        Action? disposeOldBackend = null,
        bool stopOldBeforeBind = false)
    {
        if (!isStillValid())
        {
            disposeNewBackend();
            return false;
        }

        if (stopOldBeforeBind)
            stopOrDisableOldAudio();

        bindNewClockAndBackend();

        if (!stopOldBeforeBind)
            stopOrDisableOldAudio();

        disposeOldBackend?.Invoke();
        unmuteAndRestoreVolume();
        return true;
    }

    /// <summary>
    /// 协调外置音频后端在连续 Seek 与缓冲完成间的恢复时机，防止旧缓冲完成回调过早清除恢复标志，
    /// 并避免在 Flyleaf 已处于缓冲/合并队列中时误判最终 OnBufferingCompleted 为 stale 导致外置后端永久暂停。
    /// </summary>
    internal sealed class ExternalSeekBufferingCoordinator
    {
        private readonly object _gate = new();
        private long _seekSeq;
        private int? _pendingSeekMs;
        private bool _pendingSeekStarted = true;
        private bool _isBuffering;
        private bool _seekWhileBuffering;
        private bool _userPaused;
        private bool _resumeExternalOnBufferingComplete;

        public long SeekSeq { get { lock (_gate) return _seekSeq; } }
        public bool UserPaused { get { lock (_gate) return _userPaused; } }
        public bool HasPendingSeekStart { get { lock (_gate) return _pendingSeekMs.HasValue && !_pendingSeekStarted; } }
        public bool ResumeExternalPending { get { lock (_gate) return _resumeExternalOnBufferingComplete; } }
        public bool IsBuffering { get { lock (_gate) return _isBuffering; } }

        public void Reset()
        {
            lock (_gate)
            {
                _pendingSeekMs = null;
                _pendingSeekStarted = true;
                _isBuffering = false;
                _seekWhileBuffering = false;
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
                _seekWhileBuffering = false;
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
            int targetMs,
            bool isAlreadyBuffering = false)
        {
            lock (_gate)
            {
                _seekSeq++;
                bool bufferingNow = isAlreadyBuffering || _isBuffering;
                if (trackPendingSeek)
                {
                    _pendingSeekMs = targetMs;
                    _pendingSeekStarted = false;
                    _seekWhileBuffering = bufferingNow;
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
                {
                    _pendingSeekStarted = true;
                    _seekWhileBuffering = false;
                }
            }
        }

        public bool OnBufferingStarted(bool hasExternalBackend, bool isPlayerPlaying)
        {
            lock (_gate)
            {
                _isBuffering = true;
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
            bool isPlayerPlaying,
            bool hasQueuedSeeks = false,
            long videoPositionMs = -1)
        {
            lock (_gate)
            {
                if (!success)
                {
                    _isBuffering = false;
                    return (false, false);
                }

                if (_pendingSeekMs.HasValue && !_pendingSeekStarted)
                {
                    if (hasQueuedSeeks)
                        return (false, true);

                    bool matchedSeekWhileBuffering = _seekWhileBuffering;
                    bool matchedVideoPosition = videoPositionMs >= 0
                        && Math.Abs(videoPositionMs - _pendingSeekMs.Value) <= 3_000;
                    if (!matchedSeekWhileBuffering && !matchedVideoPosition)
                        return (false, true);
                }

                _pendingSeekMs = null;
                _pendingSeekStarted = true;
                _seekWhileBuffering = false;
                _isBuffering = false;
                if (_resumeExternalOnBufferingComplete && !_userPaused && isPlayerPlaying)
                {
                    _resumeExternalOnBufferingComplete = false;
                    return (true, false);
                }
                return (false, false);
            }
        }

        public bool TryClearStuckPendingSeek()
        {
            lock (_gate)
            {
                bool hadStuck = _isBuffering || _seekWhileBuffering || (_pendingSeekMs.HasValue && !_pendingSeekStarted) || _resumeExternalOnBufferingComplete;
                _pendingSeekMs = null;
                _pendingSeekStarted = true;
                _seekWhileBuffering = false;
                _isBuffering = false;
                _resumeExternalOnBufferingComplete = false;
                return hadStuck;
            }
        }
    }

    /// <summary>
    /// 记录直通探测 Phase A 为探测临时触发的内部暂停态（绑定 loadVersion），
    /// 防止连点抢占后新切换误读 Status.Paused 为用户暂停而永久停播。
    /// </summary>
    internal sealed class SwitchProbePauseTracker
    {
        private readonly object _gate = new();
        private bool _active;
        private int _loadVersion = -1;

        public bool IsActiveFor(int loadVersion)
        {
            lock (_gate)
                return _active && _loadVersion == loadVersion;
        }

        public void MarkPausedForProbe(int loadVersion)
        {
            lock (_gate)
            {
                _active = true;
                _loadVersion = loadVersion;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _active = false;
                _loadVersion = -1;
            }
        }

        public bool ResolveEffectiveWasPlaying(int loadVersion, Status playerStatus, bool userPaused)
        {
            if (playerStatus == Status.Playing)
                return true;
            return !userPaused && IsActiveFor(loadVersion);
        }

        public bool TryConsumeForResume(int loadVersion, bool userPaused, Status playerStatus)
        {
            lock (_gate)
            {
                if (!_active || _loadVersion != loadVersion)
                    return false;
                _active = false;
                _loadVersion = -1;
                return !userPaused && playerStatus == Status.Paused;
            }
        }
    }

    internal static bool TryExecuteWithNonBlockingRouteLocks(
        Func<bool> isDisposedOrBusy,
        SemaphoreSlim nativeAudioPrepGate,
        RouteGateLifecycle routeLifecycle,
        int timeoutMs,
        Action releaseRouteGate,
        Func<bool> body)
    {
        if (isDisposedOrBusy())
            return false;

        int waitMs = Math.Clamp(timeoutMs, 0, 30);
        if (!nativeAudioPrepGate.Wait(waitMs))
            return false;

        bool routeEntered = false;
        try
        {
            if (isDisposedOrBusy())
                return false;
            if (!routeLifecycle.WaitForGate(waitMs))
                return false;
            routeEntered = true;
            if (isDisposedOrBusy())
                return false;
            return body();
        }
        finally
        {
            if (routeEntered)
                releaseRouteGate();
            nativeAudioPrepGate.Release();
        }
    }

    internal static void StopOrDisableOldAudioForWinRtCommit(
        AudioRouteKind prevRoute,
        Action clearRawPacketTap,
        Action detachAndStopOldBackend,
        Action disableNativeAudio)
    {
        if (prevRoute == AudioRouteKind.NativeXAudio2)
        {
            disableNativeAudio();
            return;
        }

        clearRawPacketTap();
        detachAndStopOldBackend();
        if (prevRoute == AudioRouteKind.WasapiExclusivePassthrough)
            disableNativeAudio();
    }

    internal static bool ExecuteRouteCToRouteASwitch(
        Func<bool> isStillValid,
        Action<CancellationToken> prewarm,
        CancellationToken ct,
        Func<bool> acquireLocksAndCommit)
    {
        if (!isStillValid())
            return false;

        try
        {
            prewarm(ct);
        }
        catch
        {
            // 锁外 HTTP 预热仅用于缩短切换空窗：失败或超时不阻断仍然有效的切换
        }

        if (!isStillValid())
            return false;

        return acquireLocksAndCommit();
    }

    internal static bool CommitRouteCToRouteASwitch(
        Func<bool> isStillValid,
        Action teardownPassthroughBeforeOpen,
        Func<bool> openRouteA,
        Action onOpenSuccess,
        Action onOpenFailed)
    {
        if (!isStillValid())
            return false;

        teardownPassthroughBeforeOpen();
        if (openRouteA())
        {
            onOpenSuccess();
            return true;
        }

        onOpenFailed();
        return false;
    }

    internal enum ExternalPausedRecoveryAction
    {
        None,
        RecoverStuckBuffering,
        AlignAndPlay,
        RecoverStalledPlay,
    }

    internal readonly record struct ExternalPausedRecoveryDecision(
        ExternalPausedRecoveryAction Action,
        int Attempt,
        bool LogExhausted);

    /// <summary>
    /// 跟踪外置 WinRT 后端在主播放器 Playing 态下异常停滞在 Paused 的恢复节奏：
    /// buffering 卡死（350ms）、desiredPlaying=false（500ms 冷却）、以及 desiredPlaying=true 但静默卡死（600ms 阈值、800ms 冷却、最多 3 次兜底唤醒）。
    /// </summary>
    internal sealed class ExternalPausedRecoveryTracker
    {
        public const long StuckBufferingThresholdMs = 350;
        public const long StalledDesiredPlayingThresholdMs = 600;
        public const long RecoverCooldownMs = 500;
        public const long StalledPlayRecoverCooldownMs = 800;
        public const int MaxStalledPlayRecoveries = 3;
        public const long StablePlayingResetMs = 1_000;

        private readonly object _gate = new();
        private bool _trackingStuckBuffering;
        private long _stuckBufferingSinceMs;
        private bool _trackingStalled;
        private long _stalledSinceMs;
        private bool _trackingPlaying;
        private long _playingSinceMs;
        private bool _hasRecoverAttempt;
        private long _lastRecoverAttemptMs;
        private bool _hasStalledRecoverAttempt;
        private long _lastStalledRecoverAttemptMs;
        private int _stalledPlayRecoveries;
        private bool _exhaustedLogged;

        public int StalledPlayRecoveries
        {
            get { lock (_gate) return _stalledPlayRecoveries; }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _trackingStuckBuffering = false;
                _stuckBufferingSinceMs = 0;
                _trackingStalled = false;
                _stalledSinceMs = 0;
                _trackingPlaying = false;
                _playingSinceMs = 0;
                _hasRecoverAttempt = false;
                _lastRecoverAttemptMs = 0;
                _hasStalledRecoverAttempt = false;
                _lastStalledRecoverAttemptMs = 0;
                _stalledPlayRecoveries = 0;
                _exhaustedLogged = false;
            }
        }

        public ExternalPausedRecoveryDecision Evaluate(
            long nowMs,
            bool eligible,
            bool isSeekInFlight,
            bool isPausedOrStalled,
            bool isPlayingState,
            bool bufferingFlag,
            bool desiredPlaying)
        {
            lock (_gate)
            {
                if (!eligible || isSeekInFlight)
                {
                    _trackingStuckBuffering = false;
                    _trackingStalled = false;
                    _trackingPlaying = false;
                    return default;
                }

                if (!isPausedOrStalled)
                {
                    _trackingStuckBuffering = false;
                    _trackingStalled = false;
                    if (isPlayingState)
                    {
                        if (!_trackingPlaying)
                        {
                            _trackingPlaying = true;
                            _playingSinceMs = nowMs;
                        }
                        else if (nowMs - _playingSinceMs >= StablePlayingResetMs)
                        {
                            _stalledPlayRecoveries = 0;
                            _exhaustedLogged = false;
                            _hasStalledRecoverAttempt = false;
                        }
                    }
                    else
                    {
                        _trackingPlaying = false;
                    }
                    return default;
                }

                _trackingPlaying = false;

                if (bufferingFlag)
                {
                    _trackingStalled = false;
                    if (!_trackingStuckBuffering)
                    {
                        _trackingStuckBuffering = true;
                        _stuckBufferingSinceMs = nowMs;
                        return default;
                    }
                    if (nowMs - _stuckBufferingSinceMs < StuckBufferingThresholdMs)
                        return default;
                    if (_hasRecoverAttempt && nowMs - _lastRecoverAttemptMs < RecoverCooldownMs)
                        return default;

                    _hasRecoverAttempt = true;
                    _lastRecoverAttemptMs = nowMs;
                    _trackingStuckBuffering = false;
                    return new ExternalPausedRecoveryDecision(ExternalPausedRecoveryAction.RecoverStuckBuffering, 0, false);
                }

                _trackingStuckBuffering = false;

                if (!desiredPlaying)
                {
                    _trackingStalled = false;
                    if (_hasRecoverAttempt && nowMs - _lastRecoverAttemptMs < RecoverCooldownMs)
                        return default;

                    _hasRecoverAttempt = true;
                    _lastRecoverAttemptMs = nowMs;
                    return new ExternalPausedRecoveryDecision(ExternalPausedRecoveryAction.AlignAndPlay, 0, false);
                }

                if (!_trackingStalled)
                {
                    _trackingStalled = true;
                    _stalledSinceMs = nowMs;
                    return default;
                }
                if (nowMs - _stalledSinceMs < StalledDesiredPlayingThresholdMs)
                    return default;

                if (_stalledPlayRecoveries >= MaxStalledPlayRecoveries)
                {
                    if (_exhaustedLogged)
                        return new ExternalPausedRecoveryDecision(ExternalPausedRecoveryAction.None, _stalledPlayRecoveries, false);
                    _exhaustedLogged = true;
                    return new ExternalPausedRecoveryDecision(ExternalPausedRecoveryAction.None, _stalledPlayRecoveries, true);
                }

                if (_hasStalledRecoverAttempt && nowMs - _lastStalledRecoverAttemptMs < StalledPlayRecoverCooldownMs)
                    return default;

                _hasStalledRecoverAttempt = true;
                _lastStalledRecoverAttemptMs = nowMs;
                _stalledPlayRecoveries++;
                return new ExternalPausedRecoveryDecision(ExternalPausedRecoveryAction.RecoverStalledPlay, _stalledPlayRecoveries, false);
            }
        }
    }

    internal enum RouteAPrewarmWaitAction
    {
        ContinueWait,
        Ready,
        KickDemuxerAndDecoder,
        ResyncAudioAndStart,
        StopWaiting,
    }

    internal static RouteAPrewarmWaitAction EvaluateRouteAPrewarmWaitStep(
        bool framesEmpty,
        bool isDeviceReady,
        bool playerPlaying,
        bool wasPlaying,
        bool audioDemuxerRunning,
        bool audioDecoderRunning,
        bool demuxerOrDecoderEnded,
        int kickCount,
        bool resyncTried,
        long elapsedSinceLastKickMs,
        bool audioInitFailed = false)
    {
        if (!framesEmpty && isDeviceReady)
            return RouteAPrewarmWaitAction.Ready;

        if (!framesEmpty && !isDeviceReady && audioInitFailed)
            return RouteAPrewarmWaitAction.StopWaiting;

        if ((playerPlaying || wasPlaying)
            && (!audioDemuxerRunning || !audioDecoderRunning)
            && kickCount < 3
            && elapsedSinceLastKickMs >= 250)
        {
            if (demuxerOrDecoderEnded || (kickCount >= 1 && !resyncTried))
                return RouteAPrewarmWaitAction.ResyncAudioAndStart;
            return RouteAPrewarmWaitAction.KickDemuxerAndDecoder;
        }

        if (!audioDecoderRunning && !playerPlaying && !wasPlaying)
            return RouteAPrewarmWaitAction.StopWaiting;

        return RouteAPrewarmWaitAction.ContinueWait;
    }

    internal static bool ShouldRecoverNativeAudioAfterCommit(
        bool isDeviceReady,
        bool framesEmpty,
        Status playerStatus,
        bool userPaused)
        => playerStatus == Status.Playing && !userPaused && (!isDeviceReady || framesEmpty);

    private readonly ExternalPausedRecoveryTracker _externalPausedRecoveryTracker = new();
    private readonly System.Threading.Timer _externalStallWatchdogTimer;
    private readonly ConcurrentQueue<Action> _externalControlQueue = new();
    private int _externalControlDrainActive;
    private long _externalControlGen;
    private readonly object _gate = new();
    private readonly List<string> _optionFailures = new();
    private readonly Config _config;
    private readonly Player _player;
    private readonly AudioSinkRouter _audioRouter;
    private readonly RouteGateLifecycle _routeLifecycle = new();
    private readonly RouteAPrewarmCleanupTracker _routeAPrewarmCleanup = new();
    private readonly ExternalSeekBufferingCoordinator _seekCoordinator = new();
    /// <summary>
    /// 管理动态热切视频清晰度的版本号与取消令牌抢占，确保快速连点切换时仅最后一次目标生效。
    /// </summary>
    internal sealed class VideoHotSwitchCoordinator
    {
        public readonly record struct SwitchTicket(long Version, CancellationToken Token, CancellationTokenSource OwnedCts);

        private readonly object _gate = new();
        private long _activeVersion;
        private CancellationTokenSource? _activeCts;

        public long ActiveVersion
        {
            get { lock (_gate) return _activeVersion; }
        }

        public SwitchTicket BeginSwitch(CancellationToken callerToken = default)
        {
            var next = callerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
                : new CancellationTokenSource();

            CancellationTokenSource? prev;
            long version;
            lock (_gate)
            {
                version = ++_activeVersion;
                prev = _activeCts;
                _activeCts = next;
            }

            SafeCancel(prev);
            return new SwitchTicket(version, next.Token, next);
        }

        public void CancelActive()
        {
            CancellationTokenSource? prev;
            lock (_gate)
            {
                _activeVersion++;
                prev = _activeCts;
                _activeCts = null;
            }

            SafeCancel(prev);
        }

        public bool IsCurrent(long version, CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return false;
            lock (_gate)
                return version == _activeVersion;
        }

        public void Complete(SwitchTicket ticket)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, ticket.OwnedCts))
                    _activeCts = null;
            }

            try { ticket.OwnedCts.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        private static void SafeCancel(CancellationTokenSource? cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private readonly AudioHotSwitchCoordinator _hotSwitchCoordinator = new();
    private readonly VideoHotSwitchCoordinator _videoHotSwitchCoordinator = new();
    private readonly SwitchProbePauseTracker _probePauseTracker = new();
    private readonly SemaphoreSlim _nativeAudioPrepGate = new(1, 1);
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
    private int _externalResumeRecoverInFlight;
    private int _audioSwitchCommitInFlight;
    private long _nativeAudioOwnerSwitchVersion;
    private int _rtxVsrRequestSeq;
    private int _activeMediaLoadVersion;
    private Status _lastPlayerStatus = Status.Stopped;
    private bool _pendingPlaybackRestart;
    private int _videoSeekInFlight;
    private int _awaitingFirstVideoFrame;
    private bool _externalAudioTrackDisabled;
    private double _desiredSpeed = 1.0;
    private CancellationTokenSource? _loadCts;
    private static readonly int[] ExternalAudioTrackIds = [0];

    internal static string FormatDiagnosticError(Exception ex)
    {
        if (ex == null) return "Unknown exception";
        var head = $"{ex.GetType().Name}: {ex.Message}";
        var stack = ex.StackTrace;
        if (string.IsNullOrWhiteSpace(stack))
            return head;

        string? firstAt = null;
        string? preferredFrame = null;
        foreach (var raw in stack.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            firstAt ??= line;
            if (!line.StartsWith("at System.", StringComparison.Ordinal)
                && !line.StartsWith("at Microsoft.", StringComparison.Ordinal)
                && !line.StartsWith("在 System.", StringComparison.Ordinal)
                && !line.StartsWith("在 Microsoft.", StringComparison.Ordinal))
            {
                preferredFrame = line;
                break;
            }
        }
        var frame = preferredFrame ?? firstAt;
        return string.IsNullOrWhiteSpace(frame) ? head : $"{head} [{frame}]";
    }

    internal static int[] ResolveEffectiveNativeTrackIds(
        int[] cachedTrackIds,
        bool externalActive,
        bool audioOpenedRealtime,
        int streamIndexRealtime)
    {
        if (externalActive || cachedTrackIds.Length > 0 || !audioOpenedRealtime || streamIndexRealtime < 0)
            return cachedTrackIds;
        return [streamIndexRealtime];
    }

    internal static bool ExecuteRouteAToRouteASwitch(
        Func<bool> isStillValid,
        Action<CancellationToken> prewarm,
        CancellationToken ct,
        Func<bool> acquireLocksAndCommit)
    {
        if (!isStillValid())
            return false;

        try
        {
            prewarm(ct);
        }
        catch
        {
            // 预热仅用于缩短切轨空窗：失败或内部超时不阻断仍然有效的切换；
            // 若是外部取消或被更新请求抢占，下方 isStillValid() 会拦住并不中断旧音轨。
        }

        if (!isStillValid())
            return false;

        return acquireLocksAndCommit();
    }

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

    internal static bool CanHotSwitchVideoStream(
        bool disposed,
        bool fileLoaded,
        PlaybackMediaSource? currentSource,
        Status playerStatus,
        bool hasVideoOpened,
        string? newVideoUrl)
    {
        if (disposed || !fileLoaded || currentSource == null)
            return false;
        if (currentSource.IsLive || currentSource.Kind != PlaybackMediaKind.VodDash || !currentSource.HasSeparateAudio)
            return false;
        if (!hasVideoOpened)
            return false;
        if (playerStatus is not (Status.Playing or Status.Paused))
            return false;
        if (string.IsNullOrWhiteSpace(newVideoUrl))
            return false;
        return true;
    }

    internal static PlaybackMediaSource WithSwitchedVideo(
        PlaybackMediaSource current,
        string videoUrl,
        string? originalVideoUrl)
    {
        if (current is null) throw new ArgumentNullException(nameof(current));
        return PlaybackMediaSource.VodDash(
            videoUrl,
            current.AudioUrl,
            string.IsNullOrWhiteSpace(originalVideoUrl) ? videoUrl : originalVideoUrl,
            current.OriginalAudioUrl,
            current.AudioTrackId,
            current.AudioCodecs,
            current.AudioSampleRate);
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
        get
        {
            lock (_gate) return BuildSnapshotLocked();
        }
    }

    private void EnqueueExternalControl(Action action)
    {
        if (_disposed) return;
        _externalControlQueue.Enqueue(action);
        if (Interlocked.CompareExchange(ref _externalControlDrainActive, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((FlyleafPlayerEngine)state!).DrainExternalControlQueue(), this, preferLocal: false);
    }

    private void DrainExternalControlQueue()
    {
        while (true)
        {
            try
            {
                while (_externalControlQueue.TryDequeue(out var action))
                {
                    if (_disposed)
                    {
                        while (_externalControlQueue.TryDequeue(out _)) { }
                        return;
                    }
                    try { action(); }
                    catch (Exception ex) { SafeLog("[audio-route] 异步外置控制命令异常: " + ex.Message); }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _externalControlDrainActive, 0);
            }

            if (_disposed || _externalControlQueue.IsEmpty || Interlocked.CompareExchange(ref _externalControlDrainActive, 1, 0) != 0)
                return;
        }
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
        Func<CancellationToken, bool>? backpressureWait = null,
        Action? onEndOfStream = null)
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
        if (_rawPacketEndOfStreamHandler != null)
        {
            _player.AudioDecoder.RawPacketEndOfStream -= _rawPacketEndOfStreamHandler;
            _rawPacketEndOfStreamHandler = null;
        }
        if (onEndOfStream != null)
        {
            _rawPacketEndOfStreamHandler = onEndOfStream;
            _player.AudioDecoder.RawPacketEndOfStream += onEndOfStream;
        }
    }
    private Action? _rawPacketFlushedHandler;
    private Action? _rawPacketEndOfStreamHandler;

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
        _externalStallWatchdogTimer = new System.Threading.Timer(
            static state => ((FlyleafPlayerEngine)state!).MaybeRecoverPausedExternalBackend(),
            this,
            Timeout.Infinite,
            Timeout.Infinite);

        HookPlayerEvents();
    }

    private void UpdateExternalStallWatchdog()
    {
        if (_disposed)
        {
            try { _externalStallWatchdogTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            return;
        }
        bool shouldRun = Volatile.Read(ref _externalBackend) is WinRtDolbyAudioBackend
                         && _player.Status == Status.Playing;
        try
        {
            if (shouldRun)
                _externalStallWatchdogTimer.Change(250, 250);
            else
                _externalStallWatchdogTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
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
        _hotSwitchCoordinator.CancelActive();
        _videoHotSwitchCoordinator.CancelActive();
        _probePauseTracker.Clear();
        _externalPausedRecoveryTracker.Reset();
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
        try { if (!_player.IsDisposed) _player.CancelCurrentOperation(); } catch { }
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
        _externalPausedRecoveryTracker.Reset();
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
        UpdateExternalStallWatchdog();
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
            SetRawAudioPacketTap(
                wasapi.OnRawAudioPacket,
                wasapi.OnRawAudioFlushed,
                wasapi.WaitForQueueCapacity,
                () => wasapi.FlushEndOfStream());
        _player.ExternalClockResyncHandler = routeKind == AudioRouteKind.WinRtDolbyAtmos
            ? HandleExternalClockResyncRequest
            : null;
        _externalPausedRecoveryTracker.Reset();
        _player.ExternalAudioClock = new ExternalAudioClockAdapter(backend.Clock);
        UpdateExternalStallWatchdog();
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

        // 抢占在途热切换，并严格按 _nativeAudioPrepGate -> _routeLifecycle 锁序串行化，避免与后台预热并发操作 _player
        _hotSwitchCoordinator.CancelActive();
        _videoHotSwitchCoordinator.CancelActive();
        bool prepEntered = false;
        bool entered = false;
        double appliedRate = ReadDesiredSpeed(targetRate);
        try
        {
            while (!prepEntered)
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                    return;
                prepEntered = _nativeAudioPrepGate.Wait(50);
            }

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

            AudioRouteKind prevRoute;
            lock (_gate) prevRoute = _activeRouteKind;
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

                    bool needsColdPrime = !source.IsLive && curSeconds > 0;
                    bool primed = true;
                    if (ok && needsColdPrime)
                    {
                        winrt.Pause();
                        winrt.SetPlaybackRate(effRate);
                        primed = winrt.PrimeColdStartForTargetAsync(curSeconds, effRate, TimeSpan.FromMilliseconds(1500), activeLoadCt).GetAwaiter().GetResult();
                        if (!primed)
                            SafeLog($"[audio-route] 路由 C→B 倍速降级 WinRT 预热失败或超时(target={curSeconds:0.###}s)，回退至路由 A");
                    }

                    if (ShouldCommitRouteBHotDowngrade(ok, needsColdPrime, primed) && TryCommitExternalBackend(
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
                        double commitVolB;
                        bool commitMuteB;
                        lock (_gate)
                        {
                            commitVolB = _volume;
                            commitMuteB = _mute;
                        }
                        winrt.Pause();
                        winrt.SetPlaybackRate(committedRate);
                        winrt.SetVolume(commitVolB);
                        winrt.SetMute(commitMuteB);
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
            lock (_gate) _activeRouteKind = AudioRouteKind.NativeXAudio2;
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
            double commitVolA;
            bool commitMuteA;
            lock (_gate)
            {
                commitVolA = _volume;
                commitMuteA = _mute;
            }
            _player.Speed = effRate;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolA), 0, 100);
            _player.Audio.Mute = commitMuteA;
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
            if (prepEntered)
                _nativeAudioPrepGate.Release();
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
        bool prepEntered = false;
        bool entered = false;
        try
        {
            // 统一锁序 _nativeAudioPrepGate -> _routeLifecycle，等待旧后台 Route A 预热安全退出后再打开新媒体
            while (!prepEntered)
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                    return;
                prepEntered = _nativeAudioPrepGate.Wait(50);
            }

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
                    var err = openArgs.Error ?? "打开媒体源失败";
                    SafeLog($"[flyleaf] 主媒体打开失败(探测路径): kind={source.Kind} route={_activeRouteKind} hasSepAudio={source.HasSeparateAudio} err={err}");
                    FailLoad(err);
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
                        _player.DisableAudioForExternalClock();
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
                    var err = openArgs.Error ?? "打开媒体源失败";
                    SafeLog($"[flyleaf] 主媒体打开失败: kind={source.Kind} route={_activeRouteKind} hasSepAudio={source.HasSeparateAudio} err={err}");
                    FailLoad(err);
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
                Interlocked.Exchange(ref _videoSeekInFlight, 0);
                Interlocked.Exchange(ref _awaitingFirstVideoFrame, canStart && activatedBackend != null ? 1 : 0);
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
                // 起播阶段先保持外部音频暂停；路由 B 精确起播在静音态先 Play 后 Seek 完成冷启动唤醒，避免 Seek-before-Play 停滞
                double effRate = _player.Speed > 0 ? _player.Speed : 1.0;
                activatedBackend.Pause();
                activatedBackend.SetPlaybackRate(effRate);
                if (startMs > 0 && ShouldPreSeekExternalBackend(_activeRouteKind, options.StartSeekExact, source.IsLive))
                {
                    if (activatedBackend is WinRtDolbyAudioBackend winrtStart)
                        winrtStart.PrimeColdStartForTargetAsync(options.StartSeconds, effRate, TimeSpan.FromMilliseconds(2500), ct).GetAwaiter().GetResult();
                    else
                        activatedBackend.Seek(options.StartSeconds);
                }
                activatedBackend.SetVolume(commitVolume);
                activatedBackend.SetMute(commitMute);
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
            var detail = FormatDiagnosticError(ex);
            SafeLog("[flyleaf] OpenCore 异常明细: " + detail);
            FailLoad(detail);
        }
        finally
        {
            if (entered)
                ReleaseRouteGate();
            if (prepEntered)
                _nativeAudioPrepGate.Release();
        }
    }

    private bool DrainNativeAudioPrepGate(TimeSpan timeout, string callerName)
    {
        if (_nativeAudioPrepGate.Wait(timeout))
        {
            _nativeAudioPrepGate.Release();
            return true;
        }
        SafeLog($"[audio-route] {callerName} 等待 _nativeAudioPrepGate 排空超时({(int)timeout.TotalMilliseconds}ms)，继续安全停播/销毁流程");
        return false;
    }

    private void ReleaseRouteGate()
        => _routeLifecycle.ReleaseGateAndFinalize(
            () => _disposed,
            () => Volatile.Read(ref _loadVersion),
            PerformStopUnderGate,
            PerformDisposeUnderGate,
            DrainRetiredLoadCts,
            () => _routeAPrewarmCleanup.HasPending,
            DrainPendingRouteAPrewarmCleanupUnderGate);

    private void PerformStopUnderGate()
    {
        _routeAPrewarmCleanup.Clear();
        _probePauseTracker.Clear();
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
        Interlocked.Exchange(ref _videoSeekInFlight, 0);
        Interlocked.Exchange(ref _awaitingFirstVideoFrame, 0);
        EmitSnapshot();
    }

    private void PerformDisposeUnderGate()
    {
        try { _externalStallWatchdogTimer.Dispose(); } catch { }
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
        Interlocked.Exchange(ref _videoSeekInFlight, 0);
        Interlocked.Exchange(ref _awaitingFirstVideoFrame, 0);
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
            _probePauseTracker.Clear();
            if (paused)
            {
                _seekCoordinator.OnUserPaused();
                var ext = Volatile.Read(ref _externalBackend);
                if (ext != null)
                {
                    EnqueueExternalControl(() =>
                    {
                        if (!_disposed && ReferenceEquals(Volatile.Read(ref _externalBackend), ext))
                            ext.Pause();
                    });
                }
                _player.Pause();
            }
            else
            {
                var ext = Volatile.Read(ref _externalBackend);
                bool buffering;
                lock (_gate) buffering = _buffering;
                bool resumeExtNow = _seekCoordinator.OnUserResumed(_player.Status == Status.Playing, buffering);
                if (ext != null && resumeExtNow)
                {
                    EnqueueExternalControl(() =>
                    {
                        if (!_disposed && ReferenceEquals(Volatile.Read(ref _externalBackend), ext) && !_seekCoordinator.UserPaused)
                            AlignExternalAudioAndPlay(ext);
                    });
                }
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
            bool alreadyBuffering;
            lock (_gate) alreadyBuffering = _buffering;
            alreadyBuffering |= _player.IsBuffering;
            var (_, pauseExternal) = _seekCoordinator.OnSeekRequested(
                hasExternalBackend: ext != null,
                isPlayerPlaying: status == Status.Playing,
                trackPendingSeek: true,
                targetMs: ms,
                isAlreadyBuffering: alreadyBuffering);
            if (ext != null && pauseExternal)
            {
                bool preSeek;
                lock (_gate)
                {
                    preSeek = ShouldPreSeekExternalBackend(_activeRouteKind, exact, _player.IsLive);
                    Interlocked.Increment(ref _externalControlGen);
                    EnqueueExternalControl(() =>
                    {
                        if (_disposed || !ReferenceEquals(Volatile.Read(ref _externalBackend), ext)) return;
                        ext.Pause();
                        // 路由 B 非精确关键帧跳转：只暂停外部后端，待视频落位 OnBufferingCompleted 拿到真实 videoTicks 后单次对齐
                        if (preSeek)
                            ext.Seek(seconds);
                    });
                }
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
            var ext = Volatile.Read(ref _externalBackend);
            if (ext != null)
            {
                EnqueueExternalControl(() =>
                {
                    if (_disposed || !ReferenceEquals(Volatile.Read(ref _externalBackend), ext)) return;
                    double latestRate = ReadDesiredSpeed(rate);
                    ext.SetPlaybackRate(latestRate);
                });
            }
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
            var ext = Volatile.Read(ref _externalBackend);
            if (ext != null)
            {
                EnqueueExternalControl(() =>
                {
                    if (_disposed || !ReferenceEquals(Volatile.Read(ref _externalBackend), ext)) return;
                    double latestVolume;
                    lock (_gate) latestVolume = _volume;
                    ext.SetVolume(latestVolume);
                });
            }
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
            var ext = Volatile.Read(ref _externalBackend);
            if (ext != null)
            {
                EnqueueExternalControl(() =>
                {
                    if (_disposed || !ReferenceEquals(Volatile.Read(ref _externalBackend), ext)) return;
                    bool latestMute;
                    lock (_gate) latestMute = _mute || _externalAudioTrackDisabled;
                    ext.SetMute(latestMute);
                });
            }
            EmitSnapshot();
        }
        catch (Exception ex)
        {
            SafeLog("[flyleaf] SetMute 异常: " + ex.Message);
        }
    }

    public bool SetAudioTrack(int trackId)
    {
        return TryExecuteWithNonBlockingRouteLocks(
            isDisposedOrBusy: () => _disposed
                || Volatile.Read(ref _audioSwitchCommitInFlight) != 0
                || Volatile.Read(ref _hotDowngradeInProgress) != 0,
            nativeAudioPrepGate: _nativeAudioPrepGate,
            routeLifecycle: _routeLifecycle,
            timeoutMs: 10,
            releaseRouteGate: ReleaseRouteGate,
            body: () => SetAudioTrackCore(trackId));
    }

    private bool SetAudioTrackCore(int trackId)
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

    public Task<VideoHotSwitchOutcome> SwitchVideoStreamAsync(
        string videoUrl,
        string? originalVideoUrl,
        IReadOnlyList<string>? backupProxyUrls = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(VideoHotSwitchOutcome.Cancelled);
        if (_disposed || string.IsNullOrWhiteSpace(videoUrl))
            return Task.FromResult(VideoHotSwitchOutcome.Ineligible);

        var version = Volatile.Read(ref _loadVersion);
        var ticket = _videoHotSwitchCoordinator.BeginSwitch(cancellationToken);
        return Task.Run(() =>
        {
            try
            {
                return SwitchVideoStreamCore(videoUrl, originalVideoUrl, backupProxyUrls, version, ticket);
            }
            finally
            {
                _videoHotSwitchCoordinator.Complete(ticket);
            }
        });
    }

    private bool IsVideoSwitchStillValid(int loadVersion, VideoHotSwitchCoordinator.SwitchTicket ticket, CancellationToken linkedToken)
        => !_disposed
           && loadVersion == Volatile.Read(ref _loadVersion)
           && Volatile.Read(ref _hotDowngradeInProgress) == 0
           && !linkedToken.IsCancellationRequested
           && _videoHotSwitchCoordinator.IsCurrent(ticket.Version, ticket.Token);

    private VideoHotSwitchOutcome SwitchVideoStreamCore(
        string videoUrl,
        string? originalVideoUrl,
        IReadOnlyList<string>? backupProxyUrls,
        int version,
        VideoHotSwitchCoordinator.SwitchTicket ticket)
    {
        var activeLoadCt = ReadActiveLoadToken();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ticket.Token, activeLoadCt);
        var ct = linkedCts.Token;
        var startedAt = Environment.TickCount64;

        try
        {
            if (!IsVideoSwitchStillValid(version, ticket, ct))
                return VideoHotSwitchOutcome.Cancelled;

            PlaybackMediaSource? currentSource;
            PlaybackLoadOptions? options;
            bool fileLoaded;
            lock (_gate)
            {
                currentSource = _currentSource;
                options = _currentOptions;
                fileLoaded = _fileLoaded;
            }

            if (options == null || !CanHotSwitchVideoStream(
                    _disposed,
                    fileLoaded,
                    currentSource,
                    _player.Status,
                    _player.Video.IsOpened,
                    videoUrl))
            {
                return VideoHotSwitchOutcome.Ineligible;
            }

            var candidates = new List<string> { videoUrl };
            if (backupProxyUrls != null)
            {
                foreach (var backup in backupProxyUrls)
                {
                    if (!string.IsNullOrWhiteSpace(backup) && !candidates.Contains(backup, StringComparer.Ordinal))
                        candidates.Add(backup);
                }
            }

            var effRef = string.IsNullOrWhiteSpace(options.Referrer)
                ? FlyleafOptionsBuilder.DefaultReferrer
                : options.Referrer!.Trim();
            var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
                ? FlyleafOptionsBuilder.DefaultUserAgent
                : options.UserAgent!.Trim();
            var formatOpt = FlyleafOptionsBuilder.BuildFormatOptions(effRef, effUa, isLive: false);

            var outcome = VideoHotSwitchOutcome.Failed;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (!IsVideoSwitchStillValid(version, ticket, ct))
                    return VideoHotSwitchOutcome.Cancelled;

                var candidateUrl = candidates[i];
                var extVideo = new ExternalVideoStream
                {
                    Url = candidateUrl,
                    Referrer = effRef,
                    HTTPHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["Referer"] = effRef,
                        ["User-Agent"] = effUa,
                    },
                    FormatOpt = formatOpt,
                };

                // 不持 _routeGate、不暂停音频，直接在独立暂存解复用器上预缓冲并原子换视频管线
                var result = _player.HotSwitchVideoStream(extVideo, ct);
                if (result == VideoHotSwitchResult.Succeeded)
                {
                    if (!IsVideoSwitchStillValid(version, ticket, ct) && version != Volatile.Read(ref _loadVersion))
                        return VideoHotSwitchOutcome.Cancelled;

                    var effectiveOrig = !string.IsNullOrWhiteSpace(originalVideoUrl) ? originalVideoUrl : candidateUrl;
                    lock (_gate)
                    {
                        if (_disposed || version != Volatile.Read(ref _loadVersion) || _currentSource == null)
                            return VideoHotSwitchOutcome.Cancelled;
                        _currentSource = WithSwitchedVideo(_currentSource, candidateUrl, effectiveOrig);
                    }

                    SafeLog($"[video-switch] hot-switch ok elapsed={Environment.TickCount64 - startedAt}ms candidate={i + 1}/{candidates.Count}");
                    SafeInvoke(() => VideoReconfig?.Invoke());
                    EmitSnapshot();
                    return VideoHotSwitchOutcome.Succeeded;
                }

                if (result == VideoHotSwitchResult.Cancelled)
                    return VideoHotSwitchOutcome.Cancelled;
                if (result == VideoHotSwitchResult.Ineligible)
                    return VideoHotSwitchOutcome.Ineligible;

                outcome = VideoHotSwitchOutcome.Failed;
                SafeLog($"[video-switch] hot-switch candidate failed {i + 1}/{candidates.Count}");
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            return VideoHotSwitchOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            SafeLog($"[video-switch] hot-switch exception: {ex.Message}");
            return IsVideoSwitchStillValid(version, ticket, ct)
                ? VideoHotSwitchOutcome.Failed
                : VideoHotSwitchOutcome.Cancelled;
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
        var ticket = _hotSwitchCoordinator.BeginSwitch(cancellationToken);
        return Task.Run(() =>
        {
            try
            {
                return SwitchExternalAudioCore(
                    audioUrl,
                    originalAudioUrl,
                    audioTrackId,
                    audioCodecs,
                    sampleRate,
                    version,
                    ticket);
            }
            finally
            {
                _hotSwitchCoordinator.Complete(ticket);
            }
        });
    }

    private bool IsSwitchStillValid(int loadVersion, AudioHotSwitchCoordinator.SwitchTicket ticket, CancellationToken linkedToken)
        => !_disposed
           && loadVersion == Volatile.Read(ref _loadVersion)
           && Volatile.Read(ref _hotDowngradeInProgress) == 0
           && !linkedToken.IsCancellationRequested
           && _hotSwitchCoordinator.IsCurrent(ticket.Version, ticket.Token);

    private bool CanRollbackCancelledSwitch(int loadVersion, long switchVersion)
        => !_disposed
           && loadVersion == Volatile.Read(ref _loadVersion)
           && Volatile.Read(ref _hotDowngradeInProgress) == 0
           && switchVersion == _hotSwitchCoordinator.ActiveVersion;

    private bool AcquireNativePrepAndRouteGateWhile(Func<bool> canContinue)
    {
        bool prepEntered = false;
        while (!prepEntered)
        {
            if (!canContinue())
                return false;
            prepEntered = _nativeAudioPrepGate.Wait(50);
        }

        while (true)
        {
            if (!canContinue())
            {
                _nativeAudioPrepGate.Release();
                return false;
            }
            if (_routeLifecycle.WaitForGate(50))
            {
                if (!canContinue())
                {
                    ReleaseRouteGate();
                    _nativeAudioPrepGate.Release();
                    return false;
                }
                return true;
            }
        }
    }

    private double ReadLivePlaybackSeconds()
        => Math.Max(0, _player.CurTime) / 10_000_000.0;

    private bool AcquireRouteGateWhileValid(int loadVersion, AudioHotSwitchCoordinator.SwitchTicket ticket, CancellationToken linkedToken)
    {
        while (true)
        {
            if (!IsSwitchStillValid(loadVersion, ticket, linkedToken))
                return false;
            if (_routeLifecycle.WaitForGate(50))
            {
                if (!IsSwitchStillValid(loadVersion, ticket, linkedToken))
                {
                    ReleaseRouteGate();
                    return false;
                }
                return true;
            }
        }
    }

    private void TrimStaleAudioFramesBeforeCommit(long liveVideoTicks, long maxLagTicks = 200L * 10_000)
    {
        long minKeepTicks = liveVideoTicks - maxLagTicks;
        var frames = _player.AudioDecoder.Frames;
        while (frames.Count > 1 && frames.TryPeek(out var frame) && frame != null && frame.Timestamp < minKeepTicks)
            frames.TryDequeue(out _);
    }

    private void RestoreProbePauseIfUnpreempted(int loadVersion, long switchVersion)
    {
        if (!AcquireNativePrepAndRouteGateWhile(() =>
                _probePauseTracker.IsActiveFor(loadVersion)
                && CanRollbackCancelledSwitch(loadVersion, switchVersion)))
            return;

        try
        {
            if (_activeRouteKind == AudioRouteKind.NativeXAudio2
                && !_player.Audio.IsOpened
                && _currentSource is { HasSeparateAudio: true } restoreSource
                && _currentOptions is { } restoreOptions)
            {
                _player.Audio.Enabled = true;
                _player.Open(BuildExternalAudioStream(restoreSource, restoreOptions), resync: true, defaultAudio: true);
            }

            if (_probePauseTracker.TryConsumeForResume(loadVersion, _seekCoordinator.UserPaused, _player.Status))
            {
                if (Volatile.Read(ref _externalBackend) is { } ext)
                {
                    try { ext.Pause(); } catch { }
                    _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                }
                _player.Play();
                EmitSnapshot();
            }
        }
        catch (Exception ex)
        {
            SafeLog("[audio-route] 恢复直通探测暂停态异常: " + ex.Message);
        }
        finally
        {
            ReleaseRouteGate();
            _nativeAudioPrepGate.Release();
        }
    }

    private bool SwitchExternalAudioCore(
        string audioUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int sampleRate,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket)
    {
        var activeLoadCt = ReadActiveLoadToken();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ticket.Token, activeLoadCt);
        var ct = linkedCts.Token;
        bool switched = false;

        try
        {
            if (!IsSwitchStillValid(version, ticket, ct))
                return false;

            // Phase 1: 快照当前播放上下文（不持锁预热，绝不暂停视频或停掉原音轨）
            PlaybackMediaSource? currentSource;
            PlaybackLoadOptions? options;
            bool fileLoaded;
            double initVolume;
            bool initMute;
            AudioRouteKind initialRouteKind;
            bool hadExternalBackend;
            lock (_gate)
            {
                currentSource = _currentSource;
                options = _currentOptions;
                fileLoaded = _fileLoaded;
                initVolume = _volume;
                initMute = _mute;
                initialRouteKind = _activeRouteKind;
                hadExternalBackend = _externalBackend != null;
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

            bool wasPlaying = _probePauseTracker.ResolveEffectiveWasPlaying(version, _player.Status, _seekCoordinator.UserPaused);
            double curSec = ReadLivePlaybackSeconds();
            double effRate = ReadDesiredSpeed(null);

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

            // Route C（WASAPI 独占直通）仍需探测同一 AudioDemuxer 的原始包格式；若未命中直通则全程无感切换
            if (routeRequest.PassthroughEnabled && AudioSinkRouter.IsDolbyEac3(routeRequest))
            {
                switched = SwitchExternalAudioWithPassthroughProbe(newSource, options, routeRequest, version, ticket, ct, wasPlaying, curSec, effRate);
                return switched;
            }

            var decision = _audioRouter.Decide(routeRequest);
            if (!string.IsNullOrEmpty(decision.FallbackReason))
                SafeLog($"[audio-route] {decision.FallbackReason}");

            // Phase 2A: 切向 Route B（WinRT Dolby Atmos）——后台静音预热至真正 Playing 且位置推进后再原子切换
            bool attemptedWinRt = false;
            if (decision.Route == AudioRouteKind.WinRtDolbyAtmos)
            {
                attemptedWinRt = true;
                var winrt = PrepareWinRtBackendForHotSwitch(
                    routeRequest,
                    curSec,
                    effRate,
                    wasPlaying,
                    version,
                    ticket,
                    ct);
                if (!IsSwitchStillValid(version, ticket, ct))
                {
                    winrt?.Dispose();
                    return false;
                }

                if (winrt != null)
                {
                    switched = CommitWinRtHotSwitch(winrt, newSource, routeRequest, decision, audioTrackId, version, ticket, ct);
                    return switched;
                }

                decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动或静音预热未通过，已自动回退至原生解码");
                SafeLog("[audio-route] " + decision.FallbackReason);
            }

            // Phase 2B: 切向 Route A（XAudio2）——Route C 共用 AudioDemuxer 须先预热缓存再持锁停旧直通并打开新轨
            if (initialRouteKind == AudioRouteKind.WasapiExclusivePassthrough)
            {
                switched = SwitchFromWasapiPassthroughToRouteASeamless(newSource, options, routeRequest, decision, audioTrackId, version, ticket, ct);
                return switched;
            }

            if (hadExternalBackend || initialRouteKind != AudioRouteKind.NativeXAudio2)
            {
                switched = SwitchFromExternalToRouteASeamless(newSource, options, routeRequest, decision, audioTrackId, version, ticket, ct, wasPlaying, initMute);
                return switched;
            }

            // Route A -> Route A：直接打开新外挂音轨并对齐当前实时时间，不暂停画面；若刚回退自 WinRT 预热则强制重建 XAudio2 引擎
            switched = SwitchRouteAToRouteASeamless(newSource, options, routeRequest, decision, audioTrackId, version, ticket, ct, forceAudioEngineRebuild: attemptedWinRt);
            return switched;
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
            if (!switched && _probePauseTracker.IsActiveFor(version) && CanRollbackCancelledSwitch(version, ticket.Version))
                RestoreProbePauseIfUnpreempted(version, ticket.Version);
        }
    }

    private bool CommitWinRtHotSwitch(
        WinRtDolbyAudioBackend winrt,
        PlaybackMediaSource newSource,
        AudioRouteRequest routeRequest,
        AudioRouteDecision decision,
        int audioTrackId,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct)
    {
        if (!AcquireRouteGateWhileValid(version, ticket, ct))
        {
            winrt.Dispose();
            return false;
        }

        try
        {
            Interlocked.Exchange(ref _audioSwitchCommitInFlight, 1);
            double commitVolume;
            bool commitMute;
            double commitSpeed;
            bool shouldBePlaying;
            AudioRouteKind prevRoute;
            IAudioSinkBackend? oldBackend = null;
            Action<string>? oldFaultHandler = null;

            bool canHotSwitch;
            lock (_gate)
            {
                prevRoute = _activeRouteKind;
                oldBackend = _externalBackend;
                oldFaultHandler = _externalFaultHandler;
                commitVolume = _volume;
                commitMute = _mute;
                commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                shouldBePlaying = !_seekCoordinator.UserPaused
                    && (_player.Status == Status.Playing || _probePauseTracker.IsActiveFor(version));
                canHotSwitch = CanHotSwitchExternalAudio(_disposed, _fileLoaded, _currentSource, _player.Status, _player.Video.IsOpened, newSource.AudioUrl);
            }
            if (!canHotSwitch)
            {
                winrt.Dispose();
                return false;
            }

            if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                winrt.SetPlaybackRate(commitSpeed);

            if (shouldBePlaying)
            {
                double liveSec = ReadLivePlaybackSeconds();
                long posTicks = winrt.ReadCurrentPositionTicks();
                if (posTicks < 0 || Math.Abs(liveSec - posTicks / 10_000_000.0) > 0.12)
                    winrt.Seek(liveSec);
                if (!winrt.DesiredPlaying || !winrt.IsPlayingState)
                    winrt.Play();
            }
            else
            {
                winrt.Pause();
            }

            bool isRouteBToRouteB = prevRoute == AudioRouteKind.WinRtDolbyAtmos;
            Action<string> newFaultHandler = msg => OnExternalBackendFaulted(winrt, version, msg);
            bool committed = CommitPrewarmedExternalBackend(
                isStillValid: () => IsSwitchStillValid(version, ticket, ct),
                stopOrDisableOldAudio: () => StopOrDisableOldAudioForWinRtCommit(
                    prevRoute,
                    clearRawPacketTap: () => SetRawAudioPacketTap(null, null, null),
                    detachAndStopOldBackend: () =>
                    {
                        if (oldFaultHandler != null && oldBackend != null)
                            oldBackend.Faulted -= oldFaultHandler;
                        try { oldBackend?.Stop(); } catch { }
                    },
                    disableNativeAudio: () => _player.DisableAudioForExternalClock()),
                bindNewClockAndBackend: () =>
                {
                    lock (_gate)
                    {
                        oldBackend ??= _externalBackend;
                        oldFaultHandler ??= _externalFaultHandler;
                        _externalFaultHandler = newFaultHandler;
                        winrt.Faulted += newFaultHandler;
                        _externalBackend = winrt;
                        _activeRouteKind = AudioRouteKind.WinRtDolbyAtmos;
                        _externalAudioClock = winrt.Clock;
                        _currentSource = newSource;
                        _currentRouteRequest = routeRequest;
                        _externalAudioTrackDisabled = false;
                    }
                    winrt.Clock.IsDiscontinuous = true;
                    _player.ExternalClockResyncHandler = HandleExternalClockResyncRequest;
                    _player.ExternalAudioClock = new ExternalAudioClockAdapter(winrt.Clock);
                },
                unmuteAndRestoreVolume: () =>
                {
                    winrt.SetVolume(commitVolume);
                    winrt.SetMute(commitMute);
                    if (!shouldBePlaying)
                        winrt.Pause();
                },
                disposeNewBackend: () => winrt.Dispose(),
                disposeOldBackend: () =>
                {
                    try { oldBackend?.Dispose(); } catch { }
                },
                stopOldBeforeBind: !isRouteBToRouteB);

            if (!committed)
                return false;

            _externalPausedRecoveryTracker.Reset();
            UpdateExternalStallWatchdog();
            if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                _player.Speed = commitSpeed;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
            _player.Audio.Mute = commitMute;
            if (_probePauseTracker.TryConsumeForResume(version, _seekCoordinator.UserPaused, _player.Status))
            {
                winrt.Pause();
                _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                _player.Play();
            }
            else
            {
                bool isBufferingNow;
                lock (_gate) isBufferingNow = _buffering;
                if (!isBufferingNow && !_player.IsBuffering)
                    _seekCoordinator.SetResumeExternalOnBufferingComplete(false);
            }
            RefreshAudioTrackIds();

            var (extRouteName, extBadge) = ResolveAudioRouteState(AudioRouteKind.WinRtDolbyAtmos, decision);
            SetAudioRouteState(extRouteName, extBadge);
            SafeLog($"[audio-route] 已无感热切换音轨至 {extRouteName}: track={audioTrackId} cur={ReadLivePlaybackSeconds():0.###}s");
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _audioSwitchCommitInFlight, 0);
            ReleaseRouteGate();
        }
    }

    private bool SwitchFromWasapiPassthroughToRouteASeamless(
        PlaybackMediaSource newSource,
        PlaybackLoadOptions options,
        AudioRouteRequest routeRequest,
        AudioRouteDecision decision,
        int audioTrackId,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct)
    {
        var effRef = string.IsNullOrWhiteSpace(options.Referrer)
            ? FlyleafOptionsBuilder.DefaultReferrer
            : options.Referrer!.Trim();
        var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
            ? FlyleafOptionsBuilder.DefaultUserAgent
            : options.UserAgent!.Trim();
        double warmCurSec = ReadLivePlaybackSeconds();
        double durationSec = Math.Max(0, _player.Duration / 10_000_000.0);

        return ExecuteRouteCToRouteASwitch(
            isStillValid: () => IsSwitchStillValid(version, ticket, ct),
            prewarm: token =>
            {
                if (!string.IsNullOrWhiteSpace(newSource.AudioUrl))
                {
                    RouteAAudioPrewarmer.PrewarmAsync(
                        newSource.AudioUrl,
                        effRef,
                        effUa,
                        warmCurSec,
                        durationSec,
                        RouteAAudioPrewarmer.DefaultTimeout,
                        token).GetAwaiter().GetResult();
                }
            },
            ct: ct,
            acquireLocksAndCommit: () =>
            {
                if (!AcquireNativePrepAndRouteGateWhile(() => IsSwitchStillValid(version, ticket, ct)))
                    return false;

                try
                {
                    Interlocked.Exchange(ref _audioSwitchCommitInFlight, 1);
                    if (!CanHotSwitchExternalAudio(_disposed, _fileLoaded, _currentSource, _player.Status, _player.Video.IsOpened, newSource.AudioUrl))
                        return false;

                    PlaybackMediaSource? prevSource;
                    PlaybackLoadOptions? prevOptions;
                    double commitVolume;
                    bool commitMute;
                    double commitSpeed;
                    IAudioSinkBackend? oldBackend = null;
                    Action<string>? oldFaultHandler = null;
                    lock (_gate)
                    {
                        prevSource = _currentSource;
                        prevOptions = _currentOptions;
                        commitVolume = _volume;
                        commitMute = _mute;
                        commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                    }

                    bool openOk = false;
                    string? openError = null;
                    return CommitRouteCToRouteASwitch(
                        isStillValid: () => IsSwitchStillValid(version, ticket, ct),
                        teardownPassthroughBeforeOpen: () =>
                        {
                            // Route C 与 Flyleaf 共用同一 AudioDemuxer/AudioDecoder：先完整停并解绑 WASAPI 与外部时钟再开新轨
                            SetRawAudioPacketTap(null, null, null);
                            _player.ExternalClockResyncHandler = null;
                            lock (_gate)
                            {
                                oldBackend = _externalBackend;
                                oldFaultHandler = _externalFaultHandler;
                                _externalBackend = null;
                                _externalFaultHandler = null;
                                _externalAudioClock = null;
                                _activeRouteKind = AudioRouteKind.NativeXAudio2;
                                _externalAudioTrackDisabled = false;
                            }
                            if (oldBackend != null)
                            {
                                if (oldFaultHandler != null)
                                    oldBackend.Faulted -= oldFaultHandler;
                                try { oldBackend.Stop(); } catch { }
                                try { oldBackend.Dispose(); } catch { }
                            }
                            _seekCoordinator.Reset();
                            _player.Audio.Mute = true;
                            _player.ExternalAudioClock = null;
                            UpdateExternalStallWatchdog();
                        },
                        openRouteA: () =>
                        {
                            _player.Audio.Enabled = true;
                            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                            _player.Audio.Mute = commitMute;
                            var extAudio = BuildExternalAudioStream(newSource, options);
                            var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                            openOk = audioArgs.Success;
                            openError = audioArgs.Error;
                            return openOk;
                        },
                        onOpenSuccess: () =>
                        {
                            _player.Audio.EnsureInitializedFromDecoder();
                            var nativeTrackIds = CollectNativeAudioTrackIds();
                            long liveTicks = Math.Max(0, _player.CurTime);
                            TrimStaleAudioFramesBeforeCommit(liveTicks, maxLagTicks: 2_000L * 10_000);
                            lock (_gate)
                            {
                                _activeRouteKind = AudioRouteKind.NativeXAudio2;
                                _currentSource = newSource;
                                _currentRouteRequest = routeRequest;
                                _externalAudioTrackDisabled = false;
                                _audioTrackIds = nativeTrackIds;
                            }
                            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                            _player.Audio.Mute = commitMute;
                            if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                                _player.Speed = commitSpeed;
                            _player.EnsureNativeAudioStarted();
                            RefreshAudioTrackIds();
                            var (routeName, badge) = ResolveAudioRouteState(AudioRouteKind.NativeXAudio2, decision);
                            SetAudioRouteState(routeName, badge);
                            if (_probePauseTracker.TryConsumeForResume(version, _seekCoordinator.UserPaused, _player.Status))
                                _player.Play();
                            SafeLog($"[audio-route] 已从路由 C 切换至路由 A ({routeName}): track={audioTrackId} cur={liveTicks / 10_000_000.0:0.###}s");
                        },
                        onOpenFailed: () =>
                        {
                            if (!openOk)
                            {
                                lock (_gate) _optionFailures.Add("HotSwitchAudio: " + (openError ?? "打开音轨失败"));
                                SafeLog("[audio-route] 路由 C 切回路由 A 打开新音轨失败: " + openError);
                            }

                            if (prevSource is { HasSeparateAudio: true } && prevOptions != null)
                            {
                                var rollbackArgs = _player.Open(BuildExternalAudioStream(prevSource, prevOptions), resync: true, defaultAudio: true);
                                if (rollbackArgs.Success)
                                    _player.Audio.EnsureInitializedFromDecoder();
                            }

                            if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                                _player.Speed = commitSpeed;
                            RefreshAudioTrackIds();
                            SetAudioRouteState("XAudio2", "XAudio2 (降级)");
                            if (_probePauseTracker.TryConsumeForResume(version, _seekCoordinator.UserPaused, _player.Status))
                                _player.Play();
                        });
                }
                finally
                {
                    Interlocked.Exchange(ref _audioSwitchCommitInFlight, 0);
                    ReleaseRouteGate();
                    _nativeAudioPrepGate.Release();
                }
            });
    }

    private bool SwitchFromExternalToRouteASeamless(
        PlaybackMediaSource newSource,
        PlaybackLoadOptions options,
        AudioRouteRequest routeRequest,
        AudioRouteDecision decision,
        int audioTrackId,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct,
        bool wasPlaying,
        bool initMute)
    {
        bool initiallyWasapi;
        lock (_gate) initiallyWasapi = _activeRouteKind == AudioRouteKind.WasapiExclusivePassthrough;
        if (initiallyWasapi)
            return SwitchFromWasapiPassthroughToRouteASeamless(newSource, options, routeRequest, decision, audioTrackId, version, ticket, ct);

        var effRef = string.IsNullOrWhiteSpace(options.Referrer)
            ? FlyleafOptionsBuilder.DefaultReferrer
            : options.Referrer!.Trim();
        var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
            ? FlyleafOptionsBuilder.DefaultUserAgent
            : options.UserAgent!.Trim();
        double warmCurSec = ReadLivePlaybackSeconds();
        double durationSec = Math.Max(0, _player.Duration / 10_000_000.0);

        return ExecuteRouteAToRouteASwitch(
            isStillValid: () => IsSwitchStillValid(version, ticket, ct),
            prewarm: token =>
            {
                if (!string.IsNullOrWhiteSpace(newSource.AudioUrl))
                {
                    RouteAAudioPrewarmer.PrewarmAsync(
                        newSource.AudioUrl,
                        effRef,
                        effUa,
                        warmCurSec,
                        durationSec,
                        RouteAAudioPrewarmer.DefaultTimeout,
                        token).GetAwaiter().GetResult();
                }
            },
            ct: ct,
            acquireLocksAndCommit: () =>
            {
                bool prepEntered = false;
                bool openedFlyleafAudio = false;
                try
                {
                    while (!prepEntered)
                    {
                        if (!IsSwitchStillValid(version, ticket, ct))
                            return false;
                        prepEntered = _nativeAudioPrepGate.Wait(50);
                    }

                    if (!IsSwitchStillValid(version, ticket, ct))
                        return false;

                    bool isCurrentlyWasapi;
                    lock (_gate) isCurrentlyWasapi = _activeRouteKind == AudioRouteKind.WasapiExclusivePassthrough;
                    if (isCurrentlyWasapi)
                    {
                        _nativeAudioPrepGate.Release();
                        prepEntered = false;
                        return SwitchFromWasapiPassthroughToRouteASeamless(newSource, options, routeRequest, decision, audioTrackId, version, ticket, ct);
                    }

                    Volatile.Write(ref _nativeAudioOwnerSwitchVersion, ticket.Version);
                    // 预热期间保持旧 WinRT 音轨持续播放，将 Flyleaf XAudio2 保持静音且 ExternalAudioClock 仍然激活
                    _player.Audio.Mute = true;
                    var extAudio = BuildExternalAudioStream(newSource, options);
                    var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                    if (!audioArgs.Success)
                    {
                        if (IsSwitchStillValid(version, ticket, ct))
                        {
                            lock (_gate) _optionFailures.Add("HotSwitchAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                            SafeLog("[audio-route] 热切换外挂音轨打开失败: " + audioArgs.Error);
                        }
                        CleanupFailedRouteAPrewarm(version, ticket.Version);
                        return false;
                    }
                    openedFlyleafAudio = true;

                    int kickCount = 0;
                    bool resyncTried = false;
                    long lastKickMs = Environment.TickCount64 - 250;
                    if (wasPlaying || _player.Status == Status.Playing || !_player.Audio.IsDeviceReady)
                    {
                        int waitMs = (wasPlaying || _player.Status == Status.Playing) ? 3_000 : 500;
                        var deadline = Environment.TickCount64 + waitMs;
                        while (IsSwitchStillValid(version, ticket, ct) && Environment.TickCount64 < deadline)
                        {
                            bool framesEmpty = _player.AudioDecoder.Frames.IsEmpty;
                            bool formatReady = _player.AudioDecoder.SampleRate > 0
                                && _player.AudioDecoder.SampleFormat != AVSampleFormat.None;
                            if ((!framesEmpty || formatReady) && !_player.Audio.IsDeviceReady)
                                _player.Audio.EnsureInitializedFromDecoder();

                            bool demuxerRunning = _player.AudioDecoder.OnVideoDemuxer
                                ? _player.VideoDemuxer.IsRunning
                                : (!_player.AudioDemuxer.Disposed && _player.AudioDemuxer.IsRunning);
                            bool decoderRunning = !_player.AudioDecoder.Disposed && _player.AudioDecoder.IsRunning;
                            bool ended = _player.AudioDecoder.Status == FlyleafLib.MediaFramework.Status.Ended
                                || (!_player.AudioDecoder.OnVideoDemuxer
                                    && !_player.AudioDemuxer.Disposed
                                    && _player.AudioDemuxer.Status == FlyleafLib.MediaFramework.Status.Ended);

                            long nowMs = Environment.TickCount64;
                            var waitAction = EvaluateRouteAPrewarmWaitStep(
                                framesEmpty,
                                _player.Audio.IsDeviceReady,
                                _player.Status == Status.Playing,
                                wasPlaying,
                                demuxerRunning,
                                decoderRunning,
                                ended,
                                kickCount,
                                resyncTried,
                                nowMs - lastKickMs,
                                audioInitFailed: _player.Audio.HasFailedInitialization);

                            if (waitAction is RouteAPrewarmWaitAction.Ready or RouteAPrewarmWaitAction.StopWaiting)
                                break;

                            if (waitAction == RouteAPrewarmWaitAction.KickDemuxerAndDecoder)
                            {
                                kickCount++;
                                lastKickMs = nowMs;
                                if (!_player.AudioDecoder.OnVideoDemuxer && !_player.AudioDemuxer.Disposed && !_player.AudioDemuxer.IsRunning)
                                    _player.AudioDemuxer.Start();
                                if (!_player.AudioDecoder.Disposed && !_player.AudioDecoder.IsRunning)
                                    _player.AudioDecoder.Start();
                                SafeLog($"[audio-route] 切回路由 A 预热主动拉起音频管线(kick={kickCount}, demuxer={_player.AudioDemuxer.Status}, decoder={_player.AudioDecoder.Status})");
                            }
                            else if (waitAction == RouteAPrewarmWaitAction.ResyncAudioAndStart)
                            {
                                kickCount++;
                                resyncTried = true;
                                lastKickMs = nowMs;
                                long syncMs = Math.Max(0, _player.CurTime / 10_000L);
                                if (!_player.AudioDecoder.OnVideoDemuxer && !_player.AudioDemuxer.Disposed)
                                    _player.decoder.SeekAudio(syncMs);
                                if (!_player.AudioDecoder.OnVideoDemuxer && !_player.AudioDemuxer.Disposed && !_player.AudioDemuxer.IsRunning)
                                    _player.AudioDemuxer.Start();
                                if (!_player.AudioDecoder.Disposed && !_player.AudioDecoder.IsRunning)
                                    _player.AudioDecoder.Start();
                                SafeLog($"[audio-route] 切回路由 A 预热触发音频重同步并重启管线(kick={kickCount}, syncMs={syncMs}, demuxer={_player.AudioDemuxer.Status}, decoder={_player.AudioDecoder.Status})");
                            }

                            Thread.Sleep(25);
                        }
                    }

                    if (!IsSwitchStillValid(version, ticket, ct))
                    {
                        CleanupFailedRouteAPrewarm(version, ticket.Version);
                        return false;
                    }

                    if (!AcquireRouteGateWhileValid(version, ticket, ct))
                    {
                        CleanupFailedRouteAPrewarm(version, ticket.Version);
                        return false;
                    }

                    try
                    {
                        Interlocked.Exchange(ref _audioSwitchCommitInFlight, 1);
                        if (!CanHotSwitchExternalAudio(_disposed, _fileLoaded, _currentSource, _player.Status, _player.Video.IsOpened, newSource.AudioUrl))
                        {
                            CleanupFailedRouteAPrewarmUnderGate(version, ticket.Version);
                            return false;
                        }

                        // 在解除 ExternalAudioClock 前确保原生音频设备已就绪，并预取实时轨号以消除瞬态 tracks=0 假掉线窗口
                        _player.Audio.EnsureInitializedFromDecoder();
                        var nativeTrackIds = CollectNativeAudioTrackIds();
                        if (!_player.Audio.IsOpenedRealtime || !_player.Audio.IsDeviceReady || _player.AudioDecoder.Frames.IsEmpty)
                        {
                            SafeLog(
                                $"[audio-route] 切回路由 A 时音频设备未就绪: opened={_player.Audio.IsOpenedRealtime} " +
                                $"ready={_player.Audio.IsDeviceReady} stream={_player.Audio.StreamIndexRealtime} " +
                                $"enabled={_player.Audio.Enabled} demuxer={_player.AudioDemuxer.Status} " +
                                $"decoder={_player.AudioDecoder.Status} frames={_player.AudioDecoder.Frames.Count} " +
                                $"sampleFmt={_player.AudioDecoder.SampleFormat} sampleRate={_player.AudioDecoder.SampleRate} " +
                                $"kicks={kickCount} critErr={_player.Audio.HasCriticalError} lastInitErr={_player.Audio.LastInitializationError ?? "none"}");
                        }

                        double commitVolume;
                        bool commitMute;
                        double commitSpeed;
                        IAudioSinkBackend? oldBackend;
                        Action<string>? oldFaultHandler;
                        lock (_gate)
                        {
                            commitVolume = _volume;
                            commitMute = _mute;
                            commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                            oldBackend = _externalBackend;
                            oldFaultHandler = _externalFaultHandler;
                            _externalBackend = null;
                            _externalFaultHandler = null;
                            _externalAudioClock = null;
                            _activeRouteKind = AudioRouteKind.NativeXAudio2;
                            _currentSource = newSource;
                            _currentRouteRequest = routeRequest;
                            _externalAudioTrackDisabled = false;
                            _audioTrackIds = nativeTrackIds;
                        }

                        long liveTicks = Math.Max(0, _player.CurTime);
                        TrimStaleAudioFramesBeforeCommit(liveTicks);
                        if (_player.AudioDecoder.Frames.TryPeek(out var latestFrame)
                            && latestFrame != null
                            && Math.Abs(latestFrame.Timestamp - liveTicks) > 3_000L * 10_000)
                        {
                            _player.decoder.SeekAudio(Math.Max(0, liveTicks / 10_000L));
                            resyncTried = true;
                        }

                        // 先停旧外置后端与回调，再原子解除 ExternalAudioClock 并放开 XAudio2 音量，杜绝双音轨重叠
                        SetRawAudioPacketTap(null, null, null);
                        _player.ExternalClockResyncHandler = null;
                        if (oldBackend != null)
                        {
                            if (oldFaultHandler != null)
                                oldBackend.Faulted -= oldFaultHandler;
                            try { oldBackend.Stop(); } catch { }
                            try { oldBackend.Dispose(); } catch { }
                        }

                        _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                        _player.Audio.Mute = commitMute;
                        if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                            _player.Speed = commitSpeed;
                        _seekCoordinator.Reset();
                        _externalPausedRecoveryTracker.Reset();
                        _player.ExternalAudioClock = null;
                        UpdateExternalStallWatchdog();

                        // 切离 WinRT 杜比后端后无条件完整重建 XAudio2 引擎，避免复用被 Atmos 端点切换震僵的旧实例
                        _player.Audio.ForceFullRebuildFromDecoder();
                        _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                        _player.Audio.Mute = commitMute;

                        if (ShouldRecoverNativeAudioAfterCommit(
                                _player.Audio.IsDeviceReady,
                                _player.AudioDecoder.Frames.IsEmpty,
                                _player.Status,
                                _seekCoordinator.UserPaused))
                        {
                            if (!resyncTried && !_player.AudioDecoder.OnVideoDemuxer && !_player.AudioDemuxer.Disposed)
                                _player.decoder.SeekAudio(Math.Max(0, liveTicks / 10_000L));
                            if (!_player.AudioDecoder.OnVideoDemuxer && !_player.AudioDemuxer.Disposed && !_player.AudioDemuxer.IsRunning)
                                _player.AudioDemuxer.Start();
                            if (!_player.AudioDecoder.Disposed && !_player.AudioDecoder.IsRunning)
                                _player.AudioDecoder.Start();
                            if (!_player.Audio.IsDeviceReady)
                                _player.Audio.ClearInitializationFailureLatch();
                            _player.Audio.EnsureInitializedFromDecoder();
                            _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                            _player.Audio.Mute = commitMute;
                        }

                        bool screamerActive = _player.EnsureNativeAudioStarted();
                        if (ShouldRecoverNativeAudioAfterCommit(
                                _player.Audio.IsDeviceReady,
                                _player.AudioDecoder.Frames.IsEmpty,
                                _player.Status,
                                _seekCoordinator.UserPaused))
                        {
                            SafeLog($"[audio-route] 切回路由 A 提交后启动有界恢复任务(ready={_player.Audio.IsDeviceReady}, frames={_player.AudioDecoder.Frames.Count}, screamer={screamerActive})");
                            SchedulePostCommitRouteARecovery(version, ticket.Version);
                        }

                        RefreshAudioTrackIds();
                        var (routeName, badge) = ResolveAudioRouteState(AudioRouteKind.NativeXAudio2, decision);
                        SetAudioRouteState(routeName, badge);
                        if (_probePauseTracker.TryConsumeForResume(version, _seekCoordinator.UserPaused, _player.Status))
                            _player.Play();
                        SafeLog($"[audio-route] 已无感热切换音轨至路由 A ({routeName}): track={audioTrackId} cur={liveTicks / 10_000_000.0:0.###}s");
                        return true;
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _audioSwitchCommitInFlight, 0);
                        ReleaseRouteGate();
                    }
                }
                catch
                {
                    if (openedFlyleafAudio)
                        CleanupFailedRouteAPrewarm(version, ticket.Version);
                    throw;
                }
                finally
                {
                    if (prepEntered)
                        _nativeAudioPrepGate.Release();
                }
            });
    }

    internal const int MaxRouteARecoveryRebuildAttempts = 3;
    internal const long BaseRouteARecoveryRebuildBackoffMs = 250L;

    internal static bool ShouldAttemptRouteARecoveryRebuild(int attempts, long nowMs, long lastAttemptMs)
    {
        if (attempts >= MaxRouteARecoveryRebuildAttempts)
            return false;
        if (attempts <= 0)
            return true;
        long backoffMs = BaseRouteARecoveryRebuildBackoffMs << Math.Min(attempts - 1, 2);
        return nowMs - lastAttemptMs >= backoffMs;
    }

    private void SchedulePostCommitRouteARecovery(int loadVersion, long switchVersion)
    {
        var loadCt = ReadActiveLoadToken();
        _ = Task.Run(async () =>
        {
            try
            {
                long startMs = Environment.TickCount64;
                long deadlineMs = startMs + 2_500L;
                long lastInitRetryMs = 0;
                int rebuildAttempts = 0;
                bool extraResyncTried = false;

                while (!_disposed && !loadCt.IsCancellationRequested && Environment.TickCount64 < deadlineMs)
                {
                    bool prepEntered = false;
                    bool gateEntered = false;
                    bool recovered = false;
                    bool shouldAbort = false;
                    try
                    {
                        prepEntered = _nativeAudioPrepGate.Wait(50, loadCt);
                        if (prepEntered)
                            gateEntered = _routeLifecycle.WaitForGate(50);

                        if (prepEntered && gateEntered)
                        {
                            if (_disposed
                                || loadCt.IsCancellationRequested
                                || loadVersion != Volatile.Read(ref _loadVersion)
                                || switchVersion != Volatile.Read(ref _nativeAudioOwnerSwitchVersion)
                                || Volatile.Read(ref _hotDowngradeInProgress) != 0
                                || Volatile.Read(ref _audioSwitchCommitInFlight) != 0)
                            {
                                shouldAbort = true;
                            }
                            else
                            {
                                AudioRouteKind routeKind;
                                lock (_gate) routeKind = _activeRouteKind;
                                if (routeKind != AudioRouteKind.NativeXAudio2
                                    || _player.Status != Status.Playing
                                    || _seekCoordinator.UserPaused)
                                {
                                    shouldAbort = true;
                                }
                                else
                                {
                                    long nowMs = Environment.TickCount64;
                                    if (!_player.Audio.IsDeviceReady
                                        && ShouldAttemptRouteARecoveryRebuild(rebuildAttempts, nowMs, lastInitRetryMs))
                                    {
                                        rebuildAttempts++;
                                        lastInitRetryMs = nowMs;
                                        _player.Audio.ForceFullRebuildFromDecoder();
                                    }

                                    if (!extraResyncTried
                                        && nowMs - startMs >= 800L
                                        && _player.AudioDecoder.Frames.IsEmpty
                                        && !_player.AudioDecoder.OnVideoDemuxer
                                        && !_player.AudioDemuxer.Disposed)
                                    {
                                        extraResyncTried = true;
                                        long syncMs = Math.Max(0, _player.CurTime / 10_000L);
                                        _player.decoder.SeekAudio(syncMs);
                                        SafeLog($"[audio-route] 切回路由 A 后置恢复触发补救 SeekAudio(syncMs={syncMs})");
                                    }

                                    bool screamerActive = _player.EnsureNativeAudioStarted();
                                    if (_player.Audio.IsDeviceReady && !_player.AudioDecoder.Frames.IsEmpty)
                                    {
                                        double latestVol;
                                        bool latestMute;
                                        lock (_gate)
                                        {
                                            latestVol = _volume;
                                            latestMute = _mute;
                                        }
                                        _player.Audio.Volume = (int)Math.Clamp(Math.Round(latestVol), 0, 100);
                                        _player.Audio.Mute = latestMute;
                                        RefreshAudioTrackIds();
                                        EmitSnapshot();
                                        SafeLog($"[audio-route] 切回路由 A 后置恢复成功(ready=True, frames={_player.AudioDecoder.Frames.Count}, screamer={screamerActive}, rebuilds={rebuildAttempts}, elapsedMs={Environment.TickCount64 - startMs})");
                                        recovered = true;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (gateEntered)
                            ReleaseRouteGate();
                        if (prepEntered)
                            _nativeAudioPrepGate.Release();
                    }

                    if (shouldAbort || recovered)
                        return;

                    await Task.Delay(50, loadCt).ConfigureAwait(false);
                }

                if (!_disposed
                    && !loadCt.IsCancellationRequested
                    && loadVersion == Volatile.Read(ref _loadVersion)
                    && switchVersion == Volatile.Read(ref _nativeAudioOwnerSwitchVersion))
                {
                    SafeLog(
                        $"[audio-route] 切回路由 A 后置恢复超时: opened={_player.Audio.IsOpenedRealtime} " +
                        $"ready={_player.Audio.IsDeviceReady} demuxer={_player.AudioDemuxer.Status} " +
                        $"decoder={_player.AudioDecoder.Status} frames={_player.AudioDecoder.Frames.Count} " +
                        $"sampleFmt={_player.AudioDecoder.SampleFormat} sampleRate={_player.AudioDecoder.SampleRate} " +
                        $"rebuilds={rebuildAttempts} critErr={_player.Audio.HasCriticalError} " +
                        $"lastInitErr={_player.Audio.LastInitializationError ?? "none"}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SafeLog("[audio-route] 切回路由 A 后置恢复异常: " + FormatDiagnosticError(ex));
            }
        });
    }

    private void CleanupFailedRouteAPrewarm(int loadVersion, long switchVersion)
    {
        if (_disposed || loadVersion != Volatile.Read(ref _loadVersion))
            return;
        if (!_routeLifecycle.WaitForGate(2_000))
        {
            // 等锁超时绝不静默放弃清理：登记待清理任务并与 ReleaseRouteGate 做 Dekker 非阻塞复检配对
            _routeAPrewarmCleanup.MarkPending(loadVersion, switchVersion);
            SafeLog("[audio-route] 清理失败的 Route A 预热音轨等锁超时，已登记待清理任务");
            if (_routeLifecycle.WaitForGate(0))
            {
                try
                {
                    DrainPendingRouteAPrewarmCleanupUnderGate();
                }
                finally
                {
                    ReleaseRouteGate();
                }
            }
            return;
        }
        try
        {
            CleanupFailedRouteAPrewarmUnderGate(loadVersion, switchVersion);
        }
        finally
        {
            ReleaseRouteGate();
        }
    }

    private void DrainPendingRouteAPrewarmCleanupUnderGate()
    {
        if (_routeAPrewarmCleanup.TryTake(out var pendingLoadVersion, out var pendingSwitchVersion))
            CleanupFailedRouteAPrewarmUnderGate(pendingLoadVersion, pendingSwitchVersion);
    }

    private void CleanupFailedRouteAPrewarmUnderGate(int loadVersion, long switchVersion)
    {
        if (_disposed || loadVersion != Volatile.Read(ref _loadVersion))
            return;
        bool shouldCleanup;
        bool latestMute;
        lock (_gate)
        {
            shouldCleanup = _activeRouteKind != AudioRouteKind.NativeXAudio2
                && Volatile.Read(ref _nativeAudioOwnerSwitchVersion) == switchVersion;
            latestMute = _mute;
        }
        if (shouldCleanup)
        {
            try { _player.DisableAudioForExternalClock(); } catch { }
            try { _player.Audio.Mute = latestMute; } catch { }
        }
    }

    private bool SwitchRouteAToRouteASeamless(
        PlaybackMediaSource newSource,
        PlaybackLoadOptions options,
        AudioRouteRequest routeRequest,
        AudioRouteDecision decision,
        int audioTrackId,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct,
        bool forceAudioEngineRebuild = false)
    {
        var effRef = string.IsNullOrWhiteSpace(options.Referrer)
            ? FlyleafOptionsBuilder.DefaultReferrer
            : options.Referrer!.Trim();
        var effUa = string.IsNullOrWhiteSpace(options.UserAgent)
            ? FlyleafOptionsBuilder.DefaultUserAgent
            : options.UserAgent!.Trim();
        double warmCurSec = ReadLivePlaybackSeconds();
        double durationSec = Math.Max(0, _player.Duration / 10_000_000.0);

        return ExecuteRouteAToRouteASwitch(
            isStillValid: () => IsSwitchStillValid(version, ticket, ct),
            prewarm: token =>
            {
                if (!string.IsNullOrWhiteSpace(newSource.AudioUrl))
                {
                    RouteAAudioPrewarmer.PrewarmAsync(
                        newSource.AudioUrl,
                        effRef,
                        effUa,
                        warmCurSec,
                        durationSec,
                        RouteAAudioPrewarmer.DefaultTimeout,
                        token).GetAwaiter().GetResult();
                }
            },
            ct: ct,
            acquireLocksAndCommit: () =>
            {
                bool prepEntered = false;
                bool gateEntered = false;
                try
                {
                    while (!prepEntered)
                    {
                        if (!IsSwitchStillValid(version, ticket, ct))
                            return false;
                        prepEntered = _nativeAudioPrepGate.Wait(50);
                    }

                    if (!AcquireRouteGateWhileValid(version, ticket, ct))
                        return false;
                    gateEntered = true;

                    if (!CanHotSwitchExternalAudio(_disposed, _fileLoaded, _currentSource, _player.Status, _player.Video.IsOpened, newSource.AudioUrl))
                        return false;

                    PlaybackMediaSource? prevSource;
                    lock (_gate) prevSource = _currentSource;
                    Volatile.Write(ref _nativeAudioOwnerSwitchVersion, ticket.Version);
                    int prevChannels = _player.Audio.Channels;
                    int prevSampleRate = _player.Audio.SampleRate;
                    var extAudio = BuildExternalAudioStream(newSource, options);
                    var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                    if (!audioArgs.Success)
                    {
                        lock (_gate) _optionFailures.Add("HotSwitchAudio: " + (audioArgs.Error ?? "打开音轨失败"));
                        SafeLog("[audio-route] 热切换外挂音轨打开失败: " + audioArgs.Error);
                        if (!_player.Audio.IsOpenedRealtime && prevSource is { HasSeparateAudio: true })
                        {
                            try
                            {
                                var rollbackAudio = BuildExternalAudioStream(prevSource, options);
                                _player.Open(rollbackAudio, resync: true, defaultAudio: true);
                                _player.EnsureNativeAudioStarted();
                            }
                            catch { }
                        }
                        return false;
                    }

                    if (forceAudioEngineRebuild)
                        _player.Audio.ForceFullRebuildFromDecoder();

                    bool initLatchCleared = false;
                    if (_player.Status == Status.Playing)
                    {
                        long waitDeadlineMs = Environment.TickCount64 + 400L;
                        while (IsSwitchStillValid(version, ticket, ct) && Environment.TickCount64 < waitDeadlineMs)
                        {
                            if (!_player.Audio.IsDeviceReady)
                            {
                                if (!initLatchCleared && _player.Audio.HasFailedInitialization)
                                {
                                    initLatchCleared = true;
                                    _player.Audio.ClearInitializationFailureLatch();
                                }
                                _player.Audio.EnsureInitializedFromDecoder();
                            }
                            if (!_player.AudioDecoder.Frames.IsEmpty && _player.Audio.IsDeviceReady)
                                break;
                            Thread.Sleep(25);
                        }
                    }

                    _player.Audio.EnsureInitializedFromDecoder();
                    long liveTicks = Math.Max(0, _player.CurTime);
                    TrimStaleAudioFramesBeforeCommit(liveTicks, maxLagTicks: 2_000L * 10_000);
                    int curChannels = _player.Audio.Channels;
                    int curSampleRate = _player.Audio.SampleRate;
                    if (!_player.Audio.IsDeviceReady || _player.AudioDecoder.Frames.IsEmpty || curChannels != prevChannels || curSampleRate != prevSampleRate)
                    {
                        SafeLog(
                            $"[audio-route] 路由 A 切轨音频状态: opened={_player.Audio.IsOpenedRealtime} " +
                            $"ready={_player.Audio.IsDeviceReady} channels={curChannels} sampleRate={curSampleRate} " +
                            $"demuxer={_player.AudioDemuxer.Status} decoder={_player.AudioDecoder.Status} " +
                            $"frames={_player.AudioDecoder.Frames.Count} sampleFmt={_player.AudioDecoder.SampleFormat} " +
                            $"critErr={_player.Audio.HasCriticalError} queued={_player.Audio.BuffersQueued} played={_player.Audio.SamplesPlayed} " +
                            $"lastInitErr={_player.Audio.LastInitializationError ?? "none"}");
                    }
                    var nativeTrackIds = CollectNativeAudioTrackIds();

                    double commitVolume;
                    bool commitMute;
                    double commitSpeed;
                    lock (_gate)
                    {
                        _activeRouteKind = AudioRouteKind.NativeXAudio2;
                        _currentSource = newSource;
                        _currentRouteRequest = routeRequest;
                        _externalAudioTrackDisabled = false;
                        _audioTrackIds = nativeTrackIds;
                        commitVolume = _volume;
                        commitMute = _mute;
                        commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                    }

                    if (Math.Abs((_player.Speed > 0 ? _player.Speed : 1.0) - commitSpeed) > 0.001)
                        _player.Speed = commitSpeed;
                    _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                    _player.Audio.Mute = commitMute;
                    _player.EnsureNativeAudioStarted();
                    if (ShouldRecoverNativeAudioAfterCommit(
                            _player.Audio.IsDeviceReady,
                            _player.AudioDecoder.Frames.IsEmpty,
                            _player.Status,
                            _seekCoordinator.UserPaused))
                    {
                        SchedulePostCommitRouteARecovery(version, ticket.Version);
                    }
                    RefreshAudioTrackIds();

                    var (routeName, badge) = ResolveAudioRouteState(AudioRouteKind.NativeXAudio2, decision);
                    SetAudioRouteState(routeName, badge);
                    if (_probePauseTracker.TryConsumeForResume(version, _seekCoordinator.UserPaused, _player.Status))
                        _player.Play();
                    SafeLog($"[audio-route] 已无感热切换音轨至路由 A ({routeName}): track={audioTrackId} cur={ReadLivePlaybackSeconds():0.###}s");
                    return true;
                }
                finally
                {
                    if (gateEntered)
                        ReleaseRouteGate();
                    if (prepEntered)
                        _nativeAudioPrepGate.Release();
                }
            });
    }

    internal static void FinalizeProbeFallbackWinRtCommit(
        bool shouldResumePlayback,
        Action pauseWinRt,
        Action applyAudioSettings,
        Action clearProbePauseTracker,
        Action enableResumeExternalOnBufferingComplete,
        Action playPlayer)
    {
        pauseWinRt();
        applyAudioSettings();
        if (shouldResumePlayback)
        {
            clearProbePauseTracker();
            enableResumeExternalOnBufferingComplete();
            playPlayer();
        }
    }

    private bool SwitchExternalAudioWithPassthroughProbe(
        PlaybackMediaSource newSource,
        PlaybackLoadOptions options,
        AudioRouteRequest routeRequest,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct,
        bool wasPlaying,
        double curSec,
        double effRate)
    {
        // Phase A: 短持 _nativeAudioPrepGate -> _routeLifecycle 完成原始流探测与 WASAPI 协商，避免在锁内阻塞 WinRT 预热
        if (!AcquireNativePrepAndRouteGateWhile(() => IsSwitchStillValid(version, ticket, ct)))
            return false;

        PlaybackMediaSource? prevSource;
        PlaybackLoadOptions? prevOptions;
        AudioRouteRequest? prevRouteRequest;
        AudioRouteKind prevRouteKind;
        string prevAudioRouteName;
        string? prevAudioRouteBadge;
        bool flyleafAudioOpened = false;
        AudioRouteDecision decision;
        bool needsRouteBFallback = false;
        bool needsRouteAFallback = false;
        bool cancelledForRollback = false;

        try
        {
            lock (_gate)
            {
                prevSource = _currentSource;
                prevOptions = _currentOptions;
                prevRouteRequest = _currentRouteRequest;
                prevRouteKind = _activeRouteKind;
                prevAudioRouteName = _activeAudioRoute;
                prevAudioRouteBadge = _audioRouteBadge;
            }

            if (wasPlaying)
            {
                _probePauseTracker.MarkPausedForProbe(version);
                _player.Pause();
            }
            StopExternalBackend(stopPlayerFirst: false);

            if (!IsSwitchStillValid(version, ticket, ct))
            {
                cancelledForRollback = CanRollbackCancelledSwitch(version, ticket.Version);
                needsRouteAFallback = cancelledForRollback;
                decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (已回退)", "音轨切换已取消，已恢复原生播放");
            }
            else
            {
                var extAudio = BuildExternalAudioStream(newSource, options);
                var audioArgs = _player.Open(extAudio, resync: true, defaultAudio: true);
                flyleafAudioOpened = audioArgs.Success;
                if (flyleafAudioOpened)
                {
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
                    if (ok && IsSwitchStillValid(version, ticket, ct) && TryCommitExternalBackend(
                        wasapi,
                        AudioRouteKind.WasapiExclusivePassthrough,
                        version,
                        msg => OnExternalBackendFaulted(wasapi, version, msg),
                        attachRawTap: true,
                        requireNormalSpeed: true,
                        out _))
                    {
                        double commitVolume;
                        bool commitMute;
                        lock (_gate)
                        {
                            _currentSource = newSource;
                            _currentRouteRequest = routeRequest;
                            _externalAudioTrackDisabled = false;
                            commitVolume = _volume;
                            commitMute = _mute;
                        }
                        _player.Speed = 1.0;
                        _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                        _player.Audio.Mute = commitMute;
                        wasapi.Pause();
                        wasapi.SetVolume(commitVolume);
                        wasapi.SetMute(commitMute);
                        wasapi.SetPlaybackRate(1.0);
                        if (curSec > 0) wasapi.Seek(curSec);
                        RefreshAudioTrackIds();
                        var (extRouteName, extBadge) = ResolveAudioRouteState(AudioRouteKind.WasapiExclusivePassthrough, decision);
                        SetAudioRouteState(extRouteName, extBadge);
                        SafeLog($"[audio-route] 已热切换音轨至 {extRouteName}: track={newSource.AudioTrackId} cur={curSec:0.###}s");
                        if (wasPlaying && !_seekCoordinator.UserPaused && CanRollbackCancelledSwitch(version, ticket.Version))
                        {
                            _probePauseTracker.Clear();
                            _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                            _player.Play();
                        }
                        return true;
                    }

                    wasapi.Dispose();
                    if (!IsSwitchStillValid(version, ticket, ct))
                    {
                        cancelledForRollback = CanRollbackCancelledSwitch(version, ticket.Version);
                        needsRouteAFallback = cancelledForRollback;
                        decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (已回退)", "WASAPI 切换已取消，已恢复原生播放");
                    }
                    else
                    {
                        SafeLog("[audio-route] WASAPI 独占直通热切换失败或倍速已变更，尝试降级至路由 B/A");
                        routeRequest = routeRequest with { PassthroughEnabled = false, PlaybackRate = ReadDesiredSpeed(null) };
                        decision = _audioRouter.Decide(routeRequest);
                    }
                }

                if (!needsRouteAFallback)
                {
                    if (decision.Route == AudioRouteKind.WinRtDolbyAtmos)
                        needsRouteBFallback = true;
                    else
                        needsRouteAFallback = true;
                }
            }
        }
        finally
        {
            ReleaseRouteGate();
            _nativeAudioPrepGate.Release();
        }

        // Phase B: 在 _routeLifecycle 锁外执行可能耗时数秒的 WinRT 探测/打开/静音预热
        if (needsRouteBFallback)
        {
            var winrt = PrepareWinRtBackendForHotSwitch(routeRequest, curSec, ReadDesiredSpeed(null), wasPlaying, version, ticket, ct);
            if (winrt != null && IsSwitchStillValid(version, ticket, ct))
            {
                if (AcquireNativePrepAndRouteGateWhile(() => IsSwitchStillValid(version, ticket, ct)))
                {
                    try
                    {
                        Interlocked.Exchange(ref _audioSwitchCommitInFlight, 1);
                        if (TryCommitExternalBackend(
                            winrt,
                            AudioRouteKind.WinRtDolbyAtmos,
                            version,
                            msg => OnExternalBackendFaulted(winrt, version, msg),
                            attachRawTap: false,
                            requireNormalSpeed: false,
                            out _))
                        {
                            _player.DisableAudioForExternalClock();
                            double commitVolume;
                            bool commitMute;
                            double commitSpeed;
                            lock (_gate)
                            {
                                _currentSource = newSource;
                                _currentRouteRequest = routeRequest;
                                _externalAudioTrackDisabled = false;
                                commitVolume = _volume;
                                commitMute = _mute;
                                commitSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
                            }
                            var (extRouteName, extBadge) = ResolveAudioRouteState(AudioRouteKind.WinRtDolbyAtmos, decision);
                            FinalizeProbeFallbackWinRtCommit(
                                shouldResumePlayback: wasPlaying && !_seekCoordinator.UserPaused && CanRollbackCancelledSwitch(version, ticket.Version),
                                pauseWinRt: () => winrt.Pause(),
                                applyAudioSettings: () =>
                                {
                                    winrt.SetVolume(commitVolume);
                                    winrt.SetMute(commitMute);
                                    winrt.SetPlaybackRate(commitSpeed);
                                    _player.Speed = commitSpeed;
                                    _player.Audio.Volume = (int)Math.Clamp(Math.Round(commitVolume), 0, 100);
                                    _player.Audio.Mute = commitMute;
                                    RefreshAudioTrackIds();
                                    SetAudioRouteState(extRouteName, extBadge);
                                },
                                clearProbePauseTracker: () => _probePauseTracker.Clear(),
                                enableResumeExternalOnBufferingComplete: () => _seekCoordinator.SetResumeExternalOnBufferingComplete(true),
                                playPlayer: () => _player.Play());
                            return true;
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _audioSwitchCommitInFlight, 0);
                        ReleaseRouteGate();
                        _nativeAudioPrepGate.Release();
                    }
                }
            }

            winrt?.Dispose();
            if (!IsSwitchStillValid(version, ticket, ct))
            {
                if (!CanRollbackCancelledSwitch(version, ticket.Version))
                    return false;
                cancelledForRollback = true;
                decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (已回退)", "WinRT 切换已取消，已恢复原生播放");
            }
            else
            {
                decision = new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT Dolby Atmos 启动未通过，已自动回退至原生解码");
            }
            needsRouteAFallback = true;
        }

        if (!needsRouteAFallback)
            return false;

        // Phase C: 探测失败或 callerToken 取消（同 loadVersion 且未被更新切换抢占）时安全回退/回滚至 Route A 并恢复 wasPlaying
        if (!AcquireNativePrepAndRouteGateWhile(() => CanRollbackCancelledSwitch(version, ticket.Version)))
            return false;

        bool emitRestoreError = false;
        string? restoreErrorDetail = null;
        try
        {
            var restoreSource = cancelledForRollback && prevSource != null ? prevSource : newSource;
            var restoreOptions = cancelledForRollback && prevOptions != null ? prevOptions : options;
            var restoreRouteRequest = cancelledForRollback ? prevRouteRequest : routeRequest;
            bool openedRestore = !cancelledForRollback && flyleafAudioOpened && _player.Audio.IsOpened;
            _player.Audio.Enabled = true;

            if (!openedRestore && restoreSource.HasSeparateAudio)
            {
                var retryArgs = _player.Open(BuildExternalAudioStream(restoreSource, restoreOptions), resync: true, defaultAudio: true);
                openedRestore = retryArgs.Success;
                if (!openedRestore && !cancelledForRollback && prevSource is { HasSeparateAudio: true } && prevOptions != null)
                {
                    SafeLog("[audio-route] 热切换回退 Route A 打开新音轨失败，尝试回滚原音轨: " + retryArgs.Error);
                    var rollbackArgs = _player.Open(BuildExternalAudioStream(prevSource, prevOptions), resync: true, defaultAudio: true);
                    if (rollbackArgs.Success)
                    {
                        restoreSource = prevSource;
                        restoreRouteRequest = prevRouteRequest;
                        openedRestore = true;
                        cancelledForRollback = true;
                    }
                }
            }

            double finalVolume;
            bool finalMute;
            double finalSpeed;
            lock (_gate)
            {
                _activeRouteKind = AudioRouteKind.NativeXAudio2;
                if (openedRestore)
                {
                    _currentSource = restoreSource;
                    _currentRouteRequest = restoreRouteRequest;
                }
                _externalAudioTrackDisabled = false;
                finalVolume = _volume;
                finalMute = _mute;
                finalSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
            }
            _player.Speed = finalSpeed;
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(finalVolume), 0, 100);
            _player.Audio.Mute = finalMute;
            RefreshAudioTrackIds();
            if (cancelledForRollback && prevRouteKind == AudioRouteKind.NativeXAudio2)
                SetAudioRouteState(prevAudioRouteName, prevAudioRouteBadge);
            else
            {
                var (routeName, badge) = ResolveAudioRouteState(AudioRouteKind.NativeXAudio2, decision);
                SetAudioRouteState(routeName, badge);
            }

            var restoreOutcome = ResolveProbePhaseCRestoreOutcome(
                openedRestore,
                wasPlaying,
                _seekCoordinator.UserPaused,
                CanRollbackCancelledSwitch(version, ticket.Version));
            if (restoreOutcome == ProbePhaseCRestoreOutcome.ResumePlayback)
            {
                _probePauseTracker.Clear();
                _player.Play();
            }
            else if (restoreOutcome == ProbePhaseCRestoreOutcome.EmitError)
            {
                _probePauseTracker.Clear();
                emitRestoreError = true;
                restoreErrorDetail = "直通探测回退与原音轨回滚均失败";
                lock (_gate)
                {
                    _fileEnded = true;
                    _buffering = false;
                    _endReason = PlaybackEndReason.Error;
                    _endError = -1;
                    _lastError = restoreErrorDetail;
                }
                SafeLog("[audio-route] " + restoreErrorDetail + "，不无音轨恢复播放，触发错误回调交由自愈链处理");
            }

            return !cancelledForRollback && openedRestore;
        }
        finally
        {
            ReleaseRouteGate();
            _nativeAudioPrepGate.Release();
            if (emitRestoreError && !_disposed && version == Volatile.Read(ref _loadVersion))
            {
                var info = new PlaybackEndInfo(
                    PlaybackEndReason.Error,
                    -1,
                    PlaybackEndReasonText.Describe(PlaybackEndReason.Error),
                    restoreErrorDetail);
                SafeInvoke(() => EndFile?.Invoke(info));
                EmitSnapshot();
            }
        }
    }

    private WinRtDolbyAudioBackend? PrepareWinRtBackendForHotSwitch(
        AudioRouteRequest routeRequest,
        double warmTargetSec,
        double rate,
        bool warmPlay,
        int version,
        AudioHotSwitchCoordinator.SwitchTicket ticket,
        CancellationToken ct)
    {
        var winrt = new WinRtDolbyAudioBackend(msg => SafeLog("[audio-route] " + msg));
        // 初始全程强制静音并置音量为 0，避免后台预热期间任何漏音
        winrt.SetMute(true);
        winrt.SetVolume(0);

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

        if (!ok || !IsSwitchStillValid(version, ticket, ct))
        {
            winrt.Dispose();
            return null;
        }

        if (!warmPlay)
        {
            winrt.Pause();
            winrt.SetPlaybackRate(rate);
            if (warmTargetSec > 0.05)
            {
                bool preSeekReady = winrt.SeekAndWaitReadyAsync(warmTargetSec, TimeSpan.FromMilliseconds(2500), ct).GetAwaiter().GetResult();
                if (!preSeekReady)
                    SafeLog($"[audio-route] WinRT 暂停态预缓冲 Seek 未就绪或超时(target={warmTargetSec:0.###}s, seekInFlight={winrt.IsSeekInFlight})");
            }
            if (!IsSwitchStillValid(version, ticket, ct))
            {
                winrt.Dispose();
                return null;
            }
            return winrt;
        }

        var liveTarget = ReadLivePlaybackSeconds();
        if (liveTarget <= 0.05)
            liveTarget = warmTargetSec;

        var ready = winrt.WarmPlayAndWaitReadyAsync(liveTarget, rate, TimeSpan.FromMilliseconds(3500), ct)
            .GetAwaiter().GetResult();
        if (!IsSwitchStillValid(version, ticket, ct))
        {
            winrt.Dispose();
            return null;
        }

        if (!ready)
        {
            SafeLog($"[audio-route] WinRT 后台静音预热超时或未就绪(target={liveTarget:0.###}s)，安全释放新后端并保持当前播放");
            winrt.Dispose();
            return null;
        }

        // 就绪后若与当前视频实时位置偏差超过 120ms，仍在静音态下微调对齐
        var aligned = winrt.AlignToLivePositionAsync(ReadLivePlaybackSeconds, 0.12, TimeSpan.FromMilliseconds(1200), ct)
            .GetAwaiter().GetResult();
        if (!IsSwitchStillValid(version, ticket, ct))
        {
            winrt.Dispose();
            return null;
        }

        if (!aligned)
            SafeLog($"[audio-route] WinRT 静音预热对齐未完全收敛(live={ReadLivePlaybackSeconds():0.###}s, winrt={winrt.ReadCurrentPositionTicks() / 10_000_000.0:0.###}s)，继续原子切换");

        return winrt;
    }

    internal static readonly TimeSpan StopNativeAudioPrepDrainTimeout = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan StopRouteGateWaitTimeout = TimeSpan.FromMilliseconds(2_000);

    internal enum ProbePhaseCRestoreOutcome
    {
        KeepPaused,
        ResumePlayback,
        EmitError,
    }

    internal static ProbePhaseCRestoreOutcome ResolveProbePhaseCRestoreOutcome(
        bool openedRestore,
        bool wasPlaying,
        bool userPaused,
        bool canRollbackStillValid)
    {
        if (!openedRestore)
            return canRollbackStillValid ? ProbePhaseCRestoreOutcome.EmitError : ProbePhaseCRestoreOutcome.KeepPaused;
        return wasPlaying && !userPaused && canRollbackStillValid
            ? ProbePhaseCRestoreOutcome.ResumePlayback
            : ProbePhaseCRestoreOutcome.KeepPaused;
    }

    internal static bool ShouldCommitRouteBHotDowngrade(
        bool startSucceeded,
        bool needsColdPrime,
        bool primeSucceeded)
        => startSucceeded && (!needsColdPrime || primeSucceeded);

    public Task<bool> SoftResetAudioAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);

        var version = Volatile.Read(ref _loadVersion);
        return Task.Run(() => SoftResetAudioCoreAsync(version, cancellationToken));
    }

    private async Task<bool> SoftResetAudioCoreAsync(int version, CancellationToken cancellationToken)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _loadVersion))
            return false;
        if (Volatile.Read(ref _hotDowngradeInProgress) != 0 || Volatile.Read(ref _audioSwitchCommitInFlight) != 0)
            return false;

        bool prepEntered = false;
        bool gateEntered = false;
        try
        {
            long deadlineMs = Environment.TickCount64 + 1_500L;
            while (!prepEntered)
            {
                if (_disposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _loadVersion))
                    return false;
                if (Environment.TickCount64 >= deadlineMs)
                    return false;
                prepEntered = _nativeAudioPrepGate.Wait(50);
            }
            while (!gateEntered)
            {
                if (_disposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _loadVersion))
                    return false;
                if (Environment.TickCount64 >= deadlineMs)
                    return false;
                gateEntered = _routeLifecycle.WaitForGate(50);
            }

            if (_disposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _loadVersion))
                return false;

            var activeLoadCt = ReadActiveLoadToken();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activeLoadCt);
            if (linkedCts.IsCancellationRequested)
                return false;

            AudioRouteKind routeKind;
            IAudioSinkBackend? extBackend;
            Action<string>? oldFaultHandler;
            PlaybackMediaSource? source;
            PlaybackLoadOptions? options;
            AudioRouteRequest? routeRequest;
            bool fileLoaded;
            double vol;
            bool mute;
            double desiredSpeed;
            lock (_gate)
            {
                routeKind = _activeRouteKind;
                extBackend = _externalBackend;
                oldFaultHandler = _externalFaultHandler;
                source = _currentSource;
                options = _currentOptions;
                routeRequest = _currentRouteRequest;
                fileLoaded = _fileLoaded;
                vol = _volume;
                mute = _mute;
                desiredSpeed = double.IsFinite(_desiredSpeed) && _desiredSpeed > 0 ? _desiredSpeed : 1.0;
            }

            if (!fileLoaded || _player.Status is Status.Stopped or Status.Opening or Status.Failed or Status.Ended)
                return false;

            // Route B: 保留 WinRT 会话并重同步到实时位置，不拆毁外部时钟
            if (routeKind == AudioRouteKind.WinRtDolbyAtmos && extBackend is WinRtDolbyAudioBackend winrt)
            {
                lock (_gate) _externalAudioTrackDisabled = false;
                winrt.SetPlaybackRate(desiredSpeed);
                winrt.SetVolume(vol);
                winrt.SetMute(mute);
                if (!_seekCoordinator.UserPaused && _player.Status == Status.Playing)
                {
                    bool aligned = await winrt.AlignToLivePositionAsync(
                        ReadLivePlaybackSeconds,
                        0.15,
                        TimeSpan.FromMilliseconds(1500),
                        linkedCts.Token).ConfigureAwait(false);
                    if (linkedCts.IsCancellationRequested || _disposed || version != Volatile.Read(ref _loadVersion))
                        return false;
                    if (!aligned && ReferenceEquals(Volatile.Read(ref _externalBackend), winrt) && !_seekCoordinator.UserPaused)
                    {
                        if (!winrt.RecoverStalledPlay(1, ReadLivePlaybackSeconds()))
                            winrt.Play();
                    }
                }
                EmitSnapshot();
                return !_disposed && ReferenceEquals(Volatile.Read(ref _externalBackend), winrt)
                       && (winrt.IsPlayingState || winrt.DesiredPlaying || _seekCoordinator.UserPaused);
            }

            // Route C: 保持 WASAPI 独占直通重建，绝不单向退回原生 XAudio2
            if (routeKind == AudioRouteKind.WasapiExclusivePassthrough && routeRequest != null && source != null)
            {
                bool wasPlaying = _player.Status == Status.Playing;
                if (wasPlaying)
                    try { _player.Pause(); } catch { }

                SetRawAudioPacketTap(null, null, null);
                if (oldFaultHandler != null && extBackend != null)
                    extBackend.Faulted -= oldFaultHandler;
                try { extBackend?.Stop(); } catch { }
                try { extBackend?.Dispose(); } catch { }
                lock (_gate)
                {
                    _externalBackend = null;
                    _externalFaultHandler = null;
                    _externalAudioClock = null;
                }
                _player.ExternalAudioClock = null;

                var rebuilt = new WasapiExclusiveDolbyBackend(msg => SafeLog("[audio-route] " + msg));
                Action<string> startupLog = msg => SafeLog("[audio-route] WASAPI 软重置启动提示: " + msg);
                rebuilt.Faulted += startupLog;
                bool ok = false;
                try
                {
                    ok = await rebuilt.StartAsync(routeRequest with { PlaybackRate = 1.0 }, linkedCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    rebuilt.Faulted -= startupLog;
                }

                if (ok && TryCommitExternalBackend(
                        rebuilt,
                        AudioRouteKind.WasapiExclusivePassthrough,
                        version,
                        msg => OnExternalBackendFaulted(rebuilt, version, msg),
                        attachRawTap: true,
                        requireNormalSpeed: true,
                        out _))
                {
                    try { _player.AudioDecoder.Flush(); } catch { }
                    rebuilt.SetVolume(vol);
                    rebuilt.SetMute(mute);
                    SetAudioRouteState("Dolby Passthrough (WASAPI)", "Dolby 直通 (WASAPI)");
                    if (wasPlaying && !_seekCoordinator.UserPaused)
                    {
                        _seekCoordinator.SetResumeExternalOnBufferingComplete(true);
                        _player.Play();
                    }
                    EmitSnapshot();
                    return true;
                }

                rebuilt.Dispose();
                if (!_disposed && version == Volatile.Read(ref _loadVersion))
                {
                    lock (_gate) _activeRouteKind = AudioRouteKind.NativeXAudio2;
                    SetAudioRouteState("XAudio2", "XAudio2 (降级)");
                }
                return false;
            }

            // Route A: 后台持锁重建 XAudio2 语音与引擎
            lock (_gate) _externalAudioTrackDisabled = false;
            _player.Audio.ClearInitializationFailureLatch();
            _player.Audio.Enabled = true;

            if (_player.Audio.IsOpenedRealtime)
            {
                _player.Audio.ForceFullRebuildFromDecoder();
            }
            else if (source is { HasSeparateAudio: true } && options != null)
            {
                var extAudio = BuildExternalAudioStream(source, options);
                var openRes = _player.Open(extAudio, resync: true, defaultAudio: true);
                if (!openRes.Success)
                    return false;
            }
            else if (_player.Audio.Streams is { Count: > 0 } streams)
            {
                var openRes = _player.Open(streams[0], resync: true);
                if (!openRes.Success)
                    return false;
            }
            else
            {
                return false;
            }

            _player.Audio.EnsureInitializedFromDecoder();
            _player.Audio.Volume = (int)Math.Clamp(Math.Round(vol), 0, 100);
            _player.Audio.Mute = mute;
            _player.EnsureNativeAudioStarted();
            RefreshAudioTrackIds();
            EmitSnapshot();
            return _player.Audio.IsOpenedRealtime && _player.Audio.IsDeviceReady;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SafeLog("[audio-route] 音频软重置异常: " + FormatDiagnosticError(ex));
            return false;
        }
        finally
        {
            if (gateEntered)
                ReleaseRouteGate();
            if (prepEntered)
                _nativeAudioPrepGate.Release();
        }
    }

    internal async Task<bool> TryReplayFromEofInPlaceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
            return false;

        AudioRouteKind routeKind;
        PlaybackEndReason endReason;
        bool hasExternal;
        lock (_gate)
        {
            routeKind = _activeRouteKind;
            endReason = _endReason;
            hasExternal = _externalBackend != null;
        }

        if (routeKind != AudioRouteKind.NativeXAudio2
            || hasExternal
            || _player.IsLive
            || endReason != PlaybackEndReason.Eof
            || _player.Status != Status.Ended
            || !_player.CanPlay)
        {
            return false;
        }

        var seekTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleSeekResult(object? sender, FlyleafSeekResult res)
            => seekTcs.TrySetResult(!res.Cancelled && res.Milliseconds >= 0);

        _player.SeekResultCompleted += HandleSeekResult;
        try
        {
            _seekCoordinator.ClearUserPaused();
            _player.Seek(0);
            bool seekOk = await seekTcs.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (!seekOk || _disposed || cancellationToken.IsCancellationRequested)
                return false;

            lock (_gate)
            {
                _fileEnded = false;
                _endReason = PlaybackEndReason.Unknown;
                _endError = 0;
                _lastError = null;
                _pendingPlaybackRestart = true;
            }
            _player.Play();
            EmitSnapshot();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _player.SeekResultCompleted -= HandleSeekResult;
        }
    }

    public void Stop()
    {
        var stopVersion = Interlocked.Increment(ref _loadVersion);
        _hotSwitchCoordinator.CancelActive();
        _videoHotSwitchCoordinator.CancelActive();
        _probePauseTracker.Clear();
        CancellationTokenSource? cts;
        lock (_gate) cts = _loadCts;
        try { cts?.Cancel(); } catch { }
        if (_disposed) return;

        try { if (!_player.IsDisposed) _player.CancelCurrentOperation(); } catch { }

        // 在 _routeLifecycle 锁外排空 _nativeAudioPrepGate，并限制总等锁预算远小于外层 8s PlayerStopGuard
        DrainNativeAudioPrepGate(StopNativeAudioPrepDrainTimeout, nameof(Stop));

        try
        {
            _routeLifecycle.StopWithGate(
                stopVersion,
                StopRouteGateWaitTimeout,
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
        Interlocked.Exchange(ref _videoSeekInFlight, 1);
        _externalPausedRecoveryTracker.Reset();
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

        var snapshotLoadVersion = Volatile.Read(ref _loadVersion);
        var snapshotBackend = Volatile.Read(ref _externalBackend);
        var status = _player.Status;
        if (status == Status.Opening || snapshotLoadVersion != Volatile.Read(ref _activeMediaLoadVersion))
            return;

        // Flyleaf 暂停时 PlayThread 正常退出也会触发 PlaybackStopped，不能误报为播放结束
        if (e.Success && string.IsNullOrEmpty(e.Error) && status == Status.Paused)
        {
            Interlocked.Exchange(ref _videoSeekInFlight, 0);
            Interlocked.Exchange(ref _awaitingFirstVideoFrame, 0);
            lock (_gate) _buffering = false;
            EmitSnapshot();
            return;
        }

        Interlocked.Exchange(ref _videoSeekInFlight, 0);
        Interlocked.Exchange(ref _awaitingFirstVideoFrame, 0);

        PlaybackEndReason reason;
        if (!e.Success || !string.IsNullOrEmpty(e.Error))
            reason = PlaybackEndReason.Error;
        else if (status == Status.Ended)
            reason = PlaybackEndReason.Eof;
        else
            reason = PlaybackEndReason.Stop;

        if (reason is PlaybackEndReason.Eof or PlaybackEndReason.Error && snapshotBackend != null)
        {
            // 在 _routeLifecycle 下二次校验 loadVersion 与后端实例引用，防止误杀热切换刚提交的新外部后端
            if (_routeLifecycle.WaitForGate(500))
            {
                try
                {
                    IAudioSinkBackend? currentBackend;
                    lock (_gate) currentBackend = _externalBackend;
                    bool playerStillStopped = _player.Status is not (Status.Playing or Status.Opening or Status.Paused);
                    if (playerStillStopped && ShouldStopExternalBackendOnStopped(
                            reason,
                            snapshotLoadVersion,
                            Volatile.Read(ref _loadVersion),
                            snapshotBackend,
                            currentBackend,
                            Volatile.Read(ref _audioSwitchCommitInFlight) != 0,
                            _disposed))
                    {
                        StopExternalBackend(stopPlayerFirst: false);
                    }
                }
                finally
                {
                    ReleaseRouteGate();
                }
            }
            else
            {
                SafeLog("[audio-route] OnPlaybackStopped 等锁超时，跳过外部后端停止以避免误杀热切换新实例");
            }
        }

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
        _externalPausedRecoveryTracker.Reset();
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
        long controlGen;
        lock (_gate) controlGen = Volatile.Read(ref _externalControlGen);
        bool isPlaying = _player.Status == Status.Playing;
        long videoMs = _player.CurTime >= 0 ? _player.CurTime / 10_000L : -1;
        var (shouldResumeExternal, isStaleSeekCompletion) = _seekCoordinator.OnBufferingCompleted(
            e.Success,
            isPlaying,
            hasQueuedSeeks: _player.HasPendingSeeks,
            videoPositionMs: videoMs);

        if (!isStaleSeekCompletion || !e.Success)
        {
            Interlocked.Exchange(ref _videoSeekInFlight, 0);
            Interlocked.Exchange(ref _awaitingFirstVideoFrame, 0);
            _externalPausedRecoveryTracker.Reset();
        }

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
                {
                    EnqueueExternalControl(() =>
                    {
                        if (_disposed
                            || controlGen != Volatile.Read(ref _externalControlGen)
                            || !ReferenceEquals(Volatile.Read(ref _externalBackend), ext)
                            || _seekCoordinator.UserPaused)
                            return;
                        AlignExternalAudioAndPlay(ext);
                    });
                }
            }
            if (emitRestart)
                EmitPlaybackRestartAfterFirstFrame(_player.Video.FramesPresented, Volatile.Read(ref _loadVersion));
        }
        EmitSnapshot();
    }

    internal static bool ShouldDeferExternalRecovery(
        bool playerIsPlaying,
        bool userPaused,
        bool playerIsBuffering,
        bool playerHasPendingSeeks,
        bool coldWakeInFlight,
        bool hasPendingSeekStart,
        bool videoSeekInFlight,
        bool awaitingFirstVideoFrame)
        => !playerIsPlaying
           || userPaused
           || playerIsBuffering
           || playerHasPendingSeeks
           || coldWakeInFlight
           || hasPendingSeekStart
           || videoSeekInFlight
           || awaitingFirstVideoFrame;

    private void MaybeRecoverPausedExternalBackend()
    {
        if (_disposed || Volatile.Read(ref _audioSwitchCommitInFlight) != 0)
            return;
        if (Volatile.Read(ref _externalBackend) is not WinRtDolbyAudioBackend winrt)
        {
            _externalPausedRecoveryTracker.Reset();
            return;
        }

        bool eligible = !ShouldDeferExternalRecovery(
            _player.Status == Status.Playing,
            _seekCoordinator.UserPaused,
            _player.IsBuffering,
            _player.HasPendingSeeks,
            winrt.IsColdWakeInFlight,
            _seekCoordinator.HasPendingSeekStart,
            Volatile.Read(ref _videoSeekInFlight) != 0,
            Volatile.Read(ref _awaitingFirstVideoFrame) != 0);
        bool bufferingFlag;
        lock (_gate) bufferingFlag = _buffering;

        long nowMs = Environment.TickCount64;
        var decision = _externalPausedRecoveryTracker.Evaluate(
            nowMs,
            eligible,
            winrt.IsSeekInFlight,
            winrt.IsPausedOrStalled,
            winrt.IsPlayingState,
            bufferingFlag,
            winrt.DesiredPlaying);

        if (decision.LogExhausted)
            SafeLog($"[audio-route] 外置 WinRT 静默停滞兜底唤醒已达上限({ExternalPausedRecoveryTracker.MaxStalledPlayRecoveries}), posMs={winrt.ReadCurrentPositionTicks() / 10_000L}, desiredPlaying={winrt.DesiredPlaying}");

        if (decision.Action == ExternalPausedRecoveryAction.None)
            return;

        if (Interlocked.CompareExchange(ref _externalResumeRecoverInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed
                    || Volatile.Read(ref _audioSwitchCommitInFlight) != 0
                    || ShouldDeferExternalRecovery(
                        _player.Status == Status.Playing,
                        _seekCoordinator.UserPaused,
                        _player.IsBuffering,
                        _player.HasPendingSeeks,
                        winrt.IsColdWakeInFlight,
                        _seekCoordinator.HasPendingSeekStart,
                        Volatile.Read(ref _videoSeekInFlight) != 0,
                        Volatile.Read(ref _awaitingFirstVideoFrame) != 0))
                    return;

                if (!ReferenceEquals(Volatile.Read(ref _externalBackend), winrt)
                    || winrt.IsSeekInFlight
                    || !winrt.IsPausedOrStalled)
                    return;

                if (decision.Action == ExternalPausedRecoveryAction.RecoverStalledPlay)
                {
                    double fallbackSec = ReadLivePlaybackSeconds();
                    SafeLog($"[audio-route] 兜底唤醒静默停滞的 WinRT 播放(attempt={decision.Attempt}/{ExternalPausedRecoveryTracker.MaxStalledPlayRecoveries}, desiredPlaying={winrt.DesiredPlaying}, hasEnteredPlaying={winrt.HasEnteredPlaying}, curSec={fallbackSec:0.###}s)");
                    winrt.RecoverStalledPlay(decision.Attempt, fallbackSec);
                    EmitSnapshot();
                    return;
                }

                bool clearedBuffering = false;
                lock (_gate)
                {
                    if (_buffering)
                    {
                        _buffering = false;
                        clearedBuffering = true;
                    }
                }
                if (clearedBuffering)
                    _seekCoordinator.TryClearStuckPendingSeek();

                SafeLog($"[audio-route] 兜底恢复外置 WinRT 播放(stuckBuffering={clearedBuffering}, desiredPlaying={winrt.DesiredPlaying})");
                await AlignExternalAudioAndPlayAsync(winrt).ConfigureAwait(false);
                EmitSnapshot();
            }
            catch (Exception ex)
            {
                SafeLog("[audio-route] 兜底恢复外置 WinRT 异常: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _externalResumeRecoverInFlight, 0);
            }
        });
    }

    private void AlignExternalAudioAndPlay(IAudioSinkBackend ext)
    {
        if (ext is WinRtDolbyAudioBackend winrt)
        {
            if (winrt.IsColdWakeInFlight)
                return;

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
                if (!winrt.HasEnteredPlaying && videoSeconds > 0.05)
                {
                    if (Interlocked.CompareExchange(ref _externalResumeRecoverInFlight, 1, 0) != 0)
                        return;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await AlignExternalAudioAndPlayAsync(winrt).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            SafeLog("[audio-route] WinRT 冷启动对齐唤醒异常: " + ex.Message);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _externalResumeRecoverInFlight, 0);
                        }
                    });
                    return;
                }
                SafeLog($"[audio-route] 缓冲完成音画偏差对齐: videoMs={videoTicks / 10_000L}, audioMs={audioTicks / 10_000L}, diffMs={diffMs}");
                try { winrt.Seek(videoSeconds); } catch { }
            }
        }
        else if (ext is WasapiExclusiveDolbyBackend wasapi && !_player.IsLive)
        {
            long videoTicks = _player.CurTime;
            if (videoTicks >= 0 && wasapi.ReanchorClockIfUnanchored(videoTicks / 10_000_000.0))
                SafeLog($"[audio-route] 路由 C 缓冲完成按视频关键帧重锚未锁定 WASAPI 时钟: videoMs={videoTicks / 10_000L}");
        }
        try { ext.Play(); } catch { }
    }

    private async Task AlignExternalAudioAndPlayAsync(IAudioSinkBackend ext)
    {
        if (ext is WinRtDolbyAudioBackend winrt)
        {
            if (winrt.IsColdWakeInFlight)
                return;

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
                if (!winrt.HasEnteredPlaying && videoSeconds > 0.05)
                {
                    var loadVersion = Volatile.Read(ref _loadVersion);
                    var loadCt = ReadActiveLoadToken();
                    double effRate = ReadDesiredSpeed(null);
                    await winrt.StartColdAtTargetAsync(
                        videoSeconds,
                        effRate,
                        readVolume: () => { lock (_gate) return _volume; },
                        readMute: () => { lock (_gate) return _mute || _externalAudioTrackDisabled; },
                        shouldStillPlay: () => !_disposed
                            && loadVersion == Volatile.Read(ref _loadVersion)
                            && ReferenceEquals(Volatile.Read(ref _externalBackend), winrt)
                            && !_seekCoordinator.UserPaused
                            && _player.Status == Status.Playing,
                        timeout: TimeSpan.FromMilliseconds(2000),
                        cancellationToken: loadCt).ConfigureAwait(false);
                    return;
                }
                try { winrt.Seek(videoSeconds); } catch { }
            }
        }
        else if (ext is WasapiExclusiveDolbyBackend wasapi && !_player.IsLive)
        {
            long videoTicks = _player.CurTime;
            if (videoTicks >= 0 && wasapi.ReanchorClockIfUnanchored(videoTicks / 10_000_000.0))
                SafeLog($"[audio-route] 路由 C 缓冲完成按视频关键帧重锚未锁定 WASAPI 时钟: videoMs={videoTicks / 10_000L}");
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
            UpdateExternalStallWatchdog();
            MaybeRecoverPausedExternalBackend();
            EmitSnapshot();
        }
        else if (e.PropertyName is nameof(Player.CurTime) or nameof(Player.Duration) or nameof(Player.Speed))
        {
            if (e.PropertyName is nameof(Player.CurTime))
                MaybeRecoverPausedExternalBackend();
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

    private int[] CollectNativeAudioTrackIds()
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
        if (ids.Count == 0 && _player.Audio.IsOpenedRealtime && _player.Audio.StreamIndexRealtime >= 0)
            ids.Add(_player.Audio.StreamIndexRealtime);
        return ids.ToArray();
    }

    private void RefreshAudioTrackIds()
    {
        try
        {
            var ids = CollectNativeAudioTrackIds();
            lock (_gate) _audioTrackIds = ids;
        }
        catch { }
    }

    private PlaybackSnapshot BuildSnapshotLocked()
    {
        var curTicks = _player.CurTime;
        var durTicks = _player.Duration;
        var status = _player.Status;
        var audioOpened = _player.Audio.IsOpenedRealtime;
        var streamIndex = _player.Audio.StreamIndexRealtime;
        var externalActive = _externalAudioClock is { IsActive: true }
            || (_activeRouteKind == AudioRouteKind.WinRtDolbyAtmos && _externalBackend != null);
        var effectiveNativeIds = ResolveEffectiveNativeTrackIds(_audioTrackIds, externalActive, audioOpened, streamIndex);
        var (effectiveAudioTrackIds, audioTrackId) = ResolveSnapshotAudioTracks(
            externalActive,
            effectiveNativeIds,
            _player.Audio.Enabled,
            streamIndex,
            _externalAudioTrackDisabled);

        bool superResActive = false;
        bool trueHdrActive = false;
        try
        {
            superResActive = _player.Renderer?.SuperResolution ?? false;
            trueHdrActive = _player.Renderer?.TrueHDR ?? false;
        }
        catch { }

        bool externalAudioAligning = false;
        if (_activeRouteKind == AudioRouteKind.WinRtDolbyAtmos
            && _externalBackend is WinRtDolbyAudioBackend winrtAlign
            && status == Status.Playing
            && !_seekCoordinator.UserPaused)
        {
            externalAudioAligning = winrtAlign.IsSeekInFlight
                || winrtAlign.IsColdWakeInFlight
                || winrtAlign.IsBufferingState
                || Volatile.Read(ref _externalResumeRecoverInFlight) != 0
                || Volatile.Read(ref _externalResyncInFlight) != 0
                || _seekCoordinator.ResumeExternalPending;
        }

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
            ExternalAudioAligning = externalAudioAligning,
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
        _hotSwitchCoordinator.CancelActive();
        _videoHotSwitchCoordinator.CancelActive();
        _probePauseTracker.Clear();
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
        try { if (!_player.IsDisposed) _player.CancelCurrentOperation(); } catch { }

        // 在 _routeLifecycle 锁外排空 _nativeAudioPrepGate，防止 Dispose 与后台 Route A 预热并发访问 _player
        DrainNativeAudioPrepGate(TimeSpan.FromSeconds(3), nameof(Dispose));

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
