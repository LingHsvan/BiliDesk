namespace BiliDesk.Services.Playback.Audio;

/// <summary>三路音频路由决策类型。</summary>
public enum AudioRouteKind
{
    /// <summary>路由 A：Flyleaf 原生 FFmpeg 解码 + XAudio2。</summary>
    NativeXAudio2 = 0,

    /// <summary>路由 B：WinRT Windows.Media.Playback.MediaPlayer（Dolby Access 本地 Atmos 解码）。</summary>
    WinRtDolbyAtmos = 1,

    /// <summary>路由 C：WASAPI Exclusive Mode IEC 61937-3 E-AC-3 源码直通。</summary>
    WasapiExclusivePassthrough = 2,
}

/// <summary>路由 B（WinRT MediaPlayer）音轨数据供给模式。</summary>
public enum WinRtAudioSourceMode
{
    None = 0,

    /// <summary>直接复用 PlaybackCacheService 的 127.0.0.1 本地 HTTP Range 代理 URL。</summary>
    LoopbackProxy = 1,

    /// <summary>仅在 BILIDESK_PLAY_CACHE=0 时回退至带 B 站 Referer/UA 的 HTTP Range 随机访问流（MediaSource.CreateFromStream）。</summary>
    HttpRangeStream = 2,
}
