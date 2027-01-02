using System;
using BiliDesk.Services.Playback;
using BiliDesk.Services.Playback.Audio;
using FlyleafLib.MediaPlayer;
using Windows.Media.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖路由 B（WinRT Dolby Atmos）播放态状态机、Seek 合并、缓冲完成音画对齐及 ScreamerVASD 大偏差再同步保护。
/// </summary>
public class WinRtDolbyPlaybackSyncTests
{
    private sealed class FakeWinRtProvider : IWinRtPositionProvider
    {
        public TimeSpan Position { get; set; }
        public double PlaybackRate { get; set; } = 1.0;
        public bool IsPlaying { get; set; }
    }

    [Fact]
    public void Pause_Seek_PlayBeforeSeekCompleted_RetriesPlayWhenStillPaused()
    {
        long qpc = 10_000_000;
        var provider = new FakeWinRtProvider { Position = TimeSpan.FromSeconds(10), IsPlaying = false };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        // 1) Pause
        Assert.True(sm.RequestPause());
        Assert.False(sm.DesiredPlaying);
        clock.NotifyPauseResume();

        // 2) Seek(72.2)
        long targetTicks = TimeSpan.FromSeconds(72.2).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(targetTicks));
        Assert.True(sm.SeekInFlight);
        clock.NotifySeek(targetTicks);

        // 3) Play() 在 SeekCompleted 前调用：置期望播放态，并标记当前仍在 Seek 中
        Assert.True(sm.RequestPlay(out bool isSeeking));
        Assert.True(isSeeking);
        Assert.True(sm.DesiredPlaying);
        clock.NotifyPauseResume();

        // 4) SeekCompleted 返回时底层仍处于 Paused -> 单次干净恢复 Play()（不消耗重试计数）
        provider.Position = TimeSpan.FromSeconds(72.2);
        var completed = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.Null(completed.CoalescedTargetTicks);
        Assert.True(completed.NotifyClockSeekCompleted);
        Assert.True(completed.ShouldResumeDeferredPlay);
        Assert.False(completed.ShouldRetryPlay);
        Assert.Equal(0, completed.RetryAttempt);
        Assert.Equal(0, sm.PlayRetryCount);
        Assert.False(completed.LogRetryExhausted);
        Assert.False(sm.SeekInFlight);

