using System;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>一次音频路由决策的输入参数。</summary>
public sealed record AudioRouteRequest
{
    public int AudioTrackId { get; init; }
    public string? AudioCodecs { get; init; }
    public int SampleRate { get; init; } = 48_000;
    public int Channels { get; init; } = 2;
    public double PlaybackRate { get; init; } = 1.0;
    public bool IsLive { get; init; }
    public bool PassthroughEnabled { get; init; }
    public bool WinRtAtmosEnabled { get; init; } = true;
    public string? ProxyAudioUrl { get; init; }
    public string? OriginalAudioUrl { get; init; }
    public string? Referrer { get; init; }
    public string? UserAgent { get; init; }
    public bool PlayCacheDisabled { get; init; }
}

/// <summary>路由 C（WASAPI Exclusive IEC 61937）设备协商探测结果。</summary>
public sealed record WasapiProbeResult(
    bool Supported,
    Guid NegotiatedSubFormat,
    string? FailureReason = null);

/// <summary>路由 B（WinRT Dolby Access / E-AC-3 JOC）解码器能力探测结果。</summary>
public sealed record WinRtDolbyProbeResult(
    bool Supported,
    bool IsInboxFallbackOnly,
    string? DecoderStatusName = null,
    string? DecoderDisplayName = null,
    string? FailureReason = null);

/// <summary>三路音频路由决策输出。</summary>
public sealed record AudioRouteDecision(
    AudioRouteKind Route,
    string StatusBadge,
    string? FallbackReason = null,
    Guid NegotiatedSubFormat = default);
