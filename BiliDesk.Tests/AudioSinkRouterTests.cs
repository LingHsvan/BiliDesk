using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Models;
using BiliDesk.Services.Playback.Audio;
using Windows.Media.Core;
using Windows.Storage.Streams;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 三路音频路由器决策、降级链与 WinRT 数据源复用策略测试。
/// </summary>
public class AudioSinkRouterTests
{
    private sealed class FakeProbe(WasapiProbeResult wasapi, WinRtDolbyProbeResult winrt) : IAudioRouteProbe
    {
        public int WasapiCalls { get; private set; }
        public int WinRtCalls { get; private set; }

        public WasapiProbeResult ProbeWasapiExclusive(int sampleRate)
        {
            WasapiCalls++;
            return wasapi;
        }

        public WinRtDolbyProbeResult ProbeWinRtDolbyAtmos()
        {
            WinRtCalls++;
            return winrt;
        }
    }

    private static AudioRouteRequest DolbyReq(
        bool passthrough = false,
        bool winrtAtmos = true,
        int sampleRate = 48_000,
        bool isLive = false) => new()
        {
            AudioTrackId = (int)AudioTier.Dolby,
            AudioCodecs = "ec-3",
            SampleRate = sampleRate,
            IsLive = isLive,
            PassthroughEnabled = passthrough,
            WinRtAtmosEnabled = winrtAtmos,
            ProxyAudioUrl = "http://127.0.0.1:12345/s/abc/audio",
            OriginalAudioUrl = "https://cdn.example/dolby.m4s",
        };

    [Theory]
    [InlineData(30280, "mp4a.40.2")]
    [InlineData(30232, "mp4a.40.2")]
    [InlineData(30216, "mp4a.40.2")]
    [InlineData(30251, "fLaC")]
    public void RegularAndFlacTracks_AlwaysRouteA_WithoutProbing(int audioId, string codecs)
    {
        var probe = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(true, false));
        var router = new AudioSinkRouter(probe);

        var decision = router.Decide(new AudioRouteRequest
        {
            AudioTrackId = audioId,
            AudioCodecs = codecs,
            PassthroughEnabled = true,
            WinRtAtmosEnabled = true,
        });

