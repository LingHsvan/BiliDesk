using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播完后跳转防重闸门（<c>_seekAfterEndedGuard</c>）生命周期测试。
/// 覆盖 Flyleaf <c>skipPostOpenSeek == true</c> 重启复位、非后置 seek 残留复位，
/// 以及重建/未起播窗口的同一次点击双事件防重拦截。
/// </summary>
public class SeekAfterEndedGuardPolicyTests
{
    [Fact]
    public void FlyleafSkipPostOpenSeek_重启收尾时复位闸门且后续跳转放行()
    {
        var guardActive = true;
        var ended = false;
        var anchorMs = 180_000L;
        var displayedMs = 180_000L;

        // 模拟 OnEnginePlaybackRestart: resumeByStartTime && Flyleaf -> skipPostOpenSeek=true, willResumeSeek=false
        var shouldReset = SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
            willResumeSeek: false,
            skipPostOpenSeek: true,
            seekAfterEndedGuard: guardActive,
            ended: ended);

        Assert.True(shouldReset);
        if (shouldReset)
        {
            guardActive = false;
            ended = false;
            anchorMs = -1;
            displayedMs = -1;
        }

        Assert.False(guardActive);
        Assert.False(ended);
        Assert.Equal(-1, anchorMs);
        Assert.Equal(-1, displayedMs);

        // 重启复位后，Playing 态下的后续跳转正常放行
        var decision = SeekAfterEndedGuardPolicy.Evaluate(
            guardActive: guardActive,
            ended: ended,
            rebuildInFlight: false,
            hasPendingResume: false,
            isPlaying: true);
        Assert.Equal(SeekAfterEndedGuardDecision.Allow, decision);
    }

    [Fact]
    public void FlyleafSkipPostOpenSeek_即使原本未置闸门也要复位瞬时基线()
    {
        Assert.True(SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
            willResumeSeek: false,
            skipPostOpenSeek: true,
            seekAfterEndedGuard: false,
            ended: false));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void 非SkipPostOpenSeek且无后置Seek时_只要残留闸门或Ended就必须复位(
        bool seekAfterEndedGuard,
        bool ended)
    {
        Assert.True(SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
            willResumeSeek: false,
            skipPostOpenSeek: false,
            seekAfterEndedGuard: seekAfterEndedGuard,
            ended: ended));
    }

    [Fact]
    public void 将走MarkSeekIssued或普通暂停恢复时_不由Restart提前复位()
    {
        // willResumeSeek == true：由后续 MarkSeekIssued 负责统一复位
        Assert.False(SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
            willResumeSeek: true,
            skipPostOpenSeek: false,
            seekAfterEndedGuard: true,
            ended: true));

        // 普通暂停恢复：无 skipPostOpenSeek、无残留闸门、未播完
        Assert.False(SeekAfterEndedGuardPolicy.ShouldResetOnPlaybackRestart(
            willResumeSeek: false,
            skipPostOpenSeek: false,
            seekAfterEndedGuard: false,
            ended: false));
    }

    [Theory]
    [InlineData(true, false, false, false)]   // 仍处于 _ended
    [InlineData(true, true, true, false)]     // 处于 _ended 且 rebuildInFlight
    [InlineData(false, true, true, false)]    // 同步 prefix 已清 _ended，仍在 rebuildInFlight
    [InlineData(false, false, true, false)]   // PlayMedia 已返回，等待 PlaybackRestart 消费 _resumeAfterSwitchMs
    [InlineData(false, false, true, true)]    // 快照先翻 Playing 但 PlaybackRestart 尚未消费 _resumeAfterSwitchMs
    [InlineData(false, false, false, false)]  // target=0 且引擎仍在 Opening/Buffering，尚未进入 Playing
    public void 未进入Playing或仍在播完重建窗口时_重复跳转必须被拦截(
        bool ended,
        bool rebuildInFlight,
        bool hasPendingResume,
        bool isPlaying)
    {
        var decision = SeekAfterEndedGuardPolicy.Evaluate(
            guardActive: true,
            ended: ended,
            rebuildInFlight: rebuildInFlight,
            hasPendingResume: hasPendingResume,
            isPlaying: isPlaying);

        Assert.Equal(SeekAfterEndedGuardDecision.BlockDuplicate, decision);
    }

    [Fact]
    public void 新流已稳定进入Playing且不在重建窗口时_清除陈旧闸门并放行()
    {
        var decision = SeekAfterEndedGuardPolicy.Evaluate(
            guardActive: true,
            ended: false,
            rebuildInFlight: false,
            hasPendingResume: false,
            isPlaying: true);

        Assert.Equal(SeekAfterEndedGuardDecision.ClearStaleAndAllow, decision);
    }

    [Fact]
    public void 闸门未置位时_无论状态均不由此闸门拦截()
    {
        Assert.Equal(
            SeekAfterEndedGuardDecision.Allow,
            SeekAfterEndedGuardPolicy.Evaluate(
                guardActive: false,
                ended: true,
                rebuildInFlight: true,
                hasPendingResume: true,
                isPlaying: false));
    }
}
