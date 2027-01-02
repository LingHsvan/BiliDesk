using System;
using System.Collections.Generic;

namespace BiliDesk.Services.Playback;

/// <summary>媒体源形态（不拿裸 URL 表示一切）。</summary>
public enum PlaybackMediaKind
{
    /// <summary>点播 DASH：分离的视频流 + 音轨（B 站 dash.video / dash.audio 或 flac / dolby）。</summary>
    VodDash,

    /// <summary>单流（已合流的单个 MP4/FLV，或聆听模式的纯音轨流）。</summary>
    Progressive,

    /// <summary>直播流（FLV/HLS，EOF 不等于播完）。</summary>
    Live,

    /// <summary>本地文件（短视频合流缓存、离线缓存等）。</summary>
    LocalFile,
}

/// <summary>
/// 交给 <see cref="IPlayerEngine.Load"/> 的媒体源描述。
/// 同时保留代理 URL 与原始 URL 以及音轨 ID/编码元数据，供播放缓存与三路音频路由器复用。
/// </summary>
public sealed class PlaybackMediaSource
{
    private PlaybackMediaSource(
        PlaybackMediaKind kind,
        string videoUrl,
        string? audioUrl,
        long roomId,
        string? originalVideoUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int audioSampleRate = 0)
    {
        Kind = kind;
        VideoUrl = videoUrl;
        AudioUrl = audioUrl;
        RoomId = roomId;
        OriginalVideoUrl = string.IsNullOrWhiteSpace(originalVideoUrl) ? videoUrl : originalVideoUrl;
        OriginalAudioUrl = string.IsNullOrWhiteSpace(originalAudioUrl) ? audioUrl : originalAudioUrl;
        AudioTrackId = audioTrackId;
        AudioCodecs = audioCodecs;
        AudioSampleRate = audioSampleRate > 0 ? audioSampleRate : 0;
    }

    public PlaybackMediaKind Kind { get; }

    /// <summary>主媒体地址（可能为 PlaybackCacheService 的 127.0.0.1 代理 URL 或本地文件路径）。</summary>
    public string VideoUrl { get; }

    /// <summary>DASH 双流或分轨本地文件的独立音轨地址（可能为 127.0.0.1 代理 URL）。</summary>
    public string? AudioUrl { get; }

    /// <summary>主媒体原始远端 URL（回退直连或 AdaptiveMediaSource 使用）。</summary>
    public string? OriginalVideoUrl { get; }

    /// <summary>音轨原始远端 URL（回退直连或 AdaptiveMediaSource 使用）。</summary>
    public string? OriginalAudioUrl { get; }

    /// <summary>B 站音轨档位 id（如 30250 杜比、30251 FLAC、30280 AAC192；0 = 未知）。</summary>
    public int AudioTrackId { get; }

    /// <summary>音轨编码串（如 "ec-3" / "mp4a.40.2" / "flac"）。</summary>
    public string? AudioCodecs { get; }

    /// <summary>音轨采样率（Hz，0 = 未知）。</summary>
    public int AudioSampleRate { get; }

    /// <summary>仅直播：房间号（0 = 未知）。</summary>
    public long RoomId { get; }

    public bool IsLive => Kind == PlaybackMediaKind.Live;

    public bool HasSeparateAudio => !string.IsNullOrWhiteSpace(AudioUrl);

    public static PlaybackMediaSource VodDash(
        string videoUrl,
        string? audioUrl,
        string? originalVideoUrl = null,
        string? originalAudioUrl = null,
        int audioTrackId = 0,
        string? audioCodecs = null,
        int audioSampleRate = 0)
    {
        RequireNonEmpty(videoUrl, nameof(videoUrl));
        if (string.IsNullOrWhiteSpace(audioUrl))
            throw new ArgumentException("VodDash 需要独立的音轨地址；没有音轨请用 Progressive。", nameof(audioUrl));
        return new PlaybackMediaSource(
            PlaybackMediaKind.VodDash,
            videoUrl,
            audioUrl,
            0,
            originalVideoUrl,
            originalAudioUrl,
            audioTrackId,
            audioCodecs,
            audioSampleRate);
    }

    public static PlaybackMediaSource Progressive(
        string url,
        string? originalUrl = null,
        int audioTrackId = 0,
        string? audioCodecs = null,
        int audioSampleRate = 0)
    {
        RequireNonEmpty(url, nameof(url));
        return new PlaybackMediaSource(
            PlaybackMediaKind.Progressive,
            url,
            null,
            0,
            originalUrl,
            null,
            audioTrackId,
            audioCodecs,
            audioSampleRate);
    }

    public static PlaybackMediaSource Live(string flvUrl, long roomId = 0)
    {
        RequireNonEmpty(flvUrl, nameof(flvUrl));
        return new PlaybackMediaSource(PlaybackMediaKind.Live, flvUrl, null, roomId, flvUrl, null, 0, null);
    }

    public static PlaybackMediaSource LocalFile(
        string path,
        string? audioPath = null,
        int audioTrackId = 0,
        string? audioCodecs = null,
        int audioSampleRate = 0)
    {
        RequireNonEmpty(path, nameof(path));
        var audio = string.IsNullOrWhiteSpace(audioPath) ? null : audioPath;
        return new PlaybackMediaSource(PlaybackMediaKind.LocalFile, path, audio, 0, path, audio, audioTrackId, audioCodecs, audioSampleRate);
    }