        clock.NotifySeekCompleted();
        Assert.Equal(targetTicks, clock.GetPositionTicks());
    }

    [Theory]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, false, false, false)]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, true, false, true)]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, true, true, false)]
    [InlineData(AudioRouteKind.WasapiExclusivePassthrough, false, false, true)]
    [InlineData(AudioRouteKind.NativeXAudio2, false, false, true)]
    public void ShouldPreSeekExternalBackend_SkipsSpeculativeSeekForRouteBKeyframeSeek(
        AudioRouteKind routeKind,
        bool exact,
        bool isLive,
        bool expected)
    {
        Assert.Equal(expected, FlyleafPlayerEngine.ShouldPreSeekExternalBackend(routeKind, exact, isLive));
    }

    [Fact]
    public void SeekInFlight_PlayDeferred_CoalescesAndResumesOnceOnFinalSeekCompleted()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        long target1 = TimeSpan.FromSeconds(42.284).Ticks;
        long target2 = TimeSpan.FromSeconds(40.016).Ticks;

        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(target1));
        Assert.True(sm.RequestPlay(out bool isSeeking));
        Assert.True(isSeeking);
        Assert.True(sm.DesiredPlaying);

        // 在途期间被合并至新目标：中间 SeekCompleted 只续发合并目标，不触发 Play 或重试
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Coalesce, sm.RequestSeek(target2));
        var first = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.Equal(target2, first.CoalescedTargetTicks);
        Assert.False(first.ShouldResumeDeferredPlay);
        Assert.False(first.ShouldRetryPlay);

        // 最终 SeekCompleted 返回 Paused：仅发出一次干净的延迟 Play，不计入重试次数
        var finalDecision = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.Null(finalDecision.CoalescedTargetTicks);
        Assert.True(finalDecision.NotifyClockSeekCompleted);
        Assert.True(finalDecision.ShouldResumeDeferredPlay);
        Assert.False(finalDecision.ShouldRetryPlay);
        Assert.Equal(0, finalDecision.RetryAttempt);
        Assert.Equal(0, sm.PlayRetryCount);

        // 随后进入 Playing，不再触发任何补发
        var playingDecision = sm.OnPlaybackStateChanged(MediaPlaybackState.Playing);
        Assert.False(playingDecision.ShouldRetryPlay);
    }

    [Fact]
    public void RapidConsecutiveSeeks_CoalesceToLatestTarget_AndConvergeClock()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider { Position = TimeSpan.FromSeconds(10), IsPlaying = true };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);
        sm.RequestPlay(out _);

        long target1 = TimeSpan.FromSeconds(52.3).Ticks;
        long target2 = TimeSpan.FromSeconds(28.2).Ticks;

        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(target1));
        clock.NotifySeek(target1);

        qpc += TimeSpan.FromMilliseconds(80).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Coalesce, sm.RequestSeek(target2));
        clock.NotifySeek(target2);
        Assert.Equal(target2, sm.PendingSeekTargetTicks);

        // 第一次 SeekCompleted（对应 52.3s）返回时必须立即补发最新目标 28.2s，且暂不解除时钟屏蔽
        provider.Position = TimeSpan.FromSeconds(52.3);
        var first = sm.OnSeekCompleted(MediaPlaybackState.Playing);
        Assert.Equal(target2, first.CoalescedTargetTicks);
        Assert.False(first.NotifyClockSeekCompleted);
        Assert.False(first.ShouldRetryPlay);
        Assert.True(sm.SeekInFlight);

        clock.NotifySeek(target2);
        Assert.Equal(target2, clock.GetPositionTicks());

        // 第二次 SeekCompleted（对应 28.2s）返回后才清除在途 Seek 并收敛到 28.2s
        provider.Position = TimeSpan.FromSeconds(28.2);
        var second = sm.OnSeekCompleted(MediaPlaybackState.Playing);
        Assert.Null(second.CoalescedTargetTicks);
        Assert.True(second.NotifyClockSeekCompleted);
        Assert.False(second.ShouldRetryPlay);
        Assert.False(sm.SeekInFlight);

        clock.NotifySeekCompleted();
        Assert.Equal(target2, clock.GetPositionTicks());
    }

    [Fact]
    public void CoalescedSeekWithinThreshold_DoesNotDispatchRedundantSeek()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        long target = TimeSpan.FromSeconds(52.3).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(target));
        Assert.Equal(
            WinRtDolbyAudioBackend.SeekRequestAction.Coalesce,
            sm.RequestSeek(target + TimeSpan.FromMilliseconds(30).Ticks));

        var decision = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.Null(decision.CoalescedTargetTicks);
        Assert.True(decision.NotifyClockSeekCompleted);
        Assert.False(sm.SeekInFlight);
    }

    [Fact]
    public void SeekInFlightPastTimeout_AllowsTimeoutDispatchWithoutDeadlock()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        Assert.Equal(
            WinRtDolbyAudioBackend.SeekRequestAction.Dispatch,
            sm.RequestSeek(TimeSpan.FromSeconds(10).Ticks));

        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks + 1;
        Assert.Equal(
            WinRtDolbyAudioBackend.SeekRequestAction.TimeoutDispatch,
            sm.RequestSeek(TimeSpan.FromSeconds(45).Ticks));
        Assert.True(sm.SeekInFlight);
    }

    [Fact]
    public void UserPaused_NeverTriggersRetryPlayOnSeekCompletedOrStateCallbacks()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        sm.RequestPause();
        sm.RequestSeek(TimeSpan.FromSeconds(30).Ticks);

        var seekDone = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.True(seekDone.NotifyClockSeekCompleted);
        Assert.False(seekDone.ShouldRetryPlay);

        var stateChanged = sm.OnPlaybackStateChanged(MediaPlaybackState.Paused);
        Assert.False(stateChanged.ShouldRetryPlay);

        var bufferingEnded = sm.OnBufferingEnded(MediaPlaybackState.Paused);
        Assert.False(bufferingEnded.ShouldRetryPlay);
        Assert.Equal(0, sm.PlayRetryCount);
    }

    [Fact]
    public void RetryLimit_StopsInfiniteLoop_WhenSessionStaysPausedOrFlapsRapidly()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);
        sm.RequestPlay(out _);

        // 连续返回 Paused（含快速 Playing -> Paused 抖动）：最多补发 MaxPlayRetries 次
        var r1 = sm.OnPlaybackStateChanged(MediaPlaybackState.Paused);
        Assert.True(r1.ShouldRetryPlay);
        Assert.Equal(1, r1.RetryAttempt);

        // 100ms 内短暂 Playing 再跌回 Paused 不应重置重试预算
        qpc += TimeSpan.FromMilliseconds(100).Ticks;
        Assert.False(sm.OnPlaybackStateChanged(MediaPlaybackState.Playing).ShouldRetryPlay);
        var r2 = sm.OnBufferingEnded(MediaPlaybackState.Paused);
        Assert.True(r2.ShouldRetryPlay);
        Assert.Equal(2, r2.RetryAttempt);

        qpc += TimeSpan.FromMilliseconds(100).Ticks;
        sm.RequestSeek(TimeSpan.FromSeconds(15).Ticks);
        var r3 = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.True(r3.ShouldRetryPlay);
        Assert.Equal(3, r3.RetryAttempt);

        // 第 4 次起拒绝补发，且仅在首次触顶时请求日志告警
        var r4 = sm.OnPlaybackStateChanged(MediaPlaybackState.Paused);
        Assert.False(r4.ShouldRetryPlay);
        Assert.True(r4.LogRetryExhausted);

        var r5 = sm.OnBufferingEnded(MediaPlaybackState.Paused);
        Assert.False(r5.ShouldRetryPlay);
        Assert.False(r5.LogRetryExhausted);

        // 稳定播放超过 1 秒后重置重试预算
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.StablePlayingResetTicks + 1;
        Assert.False(sm.OnPlaybackStateChanged(MediaPlaybackState.Playing).ShouldRetryPlay);
        Assert.Equal(0, sm.PlayRetryCount);

        var rAfterStable = sm.OnPlaybackStateChanged(MediaPlaybackState.Paused);
        Assert.True(rAfterStable.ShouldRetryPlay);
        Assert.Equal(1, rAfterStable.RetryAttempt);
    }

    [Fact]
    public void ExternalSeekBufferingCoordinator_IgnoresStaleBufferingCompleted_AcrossConsecutiveSeeks()
    {
        var coord = new FlyleafPlayerEngine.ExternalSeekBufferingCoordinator();

        var (seq1, pause1) = coord.OnSeekRequested(
            hasExternalBackend: true,
            isPlayerPlaying: true,
            trackPendingSeek: true,
            targetMs: 52_300);
        Assert.True(pause1);
        Assert.True(coord.ResumeExternalPending);
        coord.OnSeekStarted(52_300);

        // 在 52.3s 缓冲结束前再次发起 Seek(28.2)
        var (seq2, pause2) = coord.OnSeekRequested(
            hasExternalBackend: true,
            isPlayerPlaying: true,
            trackPendingSeek: true,
            targetMs: 28_200);
        Assert.True(seq2 > seq1);
        Assert.True(pause2);
        Assert.True(coord.HasPendingSeekStart);

        // 52.3s 的旧 OnBufferingCompleted 晚到：不得清掉恢复标志，也不得提前恢复外置音轨
        var (resumeOld, isStale) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true);
        Assert.False(resumeOld);
        Assert.True(isStale);
        Assert.True(coord.ResumeExternalPending);

        // 28.2s 的 Seek 真正启动并完成缓冲后才允许恢复
        coord.OnSeekStarted(28_200);
        Assert.False(coord.HasPendingSeekStart);
        var (resumeNew, isStaleNew) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true);
        Assert.True(resumeNew);
        Assert.False(isStaleNew);
        Assert.False(coord.ResumeExternalPending);
    }

    [Fact]
    public void ExternalSeekBufferingCoordinator_DefersResumeOnPlayDuringPendingSeek_AndRespectsPause()
    {
        var coord = new FlyleafPlayerEngine.ExternalSeekBufferingCoordinator();
        coord.OnUserPaused();
        coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: false, trackPendingSeek: true, targetMs: 72_200);
        Assert.False(coord.ResumeExternalPending);

        // Seek 尚未启动时用户点 Play：应推迟到 OnBufferingCompleted 再恢复外置音轨
        Assert.False(coord.OnUserResumed(isPlayerPlaying: true, isBuffering: false));
        Assert.True(coord.ResumeExternalPending);

        // 若用户随后再次 Pause，即便缓冲完成也绝不恢复
        coord.OnUserPaused();
        coord.OnSeekStarted(72_200);
        var (resume, isStale) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true);
        Assert.False(resume);
        Assert.False(isStale);
    }

    [Theory]
    [InlineData(true, false, 28_200, 52_300, true, -24_100)]
    [InlineData(true, false, 52_300, 28_200, true, 24_100)]
    [InlineData(true, false, 28_501, 28_000, true, 501)]
    [InlineData(true, false, 28_500, 28_000, false, 500)]
    [InlineData(true, false, 28_200, 28_500, false, -300)]
    [InlineData(false, false, 28_200, 52_300, false, 0)]
    [InlineData(true, true, 28_200, 52_300, false, 0)]
    public void ShouldAlignExternalAudioOnBufferingCompleted_ChecksThresholdAndCapability(
        bool canSeekExternal,
        bool isLive,
        long videoMs,
        long audioMs,
        bool expectedAlign,
        long expectedDiffMs)
    {
        bool actual = FlyleafPlayerEngine.ShouldAlignExternalAudioOnBufferingCompleted(
            canSeekExternal,
            isLive,
            videoMs * 10_000L,
            audioMs * 10_000L,
            out var diffMs);

        Assert.Equal(expectedAlign, actual);
        Assert.Equal(expectedDiffMs, diffMs);
    }

    [Fact]
    public void ScreamerVASD_ExternalClockResyncGuard_RateLimitsCapsAndResetsOnConvergence()
    {
        Player.ExternalClockResyncGuard guard = default;
        long t = 0;

        // 小于等于 2500ms 不触发
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(2_500, t, handlerAvailable: true));
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(-2_500, t, handlerAvailable: true));
        // 无处理器时立刻返回 None
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(5_000, t, handlerAvailable: false));

        // 超过阈值触发第 1 次再同步，冷却期内等待
        Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(5_000, t, handlerAvailable: true));
        Assert.Equal(1, guard.Attempts);
        Assert.Equal(Player.ExternalClockResyncAction.WaitForResync, guard.Evaluate(5_000, t + 500L * 10_000, handlerAvailable: true));

        // 第 1 次被临时拒绝时不消耗预算，但仍保持冷却避免高频空转
        guard.DeferPendingAttempt(t + 500L * 10_000);
        Assert.Equal(0, guard.Attempts);
        Assert.Equal(Player.ExternalClockResyncAction.WaitForResync, guard.Evaluate(5_000, t + 600L * 10_000, handlerAvailable: true));

        // 冷却过后最多允许 3 次尝试，超出后放行兜底
        t += 500L * 10_000 + Player.ExternalClockResyncGuard.CooldownTicks;
        Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(-6_000, t, handlerAvailable: true));
        t += Player.ExternalClockResyncGuard.CooldownTicks;
        Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(-6_000, t, handlerAvailable: true));
        t += Player.ExternalClockResyncGuard.CooldownTicks;
        Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(-6_000, t, handlerAvailable: true));
        t += Player.ExternalClockResyncGuard.CooldownTicks;
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(-6_000, t, handlerAvailable: true));
        Assert.Equal(Player.ExternalClockResyncGuard.MaxAttempts, guard.Attempts);

        // 收敛至 500ms 内后清零预算
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(120, t, handlerAvailable: true));
        Assert.Equal(0, guard.Attempts);
    }

    [Fact]
    public void ExternalSeekBufferingCoordinator_ConsecutiveSeeksWhileBuffering_ReleasesFinalCompletion()
    {
        var coord = new FlyleafPlayerEngine.ExternalSeekBufferingCoordinator();

        // 模拟 133517ms -> 35000ms -> 90967ms 连跳：已在缓冲中且 Flyleaf 未再次触发 OnBufferingStarted / OnSeekStarted
        coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: true, trackPendingSeek: true, targetMs: 133_517);
        coord.OnSeekStarted(133_517);
        Assert.True(coord.OnBufferingStarted(hasExternalBackend: true, isPlayerPlaying: true));
        Assert.True(coord.IsBuffering);

        coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: true, trackPendingSeek: true, targetMs: 35_000, isAlreadyBuffering: true);
        coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: true, trackPendingSeek: true, targetMs: 90_967, isAlreadyBuffering: false);

        // 队列中仍有后续 Seek 时，中间缓冲完成仍必须视为 stale
        var (resumeQueued, staleQueued) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true, hasQueuedSeeks: true);
        Assert.False(resumeQueued);
        Assert.True(staleQueued);
        Assert.True(coord.ResumeExternalPending);

        // 队列清空后的最终缓冲完成不得再被误判为 stale，必须恢复外置 WinRT 音频
        var (resumeFinal, staleFinal) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true, hasQueuedSeeks: false);
        Assert.True(resumeFinal);
        Assert.False(staleFinal);
        Assert.False(coord.IsBuffering);
        Assert.False(coord.ResumeExternalPending);
    }

    [Fact]
    public void ExternalSeekBufferingCoordinator_TryClearStuckPendingSeek_ResetsState()
    {
        var coord = new FlyleafPlayerEngine.ExternalSeekBufferingCoordinator();
        coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: true, trackPendingSeek: true, targetMs: 85_975);
        coord.OnBufferingStarted(hasExternalBackend: true, isPlayerPlaying: true);
        Assert.True(coord.HasPendingSeekStart);
        Assert.True(coord.IsBuffering);

        Assert.True(coord.TryClearStuckPendingSeek());
        Assert.False(coord.HasPendingSeekStart);
        Assert.False(coord.IsBuffering);
        Assert.False(coord.ResumeExternalPending);
        Assert.False(coord.TryClearStuckPendingSeek());
    }

    [Fact]
    public void PrewarmProgressTracker_RequiresPlayingWithoutSeekAndRealPositionAdvance()
    {
        WinRtDolbyAudioBackend.PrewarmProgressTracker tracker = default;
        long target = TimeSpan.FromSeconds(45).Ticks;

        // Paused / Buffering / SeekInFlight 一律未就绪
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Paused, target, target));
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Buffering, target, target));
        Assert.False(tracker.Evaluate(isSeekInFlight: true, MediaPlaybackState.Playing, target, target));
        // 大目标位置仍停在开头 0.1s 说明 Seek 尚未生效
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Playing, TimeSpan.FromMilliseconds(100).Ticks, target));

        // 首次进入 Playing 且位置到达目标附近：记录基线，暂未确认推进
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Playing, target, target));
        Assert.True(tracker.HasBaseline);

        // 推进不足 15ms 仍等待
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Playing, target + TimeSpan.FromMilliseconds(10).Ticks, target));

        // 中途跌回 Buffering 必须清空基线，重新确认推进
        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Buffering, target + TimeSpan.FromMilliseconds(10).Ticks, target));
        Assert.False(tracker.HasBaseline);

        Assert.False(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Playing, target + TimeSpan.FromMilliseconds(20).Ticks, target));
        Assert.True(tracker.Evaluate(isSeekInFlight: false, MediaPlaybackState.Playing, target + TimeSpan.FromMilliseconds(40).Ticks, target));
    }

    [Fact]
    public void AudioHotSwitchCoordinator_RapidSwitchesPreemptPreviousTicket()
    {
        var coordinator = new FlyleafPlayerEngine.AudioHotSwitchCoordinator();

        var first = coordinator.BeginSwitch();
        Assert.True(coordinator.IsCurrent(first.Version, first.Token));

        var second = coordinator.BeginSwitch();
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(coordinator.IsCurrent(first.Version, first.Token));
        Assert.True(coordinator.IsCurrent(second.Version, second.Token));

        coordinator.CancelActive();
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(coordinator.IsCurrent(second.Version, second.Token));

        coordinator.Complete(first);
        coordinator.Complete(second);
    }

    [Fact]
    public void CommitPrewarmedExternalBackend_DisposesCancelledBackendWithoutTouchingOldAudio()
    {
        var steps = new System.Collections.Generic.List<string>();

        bool committed = FlyleafPlayerEngine.CommitPrewarmedExternalBackend(
            isStillValid: () => false,
            stopOrDisableOldAudio: () => steps.Add("stop-old"),
            bindNewClockAndBackend: () => steps.Add("bind-new"),
            unmuteAndRestoreVolume: () => steps.Add("unmute-new"),
            disposeNewBackend: () => steps.Add("dispose-new"),
            disposeOldBackend: () => steps.Add("dispose-old"),
            stopOldBeforeBind: true);

        Assert.False(committed);
        Assert.Equal(["dispose-new"], steps);
    }

    [Fact]
    public void CommitPrewarmedExternalBackend_EnforcesOverlapFreeOrderForRouteAToBAndRouteBToB()
    {
        var stepsAToB = new System.Collections.Generic.List<string>();
        Assert.True(FlyleafPlayerEngine.CommitPrewarmedExternalBackend(
            isStillValid: () => true,
            stopOrDisableOldAudio: () => stepsAToB.Add("disable-native"),
            bindNewClockAndBackend: () => stepsAToB.Add("bind-winrt"),
            unmuteAndRestoreVolume: () => stepsAToB.Add("unmute-winrt"),
            disposeNewBackend: () => stepsAToB.Add("dispose-new"),
            stopOldBeforeBind: true));
        Assert.Equal(["disable-native", "bind-winrt", "unmute-winrt"], stepsAToB);

        var stepsBToB = new System.Collections.Generic.List<string>();
        Assert.True(FlyleafPlayerEngine.CommitPrewarmedExternalBackend(
            isStillValid: () => true,
            stopOrDisableOldAudio: () => stepsBToB.Add("stop-old-winrt"),
            bindNewClockAndBackend: () => stepsBToB.Add("bind-new-winrt"),
            unmuteAndRestoreVolume: () => stepsBToB.Add("unmute-new-winrt"),
            disposeNewBackend: () => stepsBToB.Add("dispose-new"),
            disposeOldBackend: () => stepsBToB.Add("dispose-old-winrt"),
            stopOldBeforeBind: false));
        Assert.Equal(["bind-new-winrt", "stop-old-winrt", "dispose-old-winrt", "unmute-new-winrt"], stepsBToB);
    }

    [Fact]
    public void TryInvokeExternalClockResyncHandler_DistinguishesFalseFromException()
    {
        var guard = new Player.ExternalClockResyncGuard();
        long now = 0;

        // 1) 回调正常返回 false -> 退还 _attempts，允许后续重试
        Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(3_000, now, handlerAvailable: true));
        Assert.Equal(1, guard.Attempts);
        bool accepted = Player.TryInvokeExternalClockResyncHandler(_ => false, 1234, ref guard, now, out bool threwFalse, out var errFalse);
        Assert.False(accepted);
        Assert.False(threwFalse);
        Assert.Null(errFalse);
        Assert.Equal(0, guard.Attempts);

        // 2) 回调连续抛出异常 -> 不退还 _attempts，达到 MaxAttempts 后停止重试
        for (int i = 1; i <= Player.ExternalClockResyncGuard.MaxAttempts; i++)
        {
            now += Player.ExternalClockResyncGuard.CooldownTicks;
            Assert.Equal(Player.ExternalClockResyncAction.RequestResync, guard.Evaluate(3_000, now, handlerAvailable: true));
            bool ok = Player.TryInvokeExternalClockResyncHandler(
                _ => throw new InvalidOperationException("resync boom"),
                1234,
                ref guard,
                now,
                out bool threw,
                out var err);
            Assert.False(ok);
            Assert.True(threw);
            Assert.NotNull(err);
            Assert.Equal(i, guard.Attempts);
        }

        now += Player.ExternalClockResyncGuard.CooldownTicks;
        Assert.Equal(Player.ExternalClockResyncAction.None, guard.Evaluate(3_000, now, handlerAvailable: true));
    }

    [Theory]
    [InlineData(FlyleafLib.MediaFramework.Status.QueueFull, true, true, true)]
    [InlineData(FlyleafLib.MediaFramework.Status.QueueFull, false, true, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.QueueFull, true, false, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Running, true, true, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Stopping, true, true, false)]
    public void AudioDecoder_ShouldEnterRawBackpressureWait_RequiresQueueFullTapAndWaitCallback(
        FlyleafLib.MediaFramework.Status status,
        bool hasTap,
        bool hasWait,
        bool expected)
    {
        Assert.Equal(
            expected,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldEnterRawBackpressureWait(status, hasTap, hasWait));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void ScreamerVASD_ShouldTransitionMasterClock_OnlyWhenStateActuallyChanges(
        bool latestIsExternal,
        bool wasExternalAudio,
        bool expected)
    {
        Assert.Equal(expected, Player.ShouldTransitionMasterClock(latestIsExternal, wasExternalAudio));
    }

    [Fact]
    public void RouteAPrewarmCleanupTracker_AndRouteGateLifecycle_DrainDeferredCleanupOnRelease()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        var tracker = new FlyleafPlayerEngine.RouteAPrewarmCleanupTracker();
        Assert.True(lifecycle.WaitForGate(100));

        // 模拟等锁超时后登记待清理（忽略更旧的 switchVersion）
        tracker.MarkPending(loadVersion: 7, switchVersion: 5);
        tracker.MarkPending(loadVersion: 7, switchVersion: 3);
        Assert.True(tracker.HasPending);

        int cleanedLoadVersion = -1;
        long cleanedSwitchVersion = -1;
        lifecycle.ReleaseGateAndFinalize(
            isDisposed: () => false,
            readCurrentLoadVersion: () => 7,
            stopCleanup: () => { },
            disposeCleanup: () => { },
            drainRetiredCts: () => { },
            hasPendingExtra: () => tracker.HasPending,
            runPendingExtra: () =>
            {
                if (tracker.TryTake(out var lv, out var sv))
                {
                    cleanedLoadVersion = lv;
                    cleanedSwitchVersion = sv;
                }
            });

        Assert.False(tracker.HasPending);
        Assert.Equal(7, cleanedLoadVersion);
        Assert.Equal(5, cleanedSwitchVersion);
    }

    [Fact]
    public void ShouldStopExternalBackendOnStopped_ProtectsNewlyCommittedBackendAndLoadVersion()
    {
        using var oldBackend = new WasapiExclusiveDolbyBackend();
        using var newBackend = new WasapiExclusiveDolbyBackend();

        // 正常匹配：同 loadVersion、同引用、EOF/Error、无在途切换提交
        Assert.True(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 3, oldBackend, oldBackend, switchCommitInFlight: false, disposed: false));
        Assert.True(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Error, 3, 3, oldBackend, oldBackend, switchCommitInFlight: false, disposed: false));

        // 回调快照时为 null，绝不可误杀随后热切换提交的新后端
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 3, null, newBackend, switchCommitInFlight: false, disposed: false));

        // 热切换提交了新后端实例（loadVersion 未变）
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 3, oldBackend, newBackend, switchCommitInFlight: false, disposed: false));

        // loadVersion 已变更 / 提交在途 / 非 EOF|Error / 已销毁
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 4, oldBackend, oldBackend, switchCommitInFlight: false, disposed: false));
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 3, oldBackend, oldBackend, switchCommitInFlight: true, disposed: false));
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Stop, 3, 3, oldBackend, oldBackend, switchCommitInFlight: false, disposed: false));
        Assert.False(FlyleafPlayerEngine.ShouldStopExternalBackendOnStopped(
            PlaybackEndReason.Eof, 3, 3, oldBackend, oldBackend, switchCommitInFlight: false, disposed: true));
    }

    [Fact]
    public void ShouldHideStallOverlayOnTimeAdvance_ReleasesAfterTimeoutWhenFrameCounterStalls()
    {
        long advancingSince = -1;
        long t0 = 10_000;

        Assert.False(BiliDesk.Views.PlayerWindow.ShouldHideStallOverlayOnTimeAdvance(
            framePresented: false, nowTickMs: t0, ref advancingSince));
        Assert.Equal(t0, advancingSince);

        Assert.False(BiliDesk.Views.PlayerWindow.ShouldHideStallOverlayOnTimeAdvance(
            framePresented: false,
            nowTickMs: t0 + BiliDesk.Views.PlayerWindow.LoadingRevealFrameTimeoutMs - 1,
            ref advancingSince));

        Assert.True(BiliDesk.Views.PlayerWindow.ShouldHideStallOverlayOnTimeAdvance(
            framePresented: false,
            nowTickMs: t0 + BiliDesk.Views.PlayerWindow.LoadingRevealFrameTimeoutMs,
            ref advancingSince));
        Assert.Equal(-1, advancingSince);

        // 帧计数已推进时立即放行并清零计时起点
        advancingSince = t0;
        Assert.True(BiliDesk.Views.PlayerWindow.ShouldHideStallOverlayOnTimeAdvance(
            framePresented: true, nowTickMs: t0 + 50, ref advancingSince));
        Assert.Equal(-1, advancingSince);
    }

    [Fact]
    public async System.Threading.Tasks.Task DispatchDeferredPlayAsync_RunsOffCallerStack_AndChecksCanResumeBeforePlay()
    {
        int callerThreadId = -1;
        var invokedTcs = new System.Threading.Tasks.TaskCompletionSource<(int WorkerThreadId, bool IsThreadPool)>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        bool allowResume = true;
        int playCount = 0;

        // 从专用非线程池线程派发，确保不会因 xUnit 复用同一线程池线程而出现 ManagedThreadId 偶合相等
        var dispatchThread = new System.Threading.Thread(() =>
        {
            callerThreadId = Environment.CurrentManagedThreadId;
            WinRtDolbyAudioBackend.DispatchDeferredPlayAsync(
                canResume: () => allowResume,
                playAction: () =>
                {
                    System.Threading.Interlocked.Increment(ref playCount);
                    invokedTcs.TrySetResult((Environment.CurrentManagedThreadId, System.Threading.Thread.CurrentThread.IsThreadPoolThread));
                });
        })
        { IsBackground = true };
        dispatchThread.Start();
        dispatchThread.Join(TimeSpan.FromSeconds(2));

        var (workerThreadId, isThreadPool) = await invokedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, playCount);
        Assert.True(isThreadPool);
        Assert.NotEqual(callerThreadId, workerThreadId);

        // 二次校验拒绝：已 Dispose / Pause / 再次 SeekInFlight 时绝不调用 Play()
        var canceledCheckDone = new System.Threading.Tasks.TaskCompletionSource<bool>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        allowResume = false;
        int blockedPlayCount = 0;
        WinRtDolbyAudioBackend.DispatchDeferredPlayAsync(
            canResume: () =>
            {
                canceledCheckDone.TrySetResult(true);
                return allowResume;
            },
            playAction: () => System.Threading.Interlocked.Increment(ref blockedPlayCount));

        Assert.True(await canceledCheckDone.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, blockedPlayCount);
    }

    [Fact]
    public void PrewarmPausedNudgeTracker_EnforcesDelayIntervalCap_AndResetsOnStateChange()
    {
        var tracker = new WinRtDolbyAudioBackend.PrewarmPausedNudgeTracker();

        // 首次停滞在 Paused：仅起表，不立即补发
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_000, out var a));
        Assert.Equal(0, a);
        // 持续时间 < 200ms 不补发
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_199, out _));

        // 途中跌入 Buffering / SeekInFlight / Playing：重置计时窗口
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Buffering, nowMs: 1_250, out _));
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_300, out _));
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_499, out _));

        // 达到 >= 200ms：触发第 1 次补发
        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_500, out a));
        Assert.Equal(1, a);

        // 节流间隔 < 300ms 不重复补发
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_799, out _));

        // 按 >= 300ms 依次触发第 2、3、4 次补发
        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 1_800, out a));
        Assert.Equal(2, a);
        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 2_100, out a));
        Assert.Equal(3, a);
        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 2_400, out a));
        Assert.Equal(4, a);

        // 达到上限 MaxNudges=4 后不再触发第 5 次
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, nowMs: 3_000, out _));
        Assert.Equal(WinRtDolbyAudioBackend.PrewarmPausedNudgeTracker.MaxNudges, tracker.NudgeCount);

        // desiredPlaying=false 或 seekInFlight=true 同样不触发
        var idleTracker = new WinRtDolbyAudioBackend.PrewarmPausedNudgeTracker();
        Assert.False(idleTracker.ShouldNudge(true, true, MediaPlaybackState.Paused, nowMs: 0, out _));
        Assert.False(idleTracker.ShouldNudge(true, true, MediaPlaybackState.Paused, nowMs: 500, out _));
        Assert.False(idleTracker.ShouldNudge(false, false, MediaPlaybackState.Paused, nowMs: 1_000, out _));
        Assert.False(idleTracker.ShouldNudge(false, false, MediaPlaybackState.Paused, nowMs: 1_500, out _));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void ShouldSignalStartFault_SuppressesFaultWhenDisposedOrCanceled(
        bool disposed,
        bool cancellationRequested,
        bool expected)
    {
        Assert.Equal(expected, WinRtDolbyAudioBackend.ShouldSignalStartFault(disposed, cancellationRequested));
    }

    [Fact]
    public async System.Threading.Tasks.Task Dispose_CancelsDisposeToken_AndPreventsFaultedOnStartAndSafeWaitExit()
    {
        var backend = new WinRtDolbyAudioBackend();
        int faultCount = 0;
        backend.Faulted += _ => System.Threading.Interlocked.Increment(ref faultCount);

        var disposeToken = backend.DisposeTokenForTest;
        Assert.False(disposeToken.IsCancellationRequested);

        var waitTask = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10), disposeToken);
        backend.Dispose();
        Assert.True(disposeToken.IsCancellationRequested);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waitTask.WaitAsync(TimeSpan.FromSeconds(2)));

        var req = new AudioRouteRequest
        {
            AudioTrackId = 30250,
            AudioCodecs = "ec-3",
            OriginalAudioUrl = "https://example.com/audio.m4s",
        };
        Assert.False(await backend.StartAsync(req, System.Threading.CancellationToken.None));
        Assert.False(await backend.WarmPlayAndWaitReadyAsync(1.0, 1.0, TimeSpan.FromSeconds(1)));
        Assert.False(await backend.SeekAndWaitReadyAsync(1.0, TimeSpan.FromSeconds(1)));
        Assert.Equal(0, faultCount);

        // 重复 Dispose 安全幂等
        backend.Dispose();
    }

    [Fact]
    public async System.Threading.Tasks.Task StartAsync_WithCanceledToken_ReturnsFalseWithoutFaulting()
    {
        using var backend = new WinRtDolbyAudioBackend();
        int faultCount = 0;
        backend.Faulted += _ => System.Threading.Interlocked.Increment(ref faultCount);

        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        var req = new AudioRouteRequest
        {
            AudioTrackId = 30250,
            AudioCodecs = "ec-3",
            OriginalAudioUrl = "https://example.com/audio.m4s",
        };
        Assert.False(await backend.StartAsync(req, cts.Token));
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void MarkSeekDispatchFailed_ReturnsWhetherDeferredPlayWasPending_AndClearsSeekState()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);

        // 场景 1：Seek 在途期间请求 Play（产生 deferred play），派发异常须返回 true
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(10).Ticks));
        Assert.True(sm.RequestPlay(out bool isSeeking));
        Assert.True(isSeeking);
        Assert.True(sm.MarkSeekDispatchFailed());
        Assert.False(sm.SeekInFlight);
        Assert.True(sm.DesiredPlaying);
        Assert.Null(sm.PendingSeekTargetTicks);
        // 幂等性：再次调用返回 false
        Assert.False(sm.MarkSeekDispatchFailed());

        // 场景 2：暂停态 Seek 派发失败，返回 false，保持暂停
        sm.RequestPause();
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(20).Ticks));
        Assert.False(sm.MarkSeekDispatchFailed());
        Assert.False(sm.SeekInFlight);
        Assert.False(sm.DesiredPlaying);
    }

    [Theory]
    [InlineData(999, 1000, true)]
    [InlineData(1000, 1000, false)]
    [InlineData(1500, 1000, false)]
    public void HasRemainingAlignBudget_ChecksDeadlineStrictly(long nowMs, long deadlineMs, bool expected)
    {
        Assert.Equal(expected, WinRtDolbyAudioBackend.HasRemainingAlignBudget(nowMs, deadlineMs));
    }

    [Fact]
    public async System.Threading.Tasks.Task WarmPlayColdStart_CallsPlayBeforeSeek_AndWaitsForPipelineWakeBeforeSeeking()
    {
        var events = new System.Collections.Generic.List<string>();
        var state = MediaPlaybackState.Paused;
        long posTicks = 0;
        long nowMs = 0;
        int playCount = 0;

        bool coldOk = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: true,
            targetSeconds: 242.266,
            canSeekProvider: () => true,
            readState: () => state,
            readPositionTicks: () => posTicks,
            readSeekInFlight: () => false,
            readDesiredPlaying: () => true,
            shouldContinue: () => true,
            play: () =>
            {
                playCount++;
                events.Add($"play:{playCount}");
                if (playCount == 1)
                {
                    state = MediaPlaybackState.Buffering;
                }
                else
                {
                    state = MediaPlaybackState.Playing;
                }
            },
            rawPlay: () => events.Add("raw-play"),
            rawPause: () => events.Add("raw-pause"),
            seek: sec =>
            {
                events.Add($"seek:{sec:0.###}");
                posTicks = TimeSpan.FromSeconds(sec).Ticks;
            },
            nowMsProvider: () => nowMs,
            delayAsync: (ms, _) =>
            {
                nowMs += ms;
                if (playCount == 1 && state == MediaPlaybackState.Buffering && nowMs >= 100)
                {
                    events.Add($"state:Playing@{nowMs}");
                    state = MediaPlaybackState.Playing;
                }
                else if (state == MediaPlaybackState.Playing)
                {
                    posTicks += TimeSpan.FromMilliseconds(20).Ticks;
                }
                return System.Threading.Tasks.Task.CompletedTask;
            },
            log: msg => events.Add("log:" + msg),
            timeout: TimeSpan.FromMilliseconds(1500),
            cancellationToken: System.Threading.CancellationToken.None);

        Assert.True(coldOk);
        int firstPlayIdx = events.IndexOf("play:1");
        int playingWakeIdx = events.IndexOf("state:Playing@100");
        int rawPauseIdx = events.IndexOf("raw-pause");
        int seekIdx = events.FindIndex(e => e.StartsWith("seek:", StringComparison.Ordinal));
        int secondPlayIdx = events.IndexOf("play:2");
        Assert.True(
            firstPlayIdx >= 0
            && playingWakeIdx > firstPlayIdx
            && rawPauseIdx > playingWakeIdx
            && seekIdx > rawPauseIdx
            && secondPlayIdx > seekIdx);

        // 对照：热态（isColdStart=false）可直接先 Seek 后 Play
        var warmEvents = new System.Collections.Generic.List<string>();
        var warmState = MediaPlaybackState.Paused;
        long warmPosTicks = 0;
        long warmNowMs = 0;
        bool warmOk = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: false,
            targetSeconds: 45.0,
            canSeekProvider: () => true,
            readState: () => warmState,
            readPositionTicks: () => warmPosTicks,
            readSeekInFlight: () => false,
            readDesiredPlaying: () => true,
            shouldContinue: () => true,
            play: () =>
            {
                warmEvents.Add("play");
                warmState = MediaPlaybackState.Playing;
            },
            rawPlay: () => warmEvents.Add("raw-play"),
            rawPause: () => warmEvents.Add("raw-pause"),
            seek: sec =>
            {
                warmEvents.Add($"seek:{sec:0.###}");
                warmPosTicks = TimeSpan.FromSeconds(sec).Ticks;
            },
            nowMsProvider: () => warmNowMs,
            delayAsync: (ms, _) =>
            {
                warmNowMs += ms;
                if (warmState == MediaPlaybackState.Playing)
                    warmPosTicks += TimeSpan.FromMilliseconds(20).Ticks;
                return System.Threading.Tasks.Task.CompletedTask;
            },
            log: null,
            timeout: TimeSpan.FromMilliseconds(1500),
            cancellationToken: System.Threading.CancellationToken.None);

        Assert.True(warmOk);
        Assert.Equal(["seek:45", "play"], warmEvents);
    }

    [Fact]
    public async System.Threading.Tasks.Task WarmPlayColdStart_StuckInBuffering_FallsBackAfterBoundedWakeWindow()
    {
        var events = new System.Collections.Generic.List<string>();
        var state = MediaPlaybackState.Paused;
        long posTicks = 0;
        long nowMs = 0;
        int playCount = 0;
        long seekAtMs = -1;

        bool ok = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: true,
            targetSeconds: 120.0,
            canSeekProvider: () => true,
            readState: () => state,
            readPositionTicks: () => posTicks,
            readSeekInFlight: () => false,
            readDesiredPlaying: () => true,
            shouldContinue: () => true,
            play: () =>
            {
                playCount++;
                events.Add($"play:{playCount}@{nowMs}");
                state = playCount == 1 ? MediaPlaybackState.Buffering : MediaPlaybackState.Playing;
            },
            rawPlay: () => events.Add("raw-play"),
            rawPause: () => events.Add("raw-pause"),
            seek: sec =>
            {
                seekAtMs = nowMs;
                events.Add($"seek:{sec:0.###}@{nowMs}");
                posTicks = TimeSpan.FromSeconds(sec).Ticks;
            },
            nowMsProvider: () => nowMs,
            delayAsync: (ms, _) =>
            {
                nowMs += ms;
                if (state == MediaPlaybackState.Playing)
                    posTicks += TimeSpan.FromMilliseconds(20).Ticks;
                return System.Threading.Tasks.Task.CompletedTask;
            },
            log: msg => events.Add("log:" + msg),
            timeout: TimeSpan.FromMilliseconds(1500),
            cancellationToken: System.Threading.CancellationToken.None);

        Assert.True(ok);
        // timeout=1500ms -> wakeWindowMs = clamp(1500/3, 250, 900) = 500ms，随后短暂 Pause 25ms 再 Seek
        Assert.Equal(525L, seekAtMs);
        Assert.Contains(events, e => e.Contains("awakened=True", StringComparison.Ordinal));
    }

    [Fact]
    public void PrewarmSeekStallNudgeTracker_TracksFrozenInFlightSeek_WithCooldownCapAndReset()
    {
        var tracker = new WinRtDolbyAudioBackend.PrewarmSeekStallNudgeTracker();
        long pos = TimeSpan.FromSeconds(140).Ticks;

        // 非 seekInFlight 或非 Playing 不触发
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Playing, pos, 0, out _));
        Assert.False(tracker.ShouldNudge(true, true, MediaPlaybackState.Paused, pos, 600, out _));
        Assert.False(tracker.ShouldNudge(true, false, MediaPlaybackState.Playing, pos, 1_200, out _));

        // 首次进入冻结：500ms 前不触发，500ms 触发第 1 次
        Assert.False(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 2_000, out _));
        Assert.False(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 2_499, out _));
        Assert.True(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 2_500, out var a1));
        Assert.Equal(1, a1);

        // 700ms 冷却内不触发，满 700ms 触发第 2 次
        Assert.False(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 3_199, out _));
        Assert.True(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 3_200, out var a2));
        Assert.Equal(2, a2);

        // 达上限 MaxNudges=2 后不再触发
        Assert.False(tracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 5_000, out _));
        Assert.Equal(WinRtDolbyAudioBackend.PrewarmSeekStallNudgeTracker.MaxNudges, tracker.NudgeCount);

        // 位置推进（>=15ms）重置计时锚点
        var moveTracker = new WinRtDolbyAudioBackend.PrewarmSeekStallNudgeTracker();
        Assert.False(moveTracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos, 0, out _));
        Assert.False(moveTracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos + TimeSpan.FromMilliseconds(20).Ticks, 450, out _));
        Assert.False(moveTracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos + TimeSpan.FromMilliseconds(20).Ticks, 900, out _));
        Assert.True(moveTracker.ShouldNudge(true, true, MediaPlaybackState.Playing, pos + TimeSpan.FromMilliseconds(20).Ticks, 950, out var movedAttempt));
        Assert.Equal(1, movedAttempt);
    }

    [Fact]
    public async System.Threading.Tasks.Task WarmPlayColdStart_FrozenSeekInFlightInPlaying_PausePlayRefreshUnsticksAndSucceeds()
    {
        var events = new System.Collections.Generic.List<string>();
        var state = MediaPlaybackState.Paused;
        long posTicks = 0;
        long nowMs = 0;
        bool seekInFlight = false;
        int rawPauseCount = 0;

        bool ok = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: true,
            targetSeconds: 244.566,
            canSeekProvider: () => true,
            readState: () => state,
            readPositionTicks: () => posTicks,
            readSeekInFlight: () => seekInFlight,
            readDesiredPlaying: () => true,
            shouldContinue: () => true,
            play: () =>
            {
                events.Add($"play@{nowMs}");
                state = MediaPlaybackState.Playing;
            },
            rawPlay: () =>
            {
                events.Add($"raw-play@{nowMs}");
                state = MediaPlaybackState.Playing;
            },
            rawPause: () =>
            {
                rawPauseCount++;
                events.Add($"raw-pause:{rawPauseCount}@{nowMs}");
                state = MediaPlaybackState.Paused;
                // 第 2 次 rawPause（即卡滞刷新）触发 Media Foundation 释放 SeekCompleted
                if (rawPauseCount >= 2)
                    seekInFlight = false;
            },
            seek: sec =>
            {
                events.Add($"seek:{sec:0.###}@{nowMs}");
                posTicks = TimeSpan.FromSeconds(sec).Ticks;
                seekInFlight = true;
            },
            nowMsProvider: () => nowMs,
            delayAsync: (ms, _) =>
            {
                nowMs += ms;
                if (!seekInFlight && state == MediaPlaybackState.Playing)
                    posTicks += TimeSpan.FromMilliseconds(20).Ticks;
                return System.Threading.Tasks.Task.CompletedTask;
            },
            log: msg => events.Add("log:" + msg),
            timeout: TimeSpan.FromMilliseconds(2000),
            cancellationToken: System.Threading.CancellationToken.None);

        Assert.True(ok);
        Assert.True(rawPauseCount >= 2);
        Assert.Contains(events, e => e.Contains("WinRT 预热 Seek 卡滞刷新(attempt=1/2", StringComparison.Ordinal));
    }

    [Fact]
    public async System.Threading.Tasks.Task PrewarmPausedNudgeTracker_EscalatesFromPlayOnly_ToPauseThenPlay_AndPositionNudge()
    {
        var tracker = new WinRtDolbyAudioBackend.PrewarmPausedNudgeTracker();
        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 0, out _, out var initAction));
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.None, initAction);

        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 200, out var a1, out var act1));
        Assert.Equal(1, a1);
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.PlayOnly, act1);

        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 500, out var a2, out var act2));
        Assert.Equal(2, a2);
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.PauseThenPlay, act2);

        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 800, out var a3, out var act3));
        Assert.Equal(3, a3);
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.PauseThenPlay, act3);

        Assert.True(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 1100, out var a4, out var act4));
        Assert.Equal(4, a4);
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.NudgePositionThenPlay, act4);

        Assert.False(tracker.ShouldNudge(false, true, MediaPlaybackState.Paused, 2000, out _, out _));

        // 1) PauseThenPlay 执行序列
        var steps = new System.Collections.Generic.List<string>();
        bool ran = await WinRtDolbyAudioBackend.ExecutePausedNudgeAsync(
            WinRtDolbyAudioBackend.PausedNudgeAction.PauseThenPlay,
            canSeek: true,
            currentSeconds: 10.0,
            fallbackTargetSeconds: 10.0,
            canContinue: () => true,
            rawPlay: () => steps.Add("play"),
            rawPause: () => steps.Add("pause"),
            seekAndPlay: s => steps.Add($"seek-and-play:{s:0.###}"),
            delayAsync: (ms, _) =>
            {
                steps.Add($"delay:{ms}");
                return System.Threading.Tasks.Task.CompletedTask;
            },
            cancellationToken: System.Threading.CancellationToken.None);
        Assert.True(ran);
        Assert.Equal(["pause", "delay:30", "play"], steps);

        // 2) NudgePositionThenPlay：片尾/正位置向回微调 15ms 不越界，且不额外在 Seek 在途盲调 rawPlay
        var nudgeSteps = new System.Collections.Generic.List<string>();
        bool nudged = await WinRtDolbyAudioBackend.ExecutePausedNudgeAsync(
            WinRtDolbyAudioBackend.PausedNudgeAction.NudgePositionThenPlay,
            canSeek: true,
            currentSeconds: 338.490,
            fallbackTargetSeconds: 338.490,
            canContinue: () => true,
            rawPlay: () => nudgeSteps.Add("play"),
            rawPause: () => nudgeSteps.Add("pause"),
            seekAndPlay: s => nudgeSteps.Add($"seek-and-play:{s:0.###}"),
            delayAsync: (ms, _) =>
            {
                nudgeSteps.Add($"delay:{ms}");
                return System.Threading.Tasks.Task.CompletedTask;
            },
            cancellationToken: System.Threading.CancellationToken.None);
        Assert.True(nudged);
        Assert.Equal(["pause", "delay:25", "seek-and-play:338.475"], nudgeSteps);

        // 3) 0 秒位置向前微调 15ms
        Assert.Equal(0.015, WinRtDolbyAudioBackend.ComputePositionNudgeTargetSeconds(0.0, 0.0), precision: 3);

        // 4) canContinue=false 时在让出后取消恢复
        var cancelledSteps = new System.Collections.Generic.List<string>();
        bool alive = true;
        bool cancelledOk = await WinRtDolbyAudioBackend.ExecutePausedNudgeAsync(
            WinRtDolbyAudioBackend.PausedNudgeAction.PauseThenPlay,
            canSeek: true,
            currentSeconds: 5.0,
            fallbackTargetSeconds: 5.0,
            canContinue: () => alive,
            rawPlay: () => cancelledSteps.Add("play"),
            rawPause: () => cancelledSteps.Add("pause"),
            seekAndPlay: _ => cancelledSteps.Add("seek-and-play"),
            delayAsync: (_, _) =>
            {
                alive = false;
                return System.Threading.Tasks.Task.CompletedTask;
            },
            cancellationToken: System.Threading.CancellationToken.None);
        Assert.False(cancelledOk);
        Assert.Equal(["pause"], cancelledSteps);

        // 5) 同步兜底恢复 ExecuteStalledPlayRecovery：attempt 1..2 为 PauseThenPlay，>=3 为 NudgePositionThenPlay
        var syncSteps = new System.Collections.Generic.List<string>();
        Assert.True(WinRtDolbyAudioBackend.ExecuteStalledPlayRecovery(
            attempt: 1,
            canSeek: true,
            currentSeconds: 20.0,
            fallbackTargetSeconds: 20.0,
            canContinue: () => true,
            rawPlay: () => syncSteps.Add("play"),
            rawPause: () => syncSteps.Add("pause"),
            seekAndPlay: s => syncSteps.Add($"seek-and-play:{s:0.###}"),
            sleep: ms => syncSteps.Add($"sleep:{ms}"),
            out var syncAction1));
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.PauseThenPlay, syncAction1);
        Assert.Equal(["pause", "sleep:30", "play"], syncSteps);

        syncSteps.Clear();
        Assert.True(WinRtDolbyAudioBackend.ExecuteStalledPlayRecovery(
            attempt: 3,
            canSeek: true,
            currentSeconds: 20.0,
            fallbackTargetSeconds: 20.0,
            canContinue: () => true,
            rawPlay: () => syncSteps.Add("play"),
            rawPause: () => syncSteps.Add("pause"),
            seekAndPlay: s => syncSteps.Add($"seek-and-play:{s:0.###}"),
            sleep: ms => syncSteps.Add($"sleep:{ms}"),
            out var syncAction3));
        Assert.Equal(WinRtDolbyAudioBackend.PausedNudgeAction.NudgePositionThenPlay, syncAction3);
        Assert.Equal(["pause", "sleep:25", "seek-and-play:19.985"], syncSteps);
    }

    [Fact]
    public void PlaybackStateMachine_TracksHasEnteredPlaying_AndResetsOnStop()
    {
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine();
        Assert.False(sm.HasEnteredPlaying);

        sm.OnPlaybackStateChanged(MediaPlaybackState.Buffering);
        Assert.False(sm.HasEnteredPlaying);

        sm.OnPlaybackStateChanged(MediaPlaybackState.Playing);
        Assert.True(sm.HasEnteredPlaying);

        sm.ResetForStop();
        Assert.False(sm.HasEnteredPlaying);

        sm.NoteObservedState(MediaPlaybackState.Playing);
        Assert.True(sm.HasEnteredPlaying);
        sm.ResetForStop();
        sm.OnSeekCompleted(MediaPlaybackState.Playing);
        Assert.True(sm.HasEnteredPlaying);
    }

    [Fact]
    public void ExternalPausedRecoveryTracker_RecoversSilentlyStalledDesiredPlayingWinRt_WithThresholdCooldownAndCap()
    {
        var tracker = new FlyleafPlayerEngine.ExternalPausedRecoveryTracker();

        // 1) bufferingFlag=false && desiredPlaying=true && isPausedOrStalled：600ms 阈值前保持安静
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(1_000, true, false, true, false, false, true).Action);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(1_599, true, false, true, false, false, true).Action);

        // 满 600ms：触发第 1 次兜底唤醒
        var d1 = tracker.Evaluate(1_600, true, false, true, false, false, true);
        Assert.Equal(FlyleafPlayerEngine.ExternalPausedRecoveryAction.RecoverStalledPlay, d1.Action);
        Assert.Equal(1, d1.Attempt);
        Assert.False(d1.LogExhausted);

        // 800ms 冷却内不重复触发
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(2_399, true, false, true, false, false, true).Action);

        // 第 2、3 次按冷却递进
        var d2 = tracker.Evaluate(2_400, true, false, true, false, false, true);
        Assert.Equal(FlyleafPlayerEngine.ExternalPausedRecoveryAction.RecoverStalledPlay, d2.Action);
        Assert.Equal(2, d2.Attempt);

        var d3 = tracker.Evaluate(3_200, true, false, true, false, false, true);
        Assert.Equal(FlyleafPlayerEngine.ExternalPausedRecoveryAction.RecoverStalledPlay, d3.Action);
        Assert.Equal(3, d3.Attempt);

        // 达上限 3 次后首次返回 LogExhausted=true，后续不再告警也不再重试
        var d4 = tracker.Evaluate(4_000, true, false, true, false, false, true);
        Assert.Equal(FlyleafPlayerEngine.ExternalPausedRecoveryAction.None, d4.Action);
        Assert.True(d4.LogExhausted);
        Assert.False(tracker.Evaluate(5_000, true, false, true, false, false, true).LogExhausted);

        // 稳定进入 Playing 满 1000ms 后复位预算
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(6_000, true, false, false, true, false, true).Action);
        Assert.Equal(3, tracker.StalledPlayRecoveries);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(7_000, true, false, false, true, false, true).Action);
        Assert.Equal(0, tracker.StalledPlayRecoveries);

        // 2) bufferingFlag=true：350ms 触发 RecoverStuckBuffering
        tracker.Reset();
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(10_000, true, false, true, false, true, false).Action);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(10_349, true, false, true, false, true, false).Action);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.RecoverStuckBuffering,
            tracker.Evaluate(10_350, true, false, true, false, true, false).Action);

        // 3) bufferingFlag=false && desiredPlaying=false：直接触发 AlignAndPlay 并受 500ms 冷却约束
        tracker.Reset();
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.AlignAndPlay,
            tracker.Evaluate(0, true, false, true, false, false, false).Action);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.None,
            tracker.Evaluate(499, true, false, true, false, false, false).Action);
        Assert.Equal(
            FlyleafPlayerEngine.ExternalPausedRecoveryAction.AlignAndPlay,
            tracker.Evaluate(500, true, false, true, false, false, false).Action);
    }

    [Theory]
    [InlineData(true, false, false, false, false, false, false, false, false)]
    [InlineData(false, false, false, false, false, false, false, false, true)]
    [InlineData(true, true, false, false, false, false, false, false, true)]
    [InlineData(true, false, true, false, false, false, false, false, true)]
    [InlineData(true, false, false, true, false, false, false, false, true)]
    [InlineData(true, false, false, false, true, false, false, false, true)]
    [InlineData(true, false, false, false, false, true, false, false, true)]
    [InlineData(true, false, false, false, false, false, true, false, true)]
    [InlineData(true, false, false, false, false, false, false, true, true)]
    public void ShouldDeferExternalRecovery_BlocksPrematureAudioDuringOpenOrSeek(
        bool playerIsPlaying,
        bool userPaused,
        bool playerIsBuffering,
        bool playerHasPendingSeeks,
        bool coldWakeInFlight,
        bool hasPendingSeekStart,
        bool videoSeekInFlight,
        bool awaitingFirstVideoFrame,
        bool expectedDefer)
    {
        Assert.Equal(
            expectedDefer,
            FlyleafPlayerEngine.ShouldDeferExternalRecovery(
                playerIsPlaying,
                userPaused,
                playerIsBuffering,
                playerHasPendingSeeks,
                coldWakeInFlight,
                hasPendingSeekStart,
                videoSeekInFlight,
                awaitingFirstVideoFrame));
    }

    [Theory]
    [InlineData(true, 1_000, 0, true, true)]        // 对齐中一律豁免
    [InlineData(false, 1_000, 3_000, false, true)]  // 起播宽限期内且未观测到推进：豁免
    [InlineData(false, 1_000, 3_000, true, false)]  // 已观测到真实推进：立即放行
    [InlineData(false, 3_000, 3_000, false, false)] // 宽限期已满：放行
    [InlineData(false, 5_000, 0, false, false)]     // 无宽限期且未对齐：放行
    public void ShouldDeferStallForExternalAudio_DefersDuringAligningOrStartupGraceWindow(
        bool externalAudioAligning,
        long nowTickMs,
        long graceUntilTickMs,
        bool hasObservedAdvance,
        bool expected)
    {
        Assert.Equal(
            expected,
            BiliDesk.Views.PlayerWindow.ShouldDeferStallForExternalAudio(
                externalAudioAligning,
                nowTickMs,
                graceUntilTickMs,
                hasObservedAdvance));
    }

    [Fact]
    public void ColdWakeSessionGate_EnforcesSingleFlightAndOwnership()
    {
        var gate = new WinRtDolbyAudioBackend.ColdWakeSessionGate();
        Assert.False(gate.IsActive);
        Assert.Equal(0, gate.CurrentGeneration);

        Assert.True(gate.TryEnter(out var gen1));
        Assert.True(gate.IsActive);
        Assert.Equal(gen1, gate.CurrentGeneration);
        Assert.True(gate.IsOwner(gen1));
        Assert.False(gate.IsOwner(gen1 + 1));

        // 并发重入必须被单飞门控拒绝
        Assert.False(gate.TryEnter(out var rejected));
        Assert.Equal(0, rejected);
        Assert.True(gate.IsOwner(gen1));

        // 非持有者不得退出
        Assert.False(gate.TryExit(gen1 + 1));
        Assert.True(gate.IsActive);

        // 持有者退出后可重新进入并分配递增代次
        Assert.True(gate.TryExit(gen1));
        Assert.False(gate.IsActive);
        Assert.False(gate.IsOwner(gen1));

        Assert.True(gate.TryEnter(out var gen2));
        Assert.True(gen2 > gen1);
        Assert.True(gate.IsOwner(gen2));
        Assert.True(gate.TryExit(gen2));
    }

    [Fact]
    public void PlaybackStateMachine_SeekGeneration_IgnoresStaleCallbackAfterTimeoutDispatch()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);
        sm.RequestPlay(out _);

        long target1 = TimeSpan.FromSeconds(10).Ticks;
        long target2 = TimeSpan.FromSeconds(60).Ticks;

        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(target1, out var gen1));
        Assert.Equal(gen1, sm.ActiveSeekGeneration);

        // 超过在途超时后发起新 Seek -> 递增代次并登记 superseded 计数
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks + 1;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.TimeoutDispatch, sm.RequestSeek(target2, out var gen2));
        Assert.True(gen2 > gen1);
        Assert.Equal(1, sm.SupersededSeekCount);

        // 旧 Seek 携带显式旧代次 -> 直接忽略
        var staleByGen = sm.OnSeekCompleted(MediaPlaybackState.Paused, completedGeneration: gen1);
        Assert.True(staleByGen.IsStale);
        Assert.False(staleByGen.NotifyClockSeekCompleted);
        Assert.True(sm.SeekInFlight);

        // 旧 Seek 无代次回调但位置远偏离当前目标(10s vs 60s) -> 视为陈旧回调忽略并扣减 superseded 计数
        var staleByPos = sm.OnSeekCompleted(MediaPlaybackState.Paused, completedGeneration: null, actualPositionTicks: target1);
        Assert.True(staleByPos.IsStale);
        Assert.False(staleByPos.NotifyClockSeekCompleted);
        Assert.True(sm.SeekInFlight);
        Assert.Equal(0, sm.SupersededSeekCount);

        // 当前代次回调抵达 -> 正常完成并通知时钟
        var current = sm.OnSeekCompleted(MediaPlaybackState.Playing, completedGeneration: gen2, actualPositionTicks: target2);
        Assert.False(current.IsStale);
        Assert.True(current.NotifyClockSeekCompleted);
        Assert.False(sm.SeekInFlight);

        // 再次晚到的无在途回调 -> 忽略
        var orphan = sm.OnSeekCompleted(MediaPlaybackState.Paused);
        Assert.True(orphan.IsStale);
        Assert.False(orphan.ShouldRetryPlay);

        // MarkSeekDispatchFailed 校验代次：旧代次失败不得清掉当前在途 Seek
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(80).Ticks, out var gen3));
        Assert.True(sm.RequestPlay(out bool seekingGen3));
        Assert.True(seekingGen3);
        Assert.False(sm.MarkSeekDispatchFailed(expectedGeneration: gen2));
        Assert.True(sm.SeekInFlight);
        Assert.True(sm.MarkSeekDispatchFailed(expectedGeneration: gen3));
        Assert.False(sm.SeekInFlight);
    }

    [Fact]
    public void PlaybackStateMachine_SeekStallNudge_SuppressesCompetingDeferredPlayAndStateRetry()
    {
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine();
        Assert.True(sm.RequestPlay(out _));
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(30).Ticks, out var gen));
        Assert.True(sm.RequestPlay(out bool isSeeking));
        Assert.True(isSeeking);

        // 错误代次不能开启卡滞刷新门控
        Assert.False(sm.TryBeginSeekStallNudge(gen + 1));
        Assert.True(sm.TryBeginSeekStallNudge(gen));
        Assert.True(sm.PrewarmInternalPauseActive);

        // 门控期间的 SeekCompleted 必须清理在途并通知时钟，但不得派发 deferredPlay 或重试
        var seekDone = sm.OnSeekCompleted(MediaPlaybackState.Paused, completedGeneration: gen);
        Assert.False(seekDone.IsStale);
        Assert.True(seekDone.NotifyClockSeekCompleted);
        Assert.False(seekDone.ShouldResumeDeferredPlay);
        Assert.False(seekDone.ShouldRetryPlay);
        Assert.False(sm.SeekInFlight);

        // 门控期间的 PlaybackStateChanged(Paused) / BufferingEnded(Paused) 也不得抢发 Play
        Assert.False(sm.OnPlaybackStateChanged(MediaPlaybackState.Paused).ShouldRetryPlay);
        Assert.False(sm.OnBufferingEnded(MediaPlaybackState.Paused).ShouldRetryPlay);

        // 未被取消且当前仍处于 Paused -> 由 EndSeekStallNudge 放行单次恢复
        Assert.True(sm.EndSeekStallNudge(gen, aborted: false));
        Assert.False(sm.PrewarmInternalPauseActive);

        // 若期间已取消或用户暂停 -> 禁止恢复
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(40).Ticks, out var gen2));
        Assert.True(sm.TryBeginSeekStallNudge(gen2));
        Assert.False(sm.EndSeekStallNudge(gen2, aborted: true));
        Assert.False(sm.PrewarmInternalPauseActive);

        Assert.True(sm.TryBeginSeekStallNudge(gen2));
        sm.RequestPause();
        Assert.False(sm.EndSeekStallNudge(gen2, aborted: false));
    }

    [Fact]
    public async System.Threading.Tasks.Task ExecuteColdStartWarmPlayAsync_CallsOnAbortPauseOnCancelTimeoutAndCannotSeek()
    {
        // 1) 取消早退：必须调用 onAbortPause 同步 DesiredPlaying=false，并回调 onSeekDispatched=false
        using var cts = new System.Threading.CancellationTokenSource();
        int abortPauseCalls = 0;
        int seekDispatchedCalls = 0;
        bool desired = true;
        bool cancelledOk = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: true,
            targetSeconds: 120.0,
            canSeekProvider: () => true,
            readState: () => MediaPlaybackState.Paused,
            readPositionTicks: () => 0,
            readSeekInFlight: () => false,
            readDesiredPlaying: () => desired,
            shouldContinue: () => true,
            play: () => desired = true,
            rawPlay: () => { },
            rawPause: () => { },
            seek: _ => { },
            nowMsProvider: () => 0,
            delayAsync: (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return System.Threading.Tasks.Task.CompletedTask;
            },
            log: null,
            timeout: TimeSpan.FromMilliseconds(500),
            cancellationToken: cts.Token,
            onAbortPause: () => { abortPauseCalls++; desired = false; },
            onSeekDispatched: () => seekDispatchedCalls++);

        Assert.False(cancelledOk);
        Assert.False(desired);
        Assert.Equal(1, abortPauseCalls);
        Assert.Equal(0, seekDispatchedCalls);

        // 2) 会话不可 Seek 早退：同样调用 onAbortPause
        abortPauseCalls = 0;
        desired = true;
        long nowMs = 0;
        bool noSeekOk = await WinRtDolbyAudioBackend.ExecuteColdStartWarmPlayAsync(
            isColdStart: true,
            targetSeconds: 60.0,
            canSeekProvider: () => false,
            readState: () => MediaPlaybackState.Playing,
            readPositionTicks: () => 0,
            readSeekInFlight: () => false,
            readDesiredPlaying: () => desired,
            shouldContinue: () => true,
            play: () => desired = true,
            rawPlay: () => { },
            rawPause: () => { },
            seek: _ => { },
            nowMsProvider: () => nowMs,
            delayAsync: (ms, _) => { nowMs += ms; return System.Threading.Tasks.Task.CompletedTask; },
            log: null,
            timeout: TimeSpan.FromMilliseconds(500),
            cancellationToken: System.Threading.CancellationToken.None,
            onAbortPause: () => { abortPauseCalls++; desired = false; });

        Assert.False(noSeekOk);
        Assert.False(desired);
        Assert.Equal(1, abortPauseCalls);
    }

    [Fact]
    public void RouteARecoveryRebuildPolicy_AppliesExponentialBackoffAndCapsAtThreeAttempts()
    {
        // 第 1 次立即允许
        Assert.True(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 0, nowMs: 1_000, lastAttemptMs: 0));
        // 第 2 次退避 250ms
        Assert.False(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 1, nowMs: 1_249, lastAttemptMs: 1_000));
        Assert.True(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 1, nowMs: 1_250, lastAttemptMs: 1_000));
        // 第 3 次退避 500ms
        Assert.False(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 2, nowMs: 1_749, lastAttemptMs: 1_250));
        Assert.True(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 2, nowMs: 1_750, lastAttemptMs: 1_250));
        // 达到上限 3 次后不再重建
        Assert.False(FlyleafPlayerEngine.ShouldAttemptRouteARecoveryRebuild(attempts: 3, nowMs: 100_000, lastAttemptMs: 1_750));
    }

    [Fact]
    public void BeginExternalAudioStartupGrace_ResetsAdvanceAndBaseline()
    {
        BiliDesk.Views.PlayerWindow.BeginExternalAudioStartupGrace(
            nowTickMs: 10_000,
            out var graceUntil,
            out var hasObservedAdvance,
            out var baselineMs);

        Assert.Equal(10_000 + BiliDesk.Views.PlayerWindow.ExternalAudioStartupGraceMs, graceUntil);
        Assert.False(hasObservedAdvance);
        Assert.Equal(-1, baselineMs);
    }

    [Fact]
    public void UpdatePlaybackAdvanceTracking_LowersBaselineOnBackwardSeekAndDetectsAdvance()
    {
        long baseline = -1;
        bool advanced = false;

        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(5_000, ref baseline, ref advanced);
        Assert.Equal(5_000, baseline);
        Assert.False(advanced);

        // 回退 Seek 或起播瞬态跳变：下调更新基线，避免推进判断卡死
        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(1_200, ref baseline, ref advanced);
        Assert.Equal(1_200, baseline);
        Assert.False(advanced);

        // 推进不足阈值仍为 false
        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(1_250, ref baseline, ref advanced);
        Assert.False(advanced);

        // 推进达到 60ms 阈值后置为 true
        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(1_260, ref baseline, ref advanced);
        Assert.True(advanced);
    }

    [Fact]
    public void FormatEffectiveAudioRouteStatus_PreservesSwitchingAndRebuildingSuffix()
    {
        Assert.Equal("杜比全景声 · 切换中…", BiliDesk.Views.PlayerWindow.FormatEffectiveAudioRouteStatus("杜比全景声", false, true, 30250));
        Assert.Equal("杜比全景声 · 重建中…", BiliDesk.Views.PlayerWindow.FormatEffectiveAudioRouteStatus("杜比全景声", true, true, 30250));
        Assert.Equal("切换中…", BiliDesk.Views.PlayerWindow.FormatEffectiveAudioRouteStatus("", false, true, 30250));
        Assert.Equal("音轨重建中…", BiliDesk.Views.PlayerWindow.FormatEffectiveAudioRouteStatus("", true, false, 0));
        Assert.Equal("XAudio2", BiliDesk.Views.PlayerWindow.FormatEffectiveAudioRouteStatus("XAudio2", false, false, 0));
    }

    [Fact]
    public void LostSeekCompleted_WithoutNewSeek_AutoExpiresAfter4Seconds_NotifiesClockAndResumesPlay()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider { Position = TimeSpan.FromSeconds(10), IsPlaying = false };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };
        int expiryCount = 0;
        int resumeCount = 0;

        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(
            () => qpc,
            expiry =>
            {
                expiryCount++;
                if (expiry.NotifyClockSeekCompleted)
                    clock.NotifySeekCompleted();
                if (expiry.ShouldResumePlay)
                    resumeCount++;
            });

        // 1) 发起 Seek 并请求播放（此时被暂缓）
        long targetTicks = TimeSpan.FromSeconds(60).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(targetTicks));
        clock.NotifySeek(targetTicks);
        Assert.True(sm.RequestPlay(out bool isSeeking));
        Assert.True(isSeeking);
        Assert.Equal(targetTicks, clock.GetPositionTicks());

        // 2) 未满 4s：保持 SeekInFlight，不触发过期
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks - 1;
        Assert.True(sm.SeekInFlight);
        Assert.False(sm.TryExpireSeekTimeout().Expired);
        Assert.Equal(0, expiryCount);
        Assert.Equal(0, resumeCount);

        // 3) 达到 4s 且无新 Seek：读取 SeekInFlight 自动过期、通知时钟解除屏蔽并补发一次 Play
        qpc += 1;
        provider.Position = TimeSpan.FromSeconds(60);
        Assert.False(sm.SeekInFlight);
        Assert.Equal(1, expiryCount);
        Assert.Equal(1, resumeCount);
        Assert.Equal(targetTicks, clock.GetPositionTicks());

        // 4) 严格幂等：重复读取 SeekInFlight 或调用 TryExpireSeekTimeout 不再触发回调
        Assert.False(sm.SeekInFlight);
        Assert.False(sm.TryExpireSeekTimeout().Expired);
        Assert.Equal(1, expiryCount);
        Assert.Equal(1, resumeCount);

        // 5) 用户暂停态下过期：仅通知时钟解除屏蔽，不补发 Play
        Assert.True(sm.RequestPause());
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(90).Ticks));
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks;
        Assert.False(sm.SeekInFlight);
        Assert.Equal(2, expiryCount);
        Assert.Equal(1, resumeCount);

        // 6) 超时后调用 RequestPlay：先清理过期 Seek（isSeeking == false），通知时钟但不重复置 ShouldResumePlay
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(120).Ticks));
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks;
        Assert.True(sm.RequestPlay(out bool seekingAfterExpiry));
        Assert.False(seekingAfterExpiry);
        Assert.False(sm.SeekInFlight);
        Assert.Equal(3, expiryCount);
        Assert.Equal(1, resumeCount);
    }

    [Fact]
    public void ForceExpireSeek_ClearsMatchingGenerationBefore4sDeadline_AndAllowsNextSeekAndPlay()
    {
        long qpc = 0;
        var expiries = new System.Collections.Generic.List<WinRtDolbyAudioBackend.PlaybackStateMachine.SeekTimeoutExpiryResult>();
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc, expiries.Add);

        long target1 = TimeSpan.FromSeconds(30).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(target1, out var gen1));
        Assert.True(sm.RequestPlay(out bool seekingBefore));
        Assert.True(seekingBefore);

        // 2.5s（尚未到达 4s 截止时间）
        qpc += TimeSpan.FromMilliseconds(2_500).Ticks;
        Assert.True(sm.SeekInFlight);

        // 错误代次必须被忽略
        Assert.False(sm.ForceExpireSeek(gen1 + 99).Expired);
        Assert.True(sm.SeekInFlight);
        Assert.Empty(expiries);

        // 匹配代次强制清理在途 Seek 并触发过期回调
        var expired = sm.ForceExpireSeek(gen1);
        Assert.True(expired.Expired);
        Assert.True(expired.NotifyClockSeekCompleted);
        Assert.True(expired.ShouldResumePlay);
        Assert.Null(expired.CoalescedTargetTicks);
        Assert.False(sm.SeekInFlight);
        Assert.Single(expiries);

        // 清理后后续 RequestPlay 不再被卡在 seeking，后续 RequestSeek 可直接 Dispatch
        Assert.True(sm.RequestPlay(out bool seekingAfter));
        Assert.False(seekingAfter);
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(40).Ticks, out var genA));

        // 存在合并目标时，ForceExpireSeek 回传 CoalescedTargetTicks 与新代次而不清空 pending 目标
        long coalescedTarget = TimeSpan.FromSeconds(55).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Coalesce, sm.RequestSeek(coalescedTarget));
        var coalescedExpired = sm.ForceExpireSeek(genA);
        Assert.True(coalescedExpired.Expired);
        Assert.False(coalescedExpired.NotifyClockSeekCompleted);
        Assert.False(coalescedExpired.ShouldResumePlay);
        Assert.Equal(coalescedTarget, coalescedExpired.CoalescedTargetTicks);
        Assert.True(coalescedExpired.DispatchedGeneration > genA);
        Assert.Null(sm.PendingSeekTargetTicks);
        Assert.True(sm.SeekInFlight);
    }

    [Fact]
    public void TryExpireSeekTimeout_PreservesAndDispatchesCoalescedPendingSeekTarget()
    {
        long qpc = 0;
        var expiries = new System.Collections.Generic.List<WinRtDolbyAudioBackend.PlaybackStateMachine.SeekTimeoutExpiryResult>();
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc, expiries.Add);
        sm.RequestPlay(out _);

        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(30).Ticks, out var gen1));
        long coalescedTarget = TimeSpan.FromSeconds(75).Ticks;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Coalesce, sm.RequestSeek(coalescedTarget));
        Assert.Equal(coalescedTarget, sm.PendingSeekTargetTicks);

        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks;
        var expired = sm.TryExpireSeekTimeout();
        Assert.True(expired.Expired);
        Assert.Equal(coalescedTarget, expired.CoalescedTargetTicks);
        Assert.True(expired.DispatchedGeneration > gen1);
        Assert.False(expired.NotifyClockSeekCompleted);
        Assert.False(expired.ShouldResumePlay);
        Assert.Null(sm.PendingSeekTargetTicks);
        Assert.True(sm.SeekInFlight);
        Assert.Single(expiries);

        // 新代次正常完成清理
        var completed = sm.OnSeekCompleted(MediaPlaybackState.Playing, completedGeneration: expired.DispatchedGeneration, actualPositionTicks: coalescedTarget);
        Assert.False(completed.IsStale);
        Assert.True(completed.NotifyClockSeekCompleted);
        Assert.False(sm.SeekInFlight);
    }

    [Theory]
    [InlineData(150, 70, 75)]       // 0.15s: epsilon = min(250ms, 75ms) = 75ms -> min=75ms
    [InlineData(1_000, 740, 750)]   // 1.0s:  epsilon = 250ms -> min=750ms
    [InlineData(2_000, 1_740, 1_750)] // 2.0s: epsilon = 250ms -> min=1750ms
    public void PrewarmProgressTracker_GuardsShortTargetsBetween50msAnd2s(int targetMs, int belowMs, int acceptedMs)
    {
        WinRtDolbyAudioBackend.PrewarmProgressTracker tracker = default;
        long target = TimeSpan.FromMilliseconds(targetMs).Ticks;

        Assert.False(tracker.Evaluate(false, MediaPlaybackState.Playing, TimeSpan.FromMilliseconds(belowMs).Ticks, target));
        Assert.False(tracker.HasBaseline);

        Assert.False(tracker.Evaluate(false, MediaPlaybackState.Playing, TimeSpan.FromMilliseconds(acceptedMs).Ticks, target));
        Assert.True(tracker.HasBaseline);

        Assert.True(tracker.Evaluate(false, MediaPlaybackState.Playing, TimeSpan.FromMilliseconds(acceptedMs + 15).Ticks, target));

        // <= 50ms 目标允许直接从 0 建立基线
        WinRtDolbyAudioBackend.PrewarmProgressTracker tinyTracker = default;
        long tinyTarget = TimeSpan.FromMilliseconds(50).Ticks;
        Assert.False(tinyTracker.Evaluate(false, MediaPlaybackState.Playing, 0, tinyTarget));
        Assert.True(tinyTracker.HasBaseline);
        Assert.True(tinyTracker.Evaluate(false, MediaPlaybackState.Playing, TimeSpan.FromMilliseconds(15).Ticks, tinyTarget));
    }

    [Fact]
    public void EndSeekStallNudge_GenerationChangedDuringDelay_ArmsDeferredPlayAndReturnsTrue()
    {
        long qpc = 0;
        var sm = new WinRtDolbyAudioBackend.PlaybackStateMachine(() => qpc);
        Assert.True(sm.RequestPlay(out _));
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.Dispatch, sm.RequestSeek(TimeSpan.FromSeconds(30).Ticks, out var gen1));
        Assert.True(sm.TryBeginSeekStallNudge(gen1));
        Assert.True(sm.PrewarmInternalPauseActive);

        // 模拟 delay(30) 期间旧 Seek 超时并派发新代次 gen2
        qpc += WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks + 1;
        Assert.Equal(WinRtDolbyAudioBackend.SeekRequestAction.TimeoutDispatch, sm.RequestSeek(TimeSpan.FromSeconds(60).Ticks, out var gen2));
        Assert.True(gen2 > gen1);

        Assert.True(sm.EndSeekStallNudge(gen1, aborted: false));
        Assert.False(sm.PrewarmInternalPauseActive);

        var completed = sm.OnSeekCompleted(MediaPlaybackState.Paused, completedGeneration: gen2, actualPositionTicks: TimeSpan.FromSeconds(60).Ticks);
        Assert.False(completed.IsStale);
        Assert.True(completed.ShouldResumeDeferredPlay);
    }

    [Fact]
    public void UpdatePlaybackAdvanceTracking_IgnoresTransientZeroSamplesForNonZeroExpectedStart()
    {
        long baseline = -1;
        bool advanced = false;

        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(0, ref baseline, ref advanced, expectedStartMs: 30_000);
        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(50, ref baseline, ref advanced, expectedStartMs: 30_000);
        Assert.Equal(-1, baseline);
        Assert.False(advanced);

        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(30_000, ref baseline, ref advanced, expectedStartMs: 30_000);
        Assert.Equal(30_000, baseline);
        Assert.False(advanced);

        BiliDesk.Views.PlayerWindow.UpdatePlaybackAdvanceTracking(30_060, ref baseline, ref advanced, expectedStartMs: 30_000);
        Assert.True(advanced);
    }

    [Fact]
    public void ShouldDeferStallForExternalAudio_CapsAligningDeferralAtMaxDuration()
    {
        long aligningSince = -1;
        long start = 10_000;
        long maxDefer = BiliDesk.Views.PlayerWindow.MaxExternalAudioAlignDeferMs;

        Assert.True(BiliDesk.Views.PlayerWindow.ShouldDeferStallForExternalAudio(
            true, start, 0, true, ref aligningSince));
        Assert.Equal(start, aligningSince);

        Assert.True(BiliDesk.Views.PlayerWindow.ShouldDeferStallForExternalAudio(
            true, start + maxDefer - 1, 0, true, ref aligningSince));

        // 达到硬封顶 8s 后停止延缓
        Assert.False(BiliDesk.Views.PlayerWindow.ShouldDeferStallForExternalAudio(
            true, start + maxDefer, 0, true, ref aligningSince));

        // 退出对齐状态后复位起始时间戳
        Assert.False(BiliDesk.Views.PlayerWindow.ShouldDeferStallForExternalAudio(
            false, start + maxDefer + 100, 0, true, ref aligningSince));
        Assert.Equal(-1, aligningSince);
    }
}
