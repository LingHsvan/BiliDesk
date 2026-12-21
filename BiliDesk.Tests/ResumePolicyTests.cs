using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 续播 / 片尾判定(issue #88 / #93)。
///
/// 这里锁住的是**行为契约**: 哪些位置值得续播、哪些已经算看完、
/// 以及 "EOF 位置到底算不算真的到片尾"。播放器与进度服务都只调这一份规则,
/// 避免两边阈值漂移导致"记录说还能续、播放器却 seek 到片尾触发假 EOF"。
/// </summary>
public class ResumePolicyTests
{
    [Fact]
    public void 太靠前的位置不续播()
    {
        Assert.False(ResumePolicy.IsResumable(0, 600_000));
        Assert.False(ResumePolicy.IsResumable(4_999, 600_000));
        Assert.True(ResumePolicy.IsResumable(5_000, 600_000));
    }

    [Fact]
    public void 中间位置可以续播()
    {
        Assert.True(ResumePolicy.IsResumable(300_000, 600_000));
        Assert.True(ResumePolicy.IsResumable(580_000, 600_000));   // 距结尾 20s
    }

    [Fact]
    public void 距结尾十秒内算看完()
    {
        Assert.False(ResumePolicy.IsResumable(590_000, 600_000));  // 正好 10s
        Assert.False(ResumePolicy.IsResumable(599_000, 600_000));
        Assert.True(ResumePolicy.IsCompleted(599_000, 600_000));
    }

    [Fact]
    public void 超过百分之九十八也算看完()
    {
        // 2 小时: 98% = 7056s, 距结尾还有 72s —— 尾差规则放行, 比例规则必须拦住。
        const long dur = 7_200_000;
        Assert.False(ResumePolicy.IsResumable((long)(dur * 0.981), dur));
        Assert.True(ResumePolicy.IsResumable((long)(dur * 0.97), dur));
    }

    [Fact]
    public void 时长未知时只排除太靠前()
    {
        Assert.False(ResumePolicy.IsResumable(4_999, 0));
        Assert.True(ResumePolicy.IsResumable(5_000, 0));
        Assert.True(ResumePolicy.IsResumable(9_999_999, 0));
    }

    [Fact]
    public void 续播目标不会进到尾部门区()
    {
        const long dur = 600_000;
        Assert.Equal(300_000, ResumePolicy.ClampResumeMs(300_000, dur));
        Assert.Equal(dur - ResumePolicy.TailGuardMs, ResumePolicy.ClampResumeMs(dur - 1_000, dur));
        Assert.Equal(0, ResumePolicy.ClampResumeMs(-1, dur));
        // 时长未知时原样返回, 不猜上界
        Assert.Equal(123_456, ResumePolicy.ClampResumeMs(123_456, 0));
    }

    [Fact]
    public void 片尾判定()
    {
        // 位置为 0 且时长已知: 没有可信位置, 不能判"看完"
        Assert.False(ResumePolicy.IsNearEnd(0, 600_000));
        Assert.False(ResumePolicy.IsNearEnd(300_000, 600_000));
        Assert.True(ResumePolicy.IsNearEnd(600_000 - ResumePolicy.TailGuardMs, 600_000));
        Assert.True(ResumePolicy.IsNearEnd(600_000, 600_000));
        // 时长未知: 只能相信 EOF 本身
        Assert.True(ResumePolicy.IsNearEnd(0, 0));
    }

    [Fact]
    public void 切换进度捕获_PendingSeek优先于当前值与LastKnown()
    {
        Assert.Equal(90_000, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: 90_000, currentPlaybackMs: 12_000, lastKnownMs: 11_000));
        // 明确拖回片头 0ms 途中切画质时应保留 0，不能回退到旧位置
        Assert.Equal(0, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: 0, currentPlaybackMs: 45_000, lastKnownMs: 44_000));
    }

    [Fact]
    public void 切换进度捕获_当前读数无效时回退LastKnown()
    {
        Assert.Equal(45_000, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: -1, currentPlaybackMs: 0, lastKnownMs: 45_000));
        Assert.Equal(45_000, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: -1, currentPlaybackMs: -1, lastKnownMs: 45_000));
        Assert.Equal(52_000, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: -1, currentPlaybackMs: 52_000, lastKnownMs: 45_000));
        Assert.Equal(0, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: -1, currentPlaybackMs: 0, lastKnownMs: 0));
        Assert.Equal(0, ResumePolicy.CaptureSwitchResumeMs(pendingSeekMs: -1, currentPlaybackMs: 25L * 3600 * 1000, lastKnownMs: -1));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(2_000, 0)]
    [InlineData(2_001, 2_001)]
    [InlineData(123_456, 123_456)]
    [InlineData(24L * 3600 * 1000, 0)]
    public void 切换进度保护阈值_超过两秒才保留(long capturedMs, long expected)
    {
        Assert.Equal(expected, ResumePolicy.ResolveSwitchResumeTargetMs(capturedMs));
    }

    [Fact]
    public void 起播初始定位_避免二次Seek并保护本地文件与未知时长()
    {
        const long dur = 600_000;
        Assert.Equal(0, ResumePolicy.ResolveStartSeekMs(120_000, dur, isSeekTarget: false, isLocalPlayback: true));
        Assert.Equal(0, ResumePolicy.ResolveStartSeekMs(120_000, 0, isSeekTarget: false, isLocalPlayback: false));
        Assert.Equal(0, ResumePolicy.ResolveStartSeekMs(3_000, dur, isSeekTarget: false, isLocalPlayback: false));
        Assert.Equal(120_000, ResumePolicy.ResolveStartSeekMs(120_000, dur, isSeekTarget: false, isLocalPlayback: false));
        Assert.Equal(0, ResumePolicy.ResolveStartSeekMs(dur - 2_000, dur, isSeekTarget: false, isLocalPlayback: false));
        // 明确 seek 目标在片尾附近只夹取不归零
        Assert.Equal(dur - 500, ResumePolicy.ResolveStartSeekMs(dur - 200, dur, isSeekTarget: true, isLocalPlayback: false));
    }
}