    private static void RequireNonEmpty(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("媒体地址不能为空。", paramName);
    }
}

/// <summary>单次文件加载与解码参数（与底层引擎解耦）。</summary>
public sealed record PlaybackLoadOptions
{
    /// <summary>起播偏移秒数（≥0.05 秒才在起播时应用）。</summary>
    public double StartSeconds { get; init; }

    /// <summary>起播定位是否使用精确帧跳转（默认 false 关键帧快跳；卡顿原地循环自愈时置 true）。</summary>
    public bool StartSeekExact { get; init; }

    /// <summary>HTTP Referer（null 使用默认值 https://www.bilibili.com/）。</summary>
    public string? Referrer { get; init; }

    /// <summary>HTTP User-Agent（null 使用默认值 HttpDefaults.UserAgent）。</summary>
    public string? UserAgent { get; init; }

    /// <summary>是否启用硬件解码（D3D11VA）。</summary>
    public bool HardwareDecoding { get; init; } = true;

    /// <summary>软解线程数（0 表示自动）。</summary>
    public int SoftwareDecodeThreads { get; init; }

    /// <summary>预读缓冲目标时长（毫秒）。</summary>
    public int ReadaheadMs { get; init; } = 1000;

    /// <summary>缓冲区字节上限（诊断/策略透传）。</summary>
    public long MaxBufferBytes { get; init; } = 160L * 1024 * 1024;

    /// <summary>Flyleaf 最小起播缓冲时长（100ns ticks）。</summary>
    public long MinBufferTicks { get; init; } = 1_000L * 10_000;

    /// <summary>Flyleaf 解复用最大缓冲时长（100ns ticks）。</summary>
    public long MaxBufferTicks { get; init; } = 20_000L * 10_000;
}

/// <summary>播放结束原因（保留与历史状态机兼容的枚举值）。</summary>
public enum PlaybackEndReason
{
    Unknown = -1,
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5,
}

public static class PlaybackEndReasonText
{
    public static string Describe(PlaybackEndReason reason) => reason switch
    {
        PlaybackEndReason.Eof => "eof",
        PlaybackEndReason.Stop => "stop",
        PlaybackEndReason.Quit => "quit",
        PlaybackEndReason.Error => "error",
        PlaybackEndReason.Redirect => "redirect",
        _ => "unknown",
    };
}

/// <summary>一条媒体轨道描述。</summary>
public sealed record PlaybackTrackInfo(int Id, string Type, string? Title, string? Lang, bool Selected);

/// <summary>一次播放结束（含错误码）的事件载荷。</summary>
public sealed record PlaybackEndInfo(PlaybackEndReason Reason, int Error, string ReasonText, string? ErrorText)
{
    public bool IsEof => Reason == PlaybackEndReason.Eof;
    public bool IsError => Reason == PlaybackEndReason.Error;
    public bool IsStop => Reason == PlaybackEndReason.Stop;
}

/// <summary>播放引擎状态的只读快照（UI 与诊断零原生开销读取）。</summary>
public sealed record PlaybackSnapshot
{
    public double TimePos { get; init; } = double.NaN;
    public double Duration { get; init; } = double.NaN;
    public bool Paused { get; init; }
    public bool PausedForCache { get; init; }
    public bool EofReached { get; init; }
    public bool CoreIdle { get; init; } = true;
    public double Speed { get; init; } = 1;
    public double Volume { get; init; } = 100;
    public bool Mute { get; init; }
    public long EstimatedFrameNumber { get; init; } = -1;
    public long TrackCount { get; init; } = -1;
    public IReadOnlyList<int> AudioTrackIds { get; init; } = Array.Empty<int>();
    public double ContainerFps { get; init; } = double.NaN;
    public double EstimatedVfFps { get; init; } = double.NaN;
    public double DisplayFps { get; init; } = double.NaN;
    public string? CurrentAo { get; init; }
    public string? AudioTrackId { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public string? HwdecCurrent { get; init; }
    public string? CurrentVo { get; init; }
    public bool FileLoaded { get; init; }
    public bool FileEnded { get; init; }
    public PlaybackEndReason EndReason { get; init; } = PlaybackEndReason.Unknown;
    public int EndError { get; init; }
    public string? EndReasonText { get; init; }
    public string? ErrorText { get; init; }

    /// <summary>当前生效的音频路由标识（例如 "XAudio2" / "Dolby Atmos (WinRT)" / "Dolby Passthrough (WASAPI)"）。</summary>
    public string? ActiveAudioRoute { get; init; }

    /// <summary>UI 可展示的简短音频路由徽章。</summary>
    public string? AudioRouteBadge { get; init; }

    /// <summary>NVIDIA RTX VSR 是否处于激活态。</summary>
    public bool SuperResolutionActive { get; init; }

    /// <summary>NVIDIA RTX TrueHDR 是否处于激活态。</summary>
    public bool TrueHdrActive { get; init; }

    /// <summary>外置音频后端（如 WinRT 杜比）是否正在执行冷启动唤醒、Seek 对齐或缓冲恢复。</summary>
    public bool ExternalAudioAligning { get; init; }
}
