using System;
using BiliDesk.Models;
using BiliDesk.Services.Playback.Audio;
using Windows.Media.Core;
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
        Assert.Equal(WinRtAudioSourceMode.AdaptiveMediaSource, cacheDisabled);
    }
}
