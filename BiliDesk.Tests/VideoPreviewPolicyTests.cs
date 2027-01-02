using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Tests;

/// <summary>
/// 卡片悬停预览的纯策略测试。数值语义(防抖/循环/缓存)是产品行为, 改之前先改这里。
/// </summary>
public class VideoPreviewPolicyTests
{
    [Fact]
    public void NormalVideo_IsPreviewable()
    {
        var item = new VideoItem { Bvid = "BV1xx411c7mD", Title = "t" };
        Assert.True(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void NullItem_NotPreviewable()
        => Assert.False(VideoPreviewPolicy.IsPreviewable(null, selectable: false));

    [Fact]
    public void LiveRoom_NotPreviewable()
    {
        // 直播间没有 bvid, 即便误填了也不该预览(直播是长连接, 另走直播流)
        var item = new VideoItem { RoomId = 12345, Bvid = "" };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void MissingBvid_NotPreviewable()
    {
        var item = new VideoItem { Bvid = "  " };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: false));
    }

    [Fact]
    public void SelectableMode_NotPreviewable()
    {
        // 列表编辑模式: 点卡片是勾选, 不预览
        var item = new VideoItem { Bvid = "BV1xx411c7mD" };
        Assert.False(VideoPreviewPolicy.IsPreviewable(item, selectable: true));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs - 1, false)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs, true)]
    [InlineData(VideoPreviewPolicy.LoopAfterMs + 1, true)]
    public void ShouldLoop_AtLoopPoint(long positionMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.ShouldLoop(positionMs));

    [Theory]
    [InlineData(0, false)]
    [InlineData(VideoPreviewPolicy.MaxPlayMs - 1, false)]
    [InlineData(VideoPreviewPolicy.MaxPlayMs, true)]
    public void ShouldAutoStop_AtMaxLifetime(long elapsedMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.ShouldAutoStop(elapsedMs));

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, VideoPreviewPolicy.FirstFrameTimeoutMs - 1, false)]
    [InlineData(false, VideoPreviewPolicy.FirstFrameTimeoutMs, true)]
    [InlineData(true, 999_999, false)]   // 已经有帧, 再久也不算"没出来"
    public void FirstFrameTimedOut_OnlyWhenNoFrameAndOverTimeout(bool hasFrame, long elapsedMs, bool expected)
        => Assert.Equal(expected, VideoPreviewPolicy.FirstFrameTimedOut(hasFrame, elapsedMs));

    [Fact]
    public void Cache_ZeroTimestampIsNeverFresh()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(1_000, 0, 10_000));

    [Fact]
    public void Cache_FreshWithinTtl()
        => Assert.True(VideoPreviewPolicy.IsCacheFresh(5_000, 1_000, 10_000));

    [Fact]
    public void Cache_StaleAfterTtl()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(20_000, 1_000, 10_000));

    [Fact]
    public void Cache_FutureTimestampTreatedAsStale()
        => Assert.False(VideoPreviewPolicy.IsCacheFresh(500, 1_000, 10_000));

    [Theory]
    [InlineData(1920, 1080, 480, 270)]   // 横屏 16:9: 宽边贴满
    [InlineData(360, 640, 270, 480)]     // 竖屏 9:16: 高边贴满, 不再被拉成横屏
    [InlineData(640, 360, 480, 270)]     // 横屏
    [InlineData(500, 500, 480, 480)]     // 正方形
    [InlineData(100, 400, 120, 480)]     // 细长竖屏
    public void FitFrame_PreservesAspectWithinMaxBox(int sw, int sh, int expectedW, int expectedH)
    {
        var (w, h) = VideoPreviewPolicy.FitFrame(sw, sh);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
        Assert.True(w <= VideoPreviewPolicy.FrameMaxWidth);
        Assert.True(h <= VideoPreviewPolicy.FrameMaxHeight);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(-1, -1)]
    public void FitFrame_InvalidSource_ReturnsZero(int sw, int sh)
        => Assert.Equal((0, 0), VideoPreviewPolicy.FitFrame(sw, sh));

    [Theory]
    [InlineData(1920, 1080, 0, 0, 480, 270)]
    [InlineData(1920, 1080, 0, 90, 270, 480)]
    [InlineData(1920, 1080, 0, 270, 270, 480)]
    [InlineData(1920, 1080, 0, 180, 480, 270)]
    [InlineData(1440, 1080, 16.0 / 9.0, 90, 270, 480)]
    public void ResolvePreviewSourceSize_SwapsDimensionsForQuarterTurnAndAppliesDar(
        int rawW,
        int rawH,
        double dar,
        uint rotation,
        int expectedW,
        int expectedH)
    {
        var (dispW, dispH) = VideoPreviewService.ResolvePreviewSourceSize(rawW, rawH, dar, rotation);
        var (fitW, fitH) = VideoPreviewPolicy.FitFrame(dispW, dispH);
        Assert.Equal(expectedW, fitW);
        Assert.Equal(expectedH, fitH);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ShouldNotifyPreviewOpenFailed_OnlyWhenFailedAndNotDisposed(bool failedToOpen, bool disposed, bool expected)
        => Assert.Equal(expected, VideoPreviewService.ShouldNotifyPreviewOpenFailed(failedToOpen, disposed));

    [Fact]
    public void WaitForRenderThreadExit_JoinsCompletedThread_AndTimesOutStuckThread()
    {
        Assert.True(VideoPreviewService.WaitForRenderThreadExit(null, 50));
        Assert.True(VideoPreviewService.WaitForRenderThreadExit(Thread.CurrentThread, 50));

        var allowExit = new ManualResetEventSlim(false);
        var done = new ManualResetEventSlim(false);
        var quick = new Thread(() =>
        {
            allowExit.Wait(TimeSpan.FromSeconds(5));
            done.Set();
        })
        { IsBackground = true };
        quick.Start();
        allowExit.Set();
        Assert.True(VideoPreviewService.WaitForRenderThreadExit(quick, 2_000));
        Assert.True(done.IsSet);

        var gate = new ManualResetEventSlim(false);
        var stuck = new Thread(() => gate.Wait(TimeSpan.FromSeconds(5))) { IsBackground = true };
        stuck.Start();
        string? loggedWarning = null;
        try
        {
            Assert.False(VideoPreviewService.WaitForRenderThreadExit(stuck, 50, msg => loggedWarning = msg));
            Assert.NotNull(loggedWarning);
            Assert.Contains("50ms", loggedWarning);
        }
        finally
        {
            gate.Set();
            stuck.Join(2_000);
        }
    }

    [Fact]
    public void ShouldRequestPreviewLoopSeek_RespectsLoopThresholdAndCooldown()
    {
        long beforeThresholdTicks = (VideoPreviewPolicy.LoopAfterMs - 1) * 10_000L;
        long atThresholdTicks = VideoPreviewPolicy.LoopAfterMs * 10_000L;

        Assert.False(VideoPreviewService.ShouldRequestPreviewLoopSeek(0, 10_000, 0));
        Assert.False(VideoPreviewService.ShouldRequestPreviewLoopSeek(beforeThresholdTicks, 10_000, 0));
        Assert.True(VideoPreviewService.ShouldRequestPreviewLoopSeek(atThresholdTicks, 10_000, 0));
        // 1 秒冷却内不重复触发 SeekAccurate(0)
        Assert.False(VideoPreviewService.ShouldRequestPreviewLoopSeek(atThresholdTicks, 10_999, 10_000));
        Assert.True(VideoPreviewService.ShouldRequestPreviewLoopSeek(atThresholdTicks, 11_000, 10_000));
    }
}
