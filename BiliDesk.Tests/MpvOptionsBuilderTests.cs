using System;
using BiliDesk.Helpers;
using BiliDesk.Services.Playback;
using FlyleafLib;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// Flyleaf 选项/媒体源构造的契约测试（取代原 libmpv 选项测试）。
/// </summary>
public class MpvOptionsBuilderTests
{
    private const string AudioUrl = "https://upos-sz-estgoss.bilivideo.com/upgcxcode/a.m4s?orderid=1,3&uparams=e,gen,og&deadline=1";

    [Fact]
    public void 默认请求头_包含UserAgent与Referer与headers()
    {
        var o = FlyleafOptionsBuilder.BuildFormatOptions();
        Assert.Equal(HttpDefaults.UserAgent, o["user_agent"]);
        Assert.Equal("https://www.bilibili.com/", o["referer"]);
        Assert.Contains("Referer: https://www.bilibili.com/", o["headers"]);
        Assert.Contains("User-Agent: " + HttpDefaults.UserAgent, o["headers"]);
        Assert.Equal("1", o["reconnect"]);
        Assert.Equal("1", o["reconnect_on_network_error"]);
        Assert.Equal(FlyleafOptionsBuilder.VodProbeSize, o["probesize"]);
        Assert.Equal(FlyleafOptionsBuilder.VodAnalyzeDuration, o["analyzeduration"]);
        Assert.Equal("1048576", o["probesize"]);
        Assert.Equal("1000000", o["analyzeduration"]);
    }

    [Fact]
    public void 直播请求头_启用reconnect_streamed并覆盖Referer()
    {
        var o = FlyleafOptionsBuilder.BuildFormatOptions(referrer: "https://live.bilibili.com/6", isLive: true);
        Assert.Equal("https://live.bilibili.com/6", o["referer"]);
        Assert.Equal("1", o["reconnect_streamed"]);
        Assert.False(o.ContainsKey("reconnect_on_network_error"));
        Assert.Equal(FlyleafOptionsBuilder.LiveProbeSize, o["probesize"]);
        Assert.Equal(FlyleafOptionsBuilder.LiveAnalyzeDuration, o["analyzeduration"]);
        Assert.NotEqual(FlyleafOptionsBuilder.VodProbeSize, o["probesize"]);
        Assert.NotEqual(FlyleafOptionsBuilder.VodAnalyzeDuration, o["analyzeduration"]);
    }

    [Fact]
    public void ApplyLoadOptions_同步写入FormatOpt与AudioFormatOpt并保留scRGB()
    {
        var cfg = (Config)Activator.CreateInstance(
            typeof(Config),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object[] { true },
            null)!;
        cfg.Demuxer.FormatOpt["stale"] = "1";
        cfg.Demuxer.AudioFormatOpt["stale"] = "1";

        var source = PlaybackMediaSource.VodDash("http://127.0.0.1:1234/s/v", "http://127.0.0.1:1234/s/a");
        FlyleafOptionsBuilder.ApplyLoadOptions(cfg, source, new PlaybackLoadOptions
        {
            HardwareDecoding = false,
            SoftwareDecodeThreads = 4,
            MinBufferTicks = 1500L * 10_000,
            MaxBufferTicks = 4000L * 10_000,
        });

        Assert.False(cfg.Demuxer.FormatOpt.ContainsKey("stale"));
        Assert.False(cfg.Demuxer.AudioFormatOpt.ContainsKey("stale"));
        Assert.Equal("https://www.bilibili.com/", cfg.Demuxer.FormatOpt["referer"]);
        Assert.Equal("https://www.bilibili.com/", cfg.Demuxer.AudioFormatOpt["referer"]);
        Assert.Equal(HttpDefaults.UserAgent, cfg.Demuxer.FormatOpt["user_agent"]);
        Assert.Equal(HttpDefaults.UserAgent, cfg.Demuxer.AudioFormatOpt["user_agent"]);
        Assert.Equal(FlyleafOptionsBuilder.VodProbeSize, cfg.Demuxer.FormatOpt["probesize"]);
        Assert.Equal(FlyleafOptionsBuilder.VodAnalyzeDuration, cfg.Demuxer.FormatOpt["analyzeduration"]);
        Assert.Equal(FlyleafOptionsBuilder.VodProbeSize, cfg.Demuxer.AudioFormatOpt["probesize"]);
        Assert.Equal(FlyleafOptionsBuilder.VodAnalyzeDuration, cfg.Demuxer.AudioFormatOpt["analyzeduration"]);
        Assert.False(cfg.Video.HWAcceleration);
        Assert.Equal(4, cfg.Video.DecoderThreads);
        Assert.True(cfg.Video.AllowHDRSwapchain);
        Assert.False(cfg.Playback.AutoPlay);
        Assert.True(cfg.Demuxer.BufferDuration >= cfg.Playback.MinBufferDuration);
        Assert.Equal(0, cfg.Demuxer.BufferPackets);
        Assert.Equal(0, cfg.Demuxer.MaxAudioPackets);
        Assert.True(cfg.Demuxer.IOStreamBufferSize >= 0x200000);
    }

