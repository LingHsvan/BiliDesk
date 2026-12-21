using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// BufferPolicy → Flyleaf 缓冲选项映射。
///
/// 锁住的口径：
///   ① 点播/聆听用 Resolve（1000 / 2000 / 手动值），直播用 ResolveLiveCaching（自动 3000 + 断流加深）；
///   ② 点播（VodDash / VodSingle）解耦起播与后台预读：MinBufferTicks 低延迟（≤2s），MaxBufferTicks ≥20s，
///      MaxBytes 放宽至 ≥64 MiB（默认 160 MiB），避免高码率 4K DV 被提前截断；
///   ③ 直播/听视频维持低延迟上限（MinBufferTicks = ms，MaxBufferTicks = max(3s, 2×ms)）。
/// </summary>
public class BufferPolicyMpvTests
{
    private static string Url(string host) => $"https://{host}.bilivideo.com/v/1.m4s";

    [Fact]
    public void 自动点播_低延迟起播且解复用预读至少二十秒()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodDash, Url("fl-vod-auto"), false,
            userMs: 1000, auto: true);
        Assert.Equal(1000, o.ReadaheadMs);
        Assert.Equal(1000L * 10_000, o.MinBufferTicks);
        Assert.True(o.MaxBufferTicks >= 20_000L * 10_000);
        Assert.Equal(BufferPolicy.VodDefaultMaxBufferMs * 10_000L, o.MaxBufferTicks);
        Assert.True(o.MaxBytes >= 64L * 1024 * 1024);
        Assert.Equal(BufferPolicy.MaxBufferBytes, o.MaxBytes);
    }

    [Fact]
    public void 自动点播_连续卡顿升级_起播不超过两秒且预读充足()
    {
        var url = Url("fl-vod-boost");
        BufferPolicy.ReportStall(url);
        BufferPolicy.ReportStall(url);

        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodDash, url, false,
            userMs: 1000, auto: true);
        Assert.Equal(2000, o.ReadaheadMs);
        Assert.Equal(2000L * 10_000, o.MinBufferTicks);
        Assert.True(o.MaxBufferTicks >= 20_000L * 10_000);
        Assert.Equal(BufferPolicy.MaxBufferBytes, o.MaxBytes);
    }

    [Fact]
    public void 手动点播_三千毫秒_起播封顶两秒且预读充足()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodSingle, Url("fl-vod-manual-high"), false,
            userMs: 3000, auto: false);
        Assert.Equal(3000, o.ReadaheadMs);
        Assert.Equal(2000L * 10_000, o.MinBufferTicks);
        Assert.True(o.MaxBufferTicks >= 20_000L * 10_000);
        Assert.Equal(BufferPolicy.MaxBufferBytes, o.MaxBytes);
    }

    [Fact]
    public void 自动聆听_两千毫秒()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.ListenAudio, Url("fl-listen-auto"), false,
            userMs: 1000, auto: true);
        Assert.Equal(2000, o.ReadaheadMs);
        Assert.Equal(2000L * 10_000, o.MinBufferTicks);
        Assert.Equal(4000L * 10_000, o.MaxBufferTicks);
        Assert.Equal(33_554_432L, o.MaxBytes);
    }

    [Fact]
    public void 自动直播_三千毫秒_断流两次后加深到四秒且维持低延迟上限()
    {
        var url = Url("fl-live-auto");
        var o1 = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal(3000, o1.ReadaheadMs);
        Assert.Equal(3000L * 10_000, o1.MinBufferTicks);
        Assert.Equal(6000L * 10_000, o1.MaxBufferTicks);
        Assert.Equal(50_331_648L, o1.MaxBytes);

        BufferPolicy.ReportLiveReconnect(url);
        BufferPolicy.ReportLiveReconnect(url);
        var o2 = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal(4000, o2.ReadaheadMs);
        Assert.Equal(4000L * 10_000, o2.MinBufferTicks);
        Assert.Equal(8000L * 10_000, o2.MaxBufferTicks);
        Assert.Equal(67_108_864L, o2.MaxBytes);
    }

    [Fact]
    public void 手动点播_三百毫秒_保持低延迟起播并保留二十秒预读与大字节预算()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodSingle, Url("fl-vod-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal(300, o.ReadaheadMs);
        Assert.Equal(300L * 10_000, o.MinBufferTicks);
        Assert.Equal(BufferPolicy.VodDefaultMaxBufferMs * 10_000L, o.MaxBufferTicks);
        Assert.Equal(BufferPolicy.MaxBufferBytes, o.MaxBytes);
    }

    [Fact]
    public void 手动直播_保底两秒()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, Url("fl-live-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal(2000, o.ReadaheadMs);
        Assert.Equal(4000L * 10_000, o.MaxBufferTicks);
    }
}
