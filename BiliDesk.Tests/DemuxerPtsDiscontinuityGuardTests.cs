using FlyleafLib.MediaFramework.MediaDemuxer;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖 fMP4/mov 回跳后分片边界沿 sidx / index_entries 误跳回高位历史索引的纯逻辑保护测试。
/// </summary>
public class DemuxerPtsDiscontinuityGuardTests
{
    private const long Ms = 10_000L;

    [Fact]
    public void SequentialPlayback_WithBFrameReorder_NeverTriggersRecovery()
    {
        DemuxerPtsDiscontinuityGuard guard = default;
        long[] ptsMs = [0, 166, 83, 41, 125, 333, 250, 208, 291, 499, 416, 375, 458, 5000, 5041];
        foreach (var ms in ptsMs)
        {
            var decision = guard.Evaluate(ms * Ms, 41 * Ms, isLive: false);
            Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, decision.Action);
        }

        // B 帧小幅回退不得拉低锚点 PTS
        Assert.True(guard.LastPtsTicks >= 5041 * Ms);
        Assert.Equal(0, guard.RecoveryCount);
    }

    [Fact]
    public void ExplicitSeek_ExemptsFirstPacket_BothForwardAndBackward()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        // 顺序播到 5s
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(0, 41 * Ms, isLive: false).Action);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(5_000 * Ms, 41 * Ms, isLive: false).Action);

        // 合法前向 Seek 到 145.041s -> 首包绝不触发
        guard.OnSeek(145_041 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 41 * Ms, isLive: false).Action);
        Assert.False(guard.HasBackwardSeekBelowHighWater);

        // 合法回跳到 35.041s -> 首包绝不触发，且标记存在高位历史索引
        guard.OnSeek(35_041 * Ms);
        Assert.True(guard.HasBackwardSeekBelowHighWater);
        Assert.Equal(145_041 * Ms, guard.HighWaterPtsTicks);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(35_000 * Ms, 41 * Ms, isLive: false).Action);
        Assert.Equal(0, guard.RecoveryCount);
    }

    private static void FeedSequential(ref DemuxerPtsDiscontinuityGuard guard, long startMs, long endMs, long stepMs)
    {
        for (long ms = startMs; ms < endMs; ms += stepMs)
        {
            var d = guard.Evaluate(ms * Ms, stepMs * Ms, isLive: false);
            Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, d.Action);
        }
        var last = guard.Evaluate(endMs * Ms, stepMs * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, last.Action);
    }

    [Fact]
    public void BackwardSeek145To35_JumpAt39954MsTo145s_RecoversTo40s_AndContinuesForSubsequentFragments()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        // 先跳 145s 并读包建立高位索引
        guard.OnSeek(145_041 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false).Action);

        // 回跳 35.041s，连续播放 1 个 5s 分片至 39.954s
        guard.OnSeek(35_041 * Ms);
        FeedSequential(ref guard, 35_000, 39_954, 42);

        // 下一包无 Seek 直接跳到 145.000s -> 精准触发 RecoverSeek，目标 ~40s
        var rec1 = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec1.Action);
        Assert.InRange(rec1.ExpectedNextPtsTicks, 39_990 * Ms, 40_010 * Ms);
        Assert.InRange(rec1.SeekTargetTicks, 40_000 * Ms, 40_100 * Ms);
        Assert.Equal(1, guard.RecoveryCount);

        // 模拟 mov_seek_fragment 成功加载 40s 新分片并播至 44.954s
        FeedSequential(ref guard, 40_000, 44_954, 42);
        Assert.True(guard.HasBackwardSeekBelowHighWater);

        // 45s 边界再次跳回 145s -> 继续恢复到 ~45s
        var rec2 = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec2.Action);
        Assert.InRange(rec2.SeekTargetTicks, 45_000 * Ms, 45_100 * Ms);
        Assert.Equal(2, guard.RecoveryCount);
    }

    [Fact]
    public void BackwardSeek35To25_JumpAt29958MsTo35s_RecoversTo30s()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        guard.OnSeek(35_041 * Ms);
        guard.Evaluate(35_000 * Ms, 42 * Ms, isLive: false);

        guard.OnSeek(25_041 * Ms);
        FeedSequential(ref guard, 25_000, 29_958, 42);

        var decision = guard.Evaluate(35_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, decision.Action);
        Assert.InRange(decision.ExpectedNextPtsTicks, 29_995 * Ms, 30_005 * Ms);
        Assert.InRange(decision.SeekTargetTicks, 30_000 * Ms, 30_100 * Ms);
    }

    [Fact]
    public void HighWaterSeekWithoutPacketRead_StillTriggersRecoveryAfterBackwardSeek()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        // 仅 Seek 到 145s（尚未读包就立刻回跳 35s），mov_seek_fragment 已污染 index_entries
        guard.OnSeek(145_041 * Ms);
        guard.OnSeek(35_041 * Ms);
        Assert.True(guard.HasBackwardSeekBelowHighWater);
        Assert.Equal(145_041 * Ms, guard.HighWaterPtsTicks);

        FeedSequential(ref guard, 35_000, 39_954, 42);

        var decision = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, decision.Action);
        Assert.InRange(decision.SeekTargetTicks, 40_000 * Ms, 40_100 * Ms);
    }

    [Fact]
    public void AudioOnlyFragmentJump_SetsExactBoundaryBetweenLastPtsAndNextFragment()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        guard.OnSeek(120_000 * Ms);
        guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false);

        guard.OnSeek(35_000 * Ms);
        FeedSequential(ref guard, 35_000, 39_979, 21);

        var decision = guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, decision.Action);
        Assert.True(decision.ExactBoundaryTicks > 39_979 * Ms);
        Assert.True(decision.ExactBoundaryTicks < 40_000 * Ms);
        Assert.InRange(decision.SeekTargetTicks, 40_000 * Ms, 40_100 * Ms);
    }

    [Fact]
    public void RealTimelineHole_TriesOnceAndNeverLoops()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        guard.OnSeek(145_000 * Ms);
        guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        guard.OnSeek(35_000 * Ms);
        FeedSequential(ref guard, 35_000, 39_954, 42);

        // 1) 恢复后仍返回 145s -> 视为真实时间轴空洞，放行且不死循环
        var first = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, first.Action);
        var second = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, second.Action);
        Assert.Equal(1, guard.RecoveryCount);

        // 2) 若 SeekFlags.Backward 倒回旧分片 -> 返回 SkipRewoundToForward 指向原跳变位置且不再次 RecoverSeek
        guard.Reset();
        guard.OnSeek(145_000 * Ms);
        guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        guard.OnSeek(35_000 * Ms);
        FeedSequential(ref guard, 35_000, 39_954, 42);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false).Action);
        var rewound = guard.Evaluate(35_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.SkipRewoundToForward, rewound.Action);
        Assert.Equal(145_000 * Ms, rewound.SeekTargetTicks);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false).Action);
        Assert.Equal(1, guard.RecoveryCount);

        // 3) 若底层 av_seek_frame 失败 -> AcceptAfterRecoveryFailure 推进锚点防止循环
        guard.Reset();
        guard.OnSeek(145_000 * Ms);
        guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        guard.OnSeek(35_000 * Ms);
        FeedSequential(ref guard, 35_000, 39_954, 42);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false).Action);
        guard.AcceptAfterRecoveryFailure(145_000 * Ms, 42 * Ms);
        Assert.False(guard.RecoveryPending);
        Assert.Equal(145_000 * Ms, guard.LastPtsTicks);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_042 * Ms, 42 * Ms, isLive: false).Action);
    }

    [Fact]
    public void LiveStream_IsAlwaysExempted()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        guard.OnSeek(145_000 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: true).Action);
        guard.OnSeek(35_000 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(35_000 * Ms, 42 * Ms, isLive: true).Action);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(39_954 * Ms, 42 * Ms, isLive: true).Action);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: true).Action);
        Assert.Equal(0, guard.RecoveryCount);
    }

    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", true)]
    [InlineData("MOV,MP4,M4A,3GP,3G2,MJ2", true)]
    [InlineData("mp4", true)]
    [InlineData("Mp4", true)]
    [InlineData("mov", true)]
    [InlineData("Mov", true)]
    [InlineData("matroska,webm", false)]
    [InlineData("matroska", false)]
    [InlineData("webm", false)]
    [InlineData("mpegts", false)]
    [InlineData("flv", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void SupportsFragmentDiscontinuityRecovery_OnlyAllowsMp4AndMovContainers(string? demuxerName, bool expected)
    {
        Assert.Equal(expected, Demuxer.SupportsFragmentDiscontinuityRecovery(demuxerName!));
    }

    [Fact]
    public void AudioExactBoundarySeekFailed_ResetsAnchorWithoutSpuriousRewindSkipOrLoop()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        guard.OnSeek(120_000 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false).Action);

        guard.OnSeek(35_000 * Ms);
        FeedSequential(ref guard, 35_000, 39_979, 21);

        var rec = guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec.Action);
        Assert.True(guard.RecoveryPending);
        Assert.Equal(1, guard.RecoveryCount);

        // 二次精确寻址失败：复位连续锚点与 recoveryPending，保留高位索引与已尝试标记
        guard.OnExactBoundarySeekFailed();
        Assert.False(guard.RecoveryPending);
        Assert.Equal(DemuxerPtsDiscontinuityGuard.NoPts, guard.LastPtsTicks);
        Assert.True(guard.HasBackwardSeekBelowHighWater);
        Assert.Equal(120_000 * Ms, guard.HighWaterPtsTicks);

        // 随后实际流若停在旧分片附近：直接 Accept 并重新锚定，绝不误触发 SkipRewoundToForward
        var afterFail = guard.Evaluate(35_000 * Ms, 21 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, afterFail.Action);
        Assert.Equal(35_000 * Ms, guard.LastPtsTicks);

        // 在同一锚点 (~40s) 内不再死循环重试，推进到下一分片 (~45s) 后仍可继续恢复
        FeedSequential(ref guard, 35_021, 39_979, 21);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false).Action);
        Assert.Equal(1, guard.RecoveryCount);

        guard.OnAnchorReset();
        FeedSequential(ref guard, 40_000, 44_979, 21);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, guard.Evaluate(120_000 * Ms, 21 * Ms, isLive: false).Action);
        Assert.Equal(2, guard.RecoveryCount);
    }

    [Fact]
    public void ShortFragmentsUnder1500Ms_ConsecutiveBoundaries_AllRecover_WhileStuckAnchorStillDeduplicates()
    {
        DemuxerPtsDiscontinuityGuard guard = default;

        // 建立高位历史索引 145s
        guard.OnSeek(145_000 * Ms);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false).Action);

        // 回跳到 35s
        guard.OnSeek(35_000 * Ms);

        // 第 1 个 1.0s 短分片: 35.0s..35.958s -> 跳 145s 触发第 1 次恢复 (~36.0s)
        FeedSequential(ref guard, 35_000, 35_958, 42);
        var rec1 = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec1.Action);
        Assert.InRange(rec1.SeekTargetTicks, 36_000 * Ms, 36_100 * Ms);
        Assert.Equal(1, guard.RecoveryCount);

        // 模拟恢复落地后继续播第 2 个 1.0s 短分片 (< 1.5s): 36.0s..36.958s -> 必须再次触发第 2 次恢复 (~37.0s)
        FeedSequential(ref guard, 36_000, 36_958, 42);
        var rec2 = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec2.Action);
        Assert.InRange(rec2.SeekTargetTicks, 37_000 * Ms, 37_100 * Ms);
        Assert.Equal(2, guard.RecoveryCount);

        // 模拟恢复落地后继续播第 3 个 0.5s 短分片 (< 1.5s): 37.0s..37.458s -> 必须再次触发第 3 次恢复 (~37.5s)
        FeedSequential(ref guard, 37_000, 37_458, 42);
        var rec3 = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.RecoverSeek, rec3.Action);
        Assert.InRange(rec3.SeekTargetTicks, 37_500 * Ms, 37_600 * Ms);
        Assert.Equal(3, guard.RecoveryCount);

        // 第 3 次恢复未能推进，下一包仍停在 145s -> 保留防死循环语义，直接 Accept
        var stuck = guard.Evaluate(145_000 * Ms, 42 * Ms, isLive: false);
        Assert.Equal(DemuxerPtsDiscontinuityAction.Accept, stuck.Action);
        Assert.Equal(3, guard.RecoveryCount);
    }
}
