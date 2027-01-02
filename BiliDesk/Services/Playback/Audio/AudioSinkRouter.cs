using System;
using BiliDesk.Models;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 三路音频路由器：
///   · 路由 A（NativeXAudio2）：常规 AAC / FLAC / Hi-Res 或杜比降级；
///   · 路由 B（WinRtDolbyAtmos）：E-AC-3 JOC 本地 Dolby Access 解码（复用 PlaybackCacheService 127.0.0.1 代理）；
///   · 路由 C（WasapiExclusivePassthrough）：WASAPI 独占模式 IEC 61937-3 E-AC-3 源码直通。
/// </summary>
public sealed class AudioSinkRouter
{
    private readonly IAudioRouteProbe _probe;

    public AudioSinkRouter(IAudioRouteProbe probe)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    public static bool IsDolbyEac3(AudioRouteRequest request)
    {
        if (request == null || request.IsLive) return false;
        if (request.AudioTrackId == (int)AudioTier.Dolby) return true;
        if (string.IsNullOrWhiteSpace(request.AudioCodecs)) return false;

        var c = request.AudioCodecs.Trim().ToLowerInvariant();
        return c.Contains("ec-3", StringComparison.Ordinal)
            || c.Contains("eac3", StringComparison.Ordinal)
            || c.Contains("ec3", StringComparison.Ordinal)
            || c.Contains("dolby", StringComparison.Ordinal);
    }

    /// <summary>决定路由 B 的音频流供给方式：本地文件直走 URI，未禁缓存的回环代理走 LoopbackProxy，其余远端 http(s) 走 HttpRangeStream。</summary>
    public static WinRtAudioSourceMode ResolveWinRtSourceMode(AudioRouteRequest request)
    {
        if (request == null) return WinRtAudioSourceMode.None;

        var proxy = request.ProxyAudioUrl?.Trim();
        var original = request.OriginalAudioUrl?.Trim();

        if (IsLocalFilePathOrUri(original) || IsLocalFilePathOrUri(proxy))
            return WinRtAudioSourceMode.LoopbackProxy;

        if (!request.PlayCacheDisabled && TryParseHttpUri(proxy, out var proxyUri) && proxyUri.IsLoopback)
            return WinRtAudioSourceMode.LoopbackProxy;

        if (TryParseHttpUri(original, out _) || TryParseHttpUri(proxy, out _))
            return WinRtAudioSourceMode.HttpRangeStream;

        return WinRtAudioSourceMode.None;
    }

    private static bool IsLocalFilePathOrUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile;
    }

    private static bool TryParseHttpUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        uri = parsed;
        return true;
    }

    public AudioRouteDecision Decide(AudioRouteRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        if (!IsDolbyEac3(request))
            return new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2");

        string? fallbackReason = null;

        // 1) 若启用直通，优先探测路由 C（WASAPI Exclusive IEC 61937）
        if (request.PassthroughEnabled)
        {
            if (!double.IsFinite(request.PlaybackRate) || Math.Abs(request.PlaybackRate - 1.0) > 0.01)
            {
                fallbackReason = $"当前倍速 {request.PlaybackRate:0.##}x 不支持 HDMI IEC 61937 源码直通，已回退";
            }
            else if (request.SampleRate == 32_000 || (request.SampleRate > 0 && request.SampleRate != 48_000 && request.SampleRate != 44_100))
            {
                fallbackReason = $"采样率 {request.SampleRate}Hz 不支持 HDMI IEC 61937 E-AC-3 直通，已回退";
            }
            else
            {
                var wasapi = _probe.ProbeWasapiExclusive(
                    request.SampleRate > 0 ? request.SampleRate : 48_000,
                    request.Channels > 0 ? request.Channels : 6);
                if (wasapi.Supported)
                {
                    return new AudioRouteDecision(
                        AudioRouteKind.WasapiExclusivePassthrough,
                        "Dolby 直通 (WASAPI)",
                        null,
                        wasapi.NegotiatedSubFormat);
                }

                fallbackReason = string.IsNullOrWhiteSpace(wasapi.FailureReason)
                    ? "WASAPI 独占直通协商失败，已回退"
                    : wasapi.FailureReason;
            }
        }

        // 2) 探测路由 B（WinRT Dolby Atmos 解码，兼容系统官方 DD+ MFT + Spatial Audio 与第三方 Dolby 扩展）
        if (request.WinRtAtmosEnabled)
        {
            var winrt = _probe.ProbeWinRtDolbyAtmos();
            if (winrt.Supported)
            {
                return new AudioRouteDecision(
                    AudioRouteKind.WinRtDolbyAtmos,
                    "Dolby Atmos (WinRT)",
                    fallbackReason);
            }

            fallbackReason = string.IsNullOrWhiteSpace(winrt.FailureReason)
                ? "未检测到可用 E-AC-3 解码器，已降级为原生解码"
                : winrt.FailureReason;
        }

        // 3) 最终回退路由 A（Flyleaf 原生 XAudio2）；仅在确实发生路由降级时附加“(降级)”徽标
        return new AudioRouteDecision(
            AudioRouteKind.NativeXAudio2,
            fallbackReason != null ? "XAudio2 (降级)" : "XAudio2",
            fallbackReason);
    }
}