        Assert.Equal(AudioRouteKind.NativeXAudio2, decision.Route);
        Assert.Equal(0, probe.WasapiCalls);
        Assert.Equal(0, probe.WinRtCalls);
    }

    [Fact]
    public void DolbyWithPassthroughAndAtmosSupport_RoutesToC_WithAtmosGuid()
    {
        var probe = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(true, false));
        var decision = new AudioSinkRouter(probe).Decide(DolbyReq(passthrough: true));

        Assert.Equal(AudioRouteKind.WasapiExclusivePassthrough, decision.Route);
        Assert.Equal(WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, decision.NegotiatedSubFormat);
        Assert.Equal(1, probe.WasapiCalls);
        Assert.Equal(0, probe.WinRtCalls);
    }

    [Fact]
    public void DolbyWithPassthroughFallbackToDdPlusGuid_StillRoutesToC()
    {
        var probe = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus),
            new WinRtDolbyProbeResult(false, true));
        var decision = new AudioSinkRouter(probe).Decide(DolbyReq(passthrough: true));

        Assert.Equal(AudioRouteKind.WasapiExclusivePassthrough, decision.Route);
        Assert.Equal(WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus, decision.NegotiatedSubFormat);
    }

    [Fact]
    public void DolbyAt32kHz_RejectsRouteC_AndFallsBackToBOrA()
    {
        var probeWithAtmos = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(true, false, DecoderDisplayName: "Dolby Access"));
        var d1 = new AudioSinkRouter(probeWithAtmos).Decide(DolbyReq(passthrough: true, sampleRate: 32_000));
        Assert.Equal(AudioRouteKind.WinRtDolbyAtmos, d1.Route);
        Assert.Equal(0, probeWithAtmos.WasapiCalls);
        Assert.Contains("32000Hz", d1.FallbackReason);

        var probeInboxOnly = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(false, true, DecoderDisplayName: WinRtDolbyCapabilityDetector.InboxDdPlusDecoderName));
        var d2 = new AudioSinkRouter(probeInboxOnly).Decide(DolbyReq(passthrough: true, sampleRate: 32_000));
        Assert.Equal(AudioRouteKind.NativeXAudio2, d2.Route);
        Assert.Contains("CLSID_CMSDDPlusDecMFT", d2.FallbackReason);
    }

    [Fact]
    public void DolbyWithoutPassthrough_AndWithDolbyAccess_RoutesToB()
    {
        var probe = new FakeProbe(
            new WasapiProbeResult(false, Guid.Empty),
            new WinRtDolbyProbeResult(true, false, DecoderStatusName: "FullySupported", DecoderDisplayName: "Dolby Atmos Decoder"));
        var decision = new AudioSinkRouter(probe).Decide(DolbyReq(passthrough: false, winrtAtmos: true));

        Assert.Equal(AudioRouteKind.WinRtDolbyAtmos, decision.Route);
        Assert.Equal(0, probe.WasapiCalls);
        Assert.Equal(1, probe.WinRtCalls);
    }

    [Fact]
    public void FullFallbackChain_C_To_B_To_A_WhenBothUnavailable()
    {
        var probe = new FakeProbe(
            new WasapiProbeResult(false, Guid.Empty, "HDMI 不支持"),
            new WinRtDolbyProbeResult(false, true, FailureReason: "仅内置 MFT"));
        var decision = new AudioSinkRouter(probe).Decide(DolbyReq(passthrough: true, winrtAtmos: true));

        Assert.Equal(AudioRouteKind.NativeXAudio2, decision.Route);
        Assert.Equal(1, probe.WasapiCalls);
        Assert.Equal(1, probe.WinRtCalls);
        Assert.False(string.IsNullOrWhiteSpace(decision.FallbackReason));
    }

    [Fact]
    public void WinRtCapabilityDetector_RejectsInboxMftAndDegradedStatus()
    {
        var ok = WinRtDolbyCapabilityDetector.EvaluateTrackSupport(MediaDecoderStatus.FullySupported, true, "Dolby Access");
        Assert.True(ok.Supported);

        var inboxOnly = WinRtDolbyCapabilityDetector.EvaluateTrackSupport(MediaDecoderStatus.FullySupported, false);
        Assert.False(inboxOnly.Supported);
        Assert.True(inboxOnly.IsInboxFallbackOnly);

        var degraded = WinRtDolbyCapabilityDetector.EvaluateTrackSupport(MediaDecoderStatus.Degraded, true);
        Assert.False(degraded.Supported);
        Assert.Contains("Degraded", degraded.FailureReason);
    }

    [Fact]
    public void ResolveWinRtSourceMode_PrefersLoopbackProxy_FallbackOnlyWhenCacheDisabled()
    {
        var withCache = AudioSinkRouter.ResolveWinRtSourceMode(new AudioRouteRequest
        {
            ProxyAudioUrl = "http://127.0.0.1:50000/s/1/a",
            OriginalAudioUrl = "https://cdn.example/dolby.m4s",
            PlayCacheDisabled = false,
        });
        Assert.Equal(WinRtAudioSourceMode.LoopbackProxy, withCache);

        var cacheDisabled = AudioSinkRouter.ResolveWinRtSourceMode(new AudioRouteRequest
        {
            ProxyAudioUrl = "http://127.0.0.1:50000/s/1/a",
            OriginalAudioUrl = "https://cdn.example/dolby.m4s",
            PlayCacheDisabled = true,
        });
        Assert.Equal(WinRtAudioSourceMode.HttpRangeStream, cacheDisabled);
    }

    [Fact]
    public void ResolveWinRtSourceMode_NonLoopbackFallbackCdnUrl_UsesHttpRangeStream()
    {
        var mode = AudioSinkRouter.ResolveWinRtSourceMode(new AudioRouteRequest
        {
            ProxyAudioUrl = "https://upos-sz-mirror.bilivideo.com/dolby.m4s",
            OriginalAudioUrl = "https://upos-sz-mirror.bilivideo.com/dolby.m4s",
            PlayCacheDisabled = false,
        });
        Assert.Equal(WinRtAudioSourceMode.HttpRangeStream, mode);
    }

    [Fact]
    public void ResolveWinRtSourceMode_LocalFileUri_UsesUriModeEvenWhenPlayCacheDisabled()
    {
        var mode = AudioSinkRouter.ResolveWinRtSourceMode(new AudioRouteRequest
        {
            ProxyAudioUrl = null,
            OriginalAudioUrl = "file:///C:/Videos/dolby_track.m4s",
            PlayCacheDisabled = true,
        });
        Assert.Equal(WinRtAudioSourceMode.LoopbackProxy, mode);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(0.75)]
    [InlineData(2.0)]
    public void DolbyAtNon1xSpeed_RejectsRouteC_AndFallsBackToBOrA(double speed)
    {
        var probeWithAtmos = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(true, false, DecoderDisplayName: "Dolby Access"));
        var d1 = new AudioSinkRouter(probeWithAtmos).Decide(DolbyReq(passthrough: true) with { PlaybackRate = speed });
        Assert.Equal(AudioRouteKind.WinRtDolbyAtmos, d1.Route);
        Assert.Equal(0, probeWithAtmos.WasapiCalls);
        Assert.Contains("倍速", d1.FallbackReason);

        var probeInboxOnly = new FakeProbe(
            new WasapiProbeResult(true, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos),
            new WinRtDolbyProbeResult(false, true, DecoderDisplayName: WinRtDolbyCapabilityDetector.InboxDdPlusDecoderName));
        var d2 = new AudioSinkRouter(probeInboxOnly).Decide(DolbyReq(passthrough: true) with { PlaybackRate = speed });
        Assert.Equal(AudioRouteKind.NativeXAudio2, d2.Route);
        Assert.Equal(0, probeInboxOnly.WasapiCalls);
    }

    private sealed class RangeTestHandler(byte[] data) : HttpMessageHandler
    {
        public List<(string? Referer, string? UserAgent, string? Range)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Headers.Referrer?.ToString(),
                request.Headers.UserAgent.ToString(),
                request.Headers.Range?.ToString()));

            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? (data.Length - 1);
            to = Math.Min(to, data.Length - 1);
            int len = (int)Math.Max(0, to - from + 1);
            var slice = new byte[len];
            Array.Copy(data, from, slice, 0, len);

            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task HttpRangeRandomAccessStream_SendsHeaders_ReadsAcrossChunks_ClonesIndependently_AndHandlesEof()
    {
        var payload = new byte[10_000];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i & 0xFF);

        var handler = new RangeTestHandler(payload);
        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestUA/1.0",
            "audio/mp4",
            chunkSize: 4096,
            handler: handler);

        Assert.Equal((ulong)payload.Length, stream.Size);
        Assert.Equal("audio/mp4", stream.ContentType);
        Assert.True(stream.CanRead);
        Assert.False(stream.CanWrite);

        // 跨分片读取（chunkSize = 4096，读取 6000 字节）
        var buf = new Windows.Storage.Streams.Buffer(6000);
        await stream.ReadAsync(buf, 6000, InputStreamOptions.None);
        Assert.Equal(6000u, buf.Length);
        var actual = buf.ToArray();
        Assert.Equal(payload[..6000], actual);
        Assert.Equal(6000UL, stream.Position);

        // CloneStream 必须有独立游标且从 0 开始
        using var clone = stream.CloneStream();
        Assert.Equal(0UL, clone.Position);
        var cloneBuf = new Windows.Storage.Streams.Buffer(128);
        await clone.ReadAsync(cloneBuf, 128, InputStreamOptions.None);
        Assert.Equal(payload[..128], cloneBuf.ToArray());
        Assert.Equal(6000UL, stream.Position);

        // Seek 到末尾附近并读取至 EOF
        stream.Seek((ulong)(payload.Length - 16));
        var tailBuf = new Windows.Storage.Streams.Buffer(64);
        await stream.ReadAsync(tailBuf, 64, InputStreamOptions.None);
        Assert.Equal(16u, tailBuf.Length);
        Assert.Equal(payload[^16..], tailBuf.ToArray());

        // EOF 后再次读取返回 Length == 0
        var eofBuf = new Windows.Storage.Streams.Buffer(64);
        await stream.ReadAsync(eofBuf, 64, InputStreamOptions.None);
        Assert.Equal(0u, eofBuf.Length);

        // 每次回源都必须带完整 Referer / User-Agent / Range
        Assert.True(handler.Requests.Count >= 3);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("https://www.bilibili.com/", r.Referer);
            Assert.Equal("TestUA/1.0", r.UserAgent);
            Assert.StartsWith("bytes=", r.Range);
        });
    }
}
