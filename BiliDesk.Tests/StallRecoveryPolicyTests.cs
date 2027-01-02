using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「播放中途卡顿自愈」的决策规则(issue #81)。
///
/// 这里锁住的是**行为契约**: 什么时候只提示、什么时候真的重建 input、
/// 最多重建几次、以及"位置一动就把预算还回去"。真实时间轴由播放器 500ms 心跳驱动,
/// 所以测试里直接喂毫秒时间戳 —— 不需要真的等。
/// </summary>
public class StallRecoveryPolicyTests
{
    [Fact]
    public void 前六秒保持安静()
    {
        var p = new StallRecoveryPolicy();
        Assert.Equal(StallRecoveryAction.None, p.Tick(0, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.None, p.Tick(3_000, frozen: true, recoverable: true));
        Assert.Equal(StallRecoveryAction.None, p.Tick(5_999, frozen: true, recoverable: true));
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 六秒开始提示_十秒才重建()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);

        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(StallRecoveryPolicy.HintAfterMs, true, true));
        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(9_000, true, true));
        Assert.Equal(0, p.Rebuilds);   // 还没到 10 秒, 绝不能动播放器

        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(StallRecoveryPolicy.RebuildAfterMs, true, true));
        Assert.Equal(1, p.Rebuilds);
        Assert.False(p.GaveUp);
    }

    [Fact]
    public void 重建后按退避重试_最多三次然后放弃()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);

        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));      // 第 1 次
        Assert.Equal(StallRecoveryAction.None, p.Tick(11_000, true, true));         // 退避中
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(18_000, true, true));      // 第 2 次(+8s)
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(33_000, true, true));      // 第 3 次(+15s)
        Assert.Equal(3, p.Rebuilds);

        Assert.Equal(StallRecoveryAction.GiveUp, p.Tick(58_000, true, true));       // +25s 仍是冻的
        Assert.True(p.GaveUp);
        // 放弃之后不再反复要重建(避免 UI 被反复刷成失败态)
        Assert.Equal(StallRecoveryAction.None, p.Tick(90_000, true, true));
    }

    [Fact]
    public void 短距离推进不清零预算_越过重建点五秒并稳定播放后才归还()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true, posMs: 57_533);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true, posMs: 57_533));
        Assert.Equal(1, p.Rebuilds);

        // 仅推进 2.5s 到 57683ms（未超过 57533 + 5000ms，也未连续推进 12s）：不得清零重建计数
        p.OnAdvance(12_000, 55_016);
        p.OnAdvance(14_500, 57_683);
        Assert.False(p.IsFrozen);
        Assert.Equal(1, p.Rebuilds);

        // 越过 57533 + 5000 = 62533ms，但稳定观察不足 3s：仍保留计数
        p.OnAdvance(20_000, 62_533);
        p.OnAdvance(22_999, 65_532);
        Assert.Equal(1, p.Rebuilds);

        // 越过重建点 +5s 并稳定播放满 3s：重置重建预算
        p.OnAdvance(23_000, 65_533);
        Assert.Equal(0, p.Rebuilds);
        Assert.False(p.LastRebuildUseExactSeek);

        // 下一次卡顿重新拥有完整的 3 次机会
        p.Tick(100_000, true, true, posMs: 120_000);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(110_000, true, true, posMs: 120_000));
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 关键帧吸附回弹_不清零计数_同区间建议精确跳转并受上限保护()
    {
        var p = new StallRecoveryPolicy();
        // 55016ms 播到 57533ms 卡顿 → 第 1 次重建
        p.Tick(0, true, true, posMs: 57_533);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true, posMs: 57_533));
        Assert.Equal(1, p.Rebuilds);
        Assert.False(p.LastRebuildUseExactSeek);

        // 吸附回 55016ms，再播 2.5s 到 57683ms
        p.OnAdvance(12_000, 55_016);
        p.OnAdvance(14_500, 57_683);
        Assert.Equal(1, p.Rebuilds);

        // 再次在 57683ms 卡顿：退避满 8s → 第 2 次重建，且命中同关键帧区间建议精确跳转
        Assert.Equal(StallRecoveryAction.None, p.Tick(15_000, true, true, posMs: 57_683));
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(18_000, true, true, posMs: 57_683));
        Assert.Equal(2, p.Rebuilds);
        Assert.True(p.LastRebuildUseExactSeek);

        // 再次吸附回弹并短距离推进
        p.OnAdvance(20_000, 55_016);
        p.OnAdvance(22_500, 57_683);
        Assert.Equal(2, p.Rebuilds);

        // 退避满 15s → 第 3 次重建
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(33_000, true, true, posMs: 57_683));
        Assert.Equal(3, p.Rebuilds);
        Assert.True(p.LastRebuildUseExactSeek);

        // 退避满 25s → 耗尽保护放弃
        Assert.Equal(StallRecoveryAction.GiveUp, p.Tick(58_000, true, true, posMs: 57_683));
        Assert.True(p.GaveUp);
        Assert.Equal(StallRecoveryAction.None, p.Tick(90_000, true, true, posMs: 57_683));
    }

    [Fact]
    public void 持续稳定推进十二秒且前进十秒以上_无位置锚点也正常重置()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));
        Assert.Equal(1, p.Rebuilds);

        p.OnAdvance(12_000, 50_000);
        p.OnAdvance(23_999, 61_999);
        Assert.Equal(1, p.Rebuilds);

        p.OnAdvance(24_000, 62_000);
        Assert.Equal(0, p.Rebuilds);
    }

    [Fact]
    public void 倒退回弹会重置稳定推进计时()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true, posMs: 57_533);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true, posMs: 57_533));
        Assert.Equal(1, p.Rebuilds);

        p.OnAdvance(12_000, 63_000);
        p.OnAdvance(14_500, 65_500);
        // 突然吸附回弹到 55016ms：之前积累的推进窗口作废
        p.OnAdvance(15_000, 55_016);
        p.OnAdvance(16_000, 56_016);
        Assert.Equal(1, p.Rebuilds);
    }

    [Fact]
    public void 不可动播放器时只提示不重建()
    {
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        // 用户正在拖进度条 / 播放器不在可恢复状态
        Assert.Equal(StallRecoveryAction.ShowHint, p.Tick(10_000, true, recoverable: false));
        Assert.Equal(0, p.Rebuilds);

        // 条件恢复后立刻补上重建
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_500, true, recoverable: true));
    }

    [Fact]
    public void 重建途中位置不再冻结不会清掉预算()
    {
        // 重建后 LibVLC 会先进入 Opening/Buffering, 位置本来就不动 —— 调用方会走
        // "不冻结"分支(OnUnfrozen)。它**不能**把重建次数清掉, 否则会无限重建。
        var p = new StallRecoveryPolicy();
        p.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(10_000, true, true));
        Assert.Equal(1, p.Rebuilds);

        p.OnUnfrozen();
        Assert.False(p.IsFrozen);
        Assert.Equal(1, p.Rebuilds);   // 预算还在

        // 重新开始计时, 但仍受"第 1 次重建后的退避"约束
        Assert.Equal(StallRecoveryAction.None, p.Tick(12_000, true, true));
        Assert.Equal(StallRecoveryAction.Rebuild, p.Tick(18_000, true, true));
        Assert.Equal(2, p.Rebuilds);
    }

    [Fact]
    public void 放弃后稳定推进达标_归还预算并恢复自愈()
    {
        // (a) 带位置锚点：越过重建点 +5s 并稳定推进 3s
        var p1 = new StallRecoveryPolicy();
        p1.Tick(0, true, true, posMs: 57_533);
        Assert.Equal(StallRecoveryAction.Rebuild, p1.Tick(10_000, true, true, posMs: 57_533));
        Assert.Equal(StallRecoveryAction.Rebuild, p1.Tick(18_000, true, true, posMs: 57_533));
        Assert.Equal(StallRecoveryAction.Rebuild, p1.Tick(33_000, true, true, posMs: 57_533));
        Assert.Equal(StallRecoveryAction.GiveUp, p1.Tick(58_000, true, true, posMs: 57_533));
        Assert.True(p1.GaveUp);
        Assert.Equal(3, p1.Rebuilds);

        p1.OnAdvance(60_000, 62_533);
        p1.OnAdvance(62_999, 65_532);
        Assert.True(p1.GaveUp);
        Assert.Equal(3, p1.Rebuilds);

        p1.OnAdvance(63_000, 65_533);
        Assert.False(p1.GaveUp);
        Assert.Equal(0, p1.Rebuilds);

        // 恢复预算后再次卡顿可重新进入 Rebuild
        p1.Tick(100_000, true, true, posMs: 120_000);
        Assert.Equal(StallRecoveryAction.Rebuild, p1.Tick(110_000, true, true, posMs: 120_000));

        // (b) 无位置锚点：持续稳定推进 12s 且前进 >= 10s
        var p2 = new StallRecoveryPolicy();
        p2.Tick(0, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p2.Tick(10_000, true, true));
        Assert.Equal(StallRecoveryAction.Rebuild, p2.Tick(18_000, true, true));
        Assert.Equal(StallRecoveryAction.Rebuild, p2.Tick(33_000, true, true));
        Assert.Equal(StallRecoveryAction.GiveUp, p2.Tick(58_000, true, true));
        Assert.True(p2.GaveUp);
        Assert.Equal(3, p2.Rebuilds);

        p2.OnAdvance(60_000, 50_000);
        p2.OnAdvance(71_999, 61_999);
        Assert.True(p2.GaveUp);
        Assert.Equal(3, p2.Rebuilds);

        p2.OnAdvance(72_000, 62_000);
        Assert.False(p2.GaveUp);
        Assert.Equal(0, p2.Rebuilds);

        p2.Tick(100_000, true, true);
        Assert.Equal(StallRecoveryAction.Rebuild, p2.Tick(110_000, true, true));
    }
}
