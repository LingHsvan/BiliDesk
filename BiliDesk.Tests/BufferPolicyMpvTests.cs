using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// BufferPolicy → Flyleaf 缓冲选项映射。
///
/// 锁住的口径：
///   ① 点播/聆听用 Resolve（1000 / 2000 / 手动值），直播用 ResolveLiveCaching（自动 3000 + 断流加深）；
///   ② MinBufferTicks = 预读毫秒 × 10_000，MaxBufferTicks 至少为 3 秒且 ≥ 2 × MinBufferTicks；
///   ③ MaxBytes 按 16 MiB/s 折算，夹在 [5 MiB, 160 MiB]。
/// </summary>
public class BufferPolicyMpvTests
{
    private static string Url(string host) => $"https://{host}.bilivideo.com/v/1.m4s";

    [Fact]
    public void 自动点播_默认一千毫秒()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodDash, Url("fl-vod-auto"), false,
            userMs: 1000, auto: true);
        Assert.Equal(1000, o.ReadaheadMs);
        Assert.Equal(1000L * 10_000, o.MinBufferTicks);
        Assert.Equal(3000L * 10_000, o.MaxBufferTicks);
        Assert.Equal(16_777_216L, o.MaxBytes);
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
    public void 自动直播_三千毫秒_断流两次后加深到四秒()
    {
        var url = Url("fl-live-auto");
        var o1 = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal(3000, o1.ReadaheadMs);
        Assert.Equal(50_331_648L, o1.MaxBytes);

        BufferPolicy.ReportLiveReconnect(url);
        BufferPolicy.ReportLiveReconnect(url);
        var o2 = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, url, false, 1000, auto: true);
        Assert.Equal(4000, o2.ReadaheadMs);
        Assert.Equal(67_108_864L, o2.MaxBytes);
    }

    [Fact]
    public void 手动档_字节下限与最小缓冲Ticks()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.VodSingle, Url("fl-vod-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal(300, o.ReadaheadMs);
        Assert.Equal(300L * 10_000, o.MinBufferTicks);
        Assert.Equal(BufferPolicy.MinBufferBytes, o.MaxBytes);
    }

    [Fact]
    public void 手动直播_保底两秒()
    {
        var o = BufferPolicy.BuildFlyleafBufferOptions(BufferMediaKind.Live, Url("fl-live-manual"), false,
            userMs: 300, auto: false);
        Assert.Equal(2000, o.ReadaheadMs);
    }
}