    [Fact]
    public void PlaybackLoadOptions_默认值支持低延迟起播与二十秒高码率缓冲()
    {
        var opts = new PlaybackLoadOptions();
        Assert.Equal(1_000L * 10_000, opts.MinBufferTicks);
        Assert.True(opts.MaxBufferTicks >= 20_000L * 10_000);
        Assert.True(opts.MaxBufferBytes >= 64L * 1024 * 1024);
        Assert.False(opts.StartSeekExact);
    }

    [Theory]
    [InlineData(null, "no")]
    [InlineData("", "no")]
    [InlineData("no", "no")]
    [InlineData("warn", "warn")]
    [InlineData("WARNING", "warn")]
    [InlineData("info", "info")]
    [InlineData("v", "v")]
    [InlineData("verbose", "v")]
    [InlineData("all", "v")]
    [InlineData("debug", "no")]
    public void 日志级别归一化_未知值一律关闭(string? input, string expected)
    {
        Assert.Equal(expected, FlyleafOptionsBuilder.NormalizeLogLevel(input));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0.04, false)]
    [InlineData(-5, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(0.05, true)]
    [InlineData(30.5, true)]
    public void 起播位置阈值判定(double start, bool expected)
    {
        Assert.Equal(expected, FlyleafOptionsBuilder.ShouldApplyStartSeconds(start));
    }

    [Fact]
    public void 媒体源工厂_保留代理与原始URL及音轨元数据()
    {
        var dash = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/s/v",
            "http://127.0.0.1:8888/s/a",
            "https://cdn.example/v.m4s",
            AudioUrl,
            audioTrackId: 30250,
            audioCodecs: "ec-3");

        Assert.Equal(PlaybackMediaKind.VodDash, dash.Kind);
        Assert.True(dash.HasSeparateAudio);
        Assert.False(dash.IsLive);
        Assert.Equal("http://127.0.0.1:8888/s/v", dash.VideoUrl);
        Assert.Equal("http://127.0.0.1:8888/s/a", dash.AudioUrl);
        Assert.Equal("https://cdn.example/v.m4s", dash.OriginalVideoUrl);
        Assert.Equal(AudioUrl, dash.OriginalAudioUrl);
        Assert.Equal(30250, dash.AudioTrackId);
        Assert.Equal("ec-3", dash.AudioCodecs);

        var prog = PlaybackMediaSource.Progressive("https://v/muxed.mp4");
        Assert.Equal(PlaybackMediaKind.Progressive, prog.Kind);
        Assert.False(prog.HasSeparateAudio);

        var live = PlaybackMediaSource.Live("https://v/live.flv", 6);
        Assert.Equal(PlaybackMediaKind.Live, live.Kind);
        Assert.True(live.IsLive);
        Assert.Equal(6, live.RoomId);

        var local = PlaybackMediaSource.LocalFile(@"C:\cache\x.mp4");
        Assert.Equal(PlaybackMediaKind.LocalFile, local.Kind);
    }

    [Fact]
    public void 媒体源工厂_空地址一律拒绝()
    {
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.VodDash("", "https://a"));
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.VodDash("https://v", null));
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.VodDash("https://v", "  "));
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.Progressive(" "));
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.Live(""));
        Assert.Throws<ArgumentException>(() => PlaybackMediaSource.LocalFile("  "));
    }

    [Theory]
    [InlineData(PlaybackEndReason.Eof, "eof")]
    [InlineData(PlaybackEndReason.Stop, "stop")]
    [InlineData(PlaybackEndReason.Quit, "quit")]
    [InlineData(PlaybackEndReason.Error, "error")]
    [InlineData(PlaybackEndReason.Redirect, "redirect")]
    [InlineData(PlaybackEndReason.Unknown, "unknown")]
    public void 文件结束原因描述(PlaybackEndReason reason, string expected)
    {
        Assert.Equal(expected, PlaybackEndReasonText.Describe(reason));
    }

    [Fact]
    public void 快照默认值_未起播时是安全空态()
    {
        var s = new PlaybackSnapshot();
        Assert.True(double.IsNaN(s.TimePos));
        Assert.True(double.IsNaN(s.Duration));
        Assert.Equal(1, s.Speed);
        Assert.Equal(100, s.Volume);
        Assert.Equal(-1, s.EstimatedFrameNumber);
        Assert.Equal(PlaybackEndReason.Unknown, s.EndReason);
        Assert.False(s.FileLoaded);
        Assert.False(s.FileEnded);
        Assert.Null(s.EndReasonText);
        Assert.Null(s.ErrorText);
    }
}
