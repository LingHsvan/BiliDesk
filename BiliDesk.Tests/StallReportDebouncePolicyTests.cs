using BiliDesk.Views;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 280ms 缓冲遮罩防抖窗口内防提前上报/防重复记账策略测试。
/// </summary>
public class StallReportDebouncePolicyTests
{
    [Theory]
    [InlineData(1, false, false, false, false)] // 未达心跳阈值
    [InlineData(2, false, false, false, true)]  // 首次达到阈值且未挂起防抖，允许请求显示遮罩
    [InlineData(2, false, true, false, false)]  // 280ms 防抖窗口内不重复触发
    [InlineData(2, true, false, false, false)]  // 遮罩已显示时不重复触发
    [InlineData(2, false, false, true, false)]  // 失败遮罩已显示时不抢占
    public void ShouldShowBufferingOverlayOnStall_GuardsDebounceAndOverlayState(
        int stallTicks,
        bool loadingVisible,
        bool bufferingOverlayPending,
        bool failOverlayVisible,
        bool expected)
    {
        Assert.Equal(
            expected,
            PlayerWindow.ShouldShowBufferingOverlayOnStall(
                stallTicks,
                loadingVisible,
                bufferingOverlayPending,
                failOverlayVisible));
    }

    [Theory]
    [InlineData(false, true, false, false)]  // 防抖窗口内遮罩尚未显示：严禁提前上报卡顿
    [InlineData(true, true, false, false)]   // 防抖标记尚未清除：不上报
    [InlineData(false, false, false, false)] // 遮罩未显示：不上报
    [InlineData(true, false, false, true)]   // 遮罩已显示且防抖结束且未报过：上报一次
    [InlineData(true, false, true, false)]   // 同一次卡顿已上报过：严禁重复记账
    public void ShouldReportStallNow_WaitsUntilDebounceEnds_AndReportsAtMostOnce(
        bool loadingVisible,
        bool bufferingOverlayPending,
        bool alreadyReported,
        bool expected)
    {
        Assert.Equal(
            expected,
            PlayerWindow.ShouldReportStallNow(
                loadingVisible,
                bufferingOverlayPending,
                alreadyReported));
    }
}
