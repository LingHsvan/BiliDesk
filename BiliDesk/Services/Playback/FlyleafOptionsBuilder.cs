using System;
using System.Collections.Generic;
using BiliDesk.Helpers;
using FlyleafLib;

namespace BiliDesk.Services.Playback;

/// <summary>
/// FlyleafLib 选项映射纯逻辑构造（不触发引擎启动、不依赖 WPF，可单测）。
/// 关键约束：
///   · 在 FormatOpt 与 AudioFormatOpt 中均注入 B 站 User-Agent 与 Referer: https://www.bilibili.com/；
///   · 同时写入 FFmpeg headers 键值，确保不同 FFmpeg 构建与重定向场景都携带完整请求头；
///   · 每次 Load 先清旧键值再写新键值，避免直播 Referer 或 reconnect 选项粘性残留到点播。
/// </summary>
public static class FlyleafOptionsBuilder
{
    public const string DefaultUserAgent = HttpDefaults.UserAgent;
    public const string DefaultReferrer = "https://www.bilibili.com/";
    public const double MinStartSeconds = 0.05;
    public const string VodProbeSize = "1048576";
    public const string VodAnalyzeDuration = "1000000";
    public const string LiveProbeSize = "5242880";
    public const string LiveAnalyzeDuration = "5000000";
    /// <summary>单次媒体打开（含探测流信息）超时上限（15s，100ns ticks），避免慢 CDN 长时间阻塞切流。</summary>
    public const long MaxOpenTimeoutTicks = 15L * 1000 * 10_000;

    /// <summary>把字符串日志级别归一化为规范值（no / warn / info / v）。</summary>
    public static string NormalizeLogLevel(string? level)
    {
        var v = (level ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "warn" or "warning" => "warn",
            "info" => "info",
            "v" or "verbose" or "all" => "v",
            _ => "no",
        };
    }

    public static LogLevel ToFlyleafLogLevel(string? level) => NormalizeLogLevel(level) switch
    {
        "warn" => LogLevel.Warn,
        "info" => LogLevel.Info,
        "v" => LogLevel.Debug,
        _ => LogLevel.Quiet,
    };

    /// <summary>生成注入 Flyleaf Demuxer.FormatOpt / AudioFormatOpt 的 HTTP 请求头与重连参数。</summary>
    public static Dictionary<string, string> BuildFormatOptions(
        string? referrer = null,
        string? userAgent = null,
        bool isLive = false)
    {
        var effectiveRef = string.IsNullOrWhiteSpace(referrer) ? DefaultReferrer : referrer.Trim();
        var effectiveUa = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim();

        var opts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["user_agent"] = effectiveUa,
            ["referer"] = effectiveRef,
            ["headers"] = $"Referer: {effectiveRef}\r\nUser-Agent: {effectiveUa}\r\n",
        };

        if (isLive)
        {
            opts["probesize"] = LiveProbeSize;
            opts["analyzeduration"] = LiveAnalyzeDuration;
            opts["reconnect"] = "1";
            opts["reconnect_streamed"] = "1";
            opts["reconnect_delay_max"] = "5";
        }
        else
        {
            // 点播 fMP4 的 moov/init 段很小，1MB / 1s 足够解析 HDR/DV/E-AC-3 流信息并显著缩短首帧耗时
            opts["probesize"] = VodProbeSize;
            opts["analyzeduration"] = VodAnalyzeDuration;
            opts["reconnect"] = "1";
            opts["reconnect_on_network_error"] = "1";
            opts["reconnect_delay_max"] = "3";
        }

        return opts;
    }

    /// <summary>判断起播位置是否有效（≥0.05 秒且为有限数）。</summary>
    public static bool ShouldApplyStartSeconds(double startSeconds)
        => !double.IsNaN(startSeconds) && !double.IsInfinity(startSeconds) && startSeconds >= MinStartSeconds;

    /// <summary>将 BiliDesk 的加载选项应用到 Flyleaf Config（支持无引擎测试）。</summary>
    public static void ApplyLoadOptions(Config config, PlaybackMediaSource source, PlaybackLoadOptions options)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (options is null) throw new ArgumentNullException(nameof(options));

        var formatOpts = BuildFormatOptions(options.Referrer, options.UserAgent, source.IsLive);

        config.Demuxer.FormatOpt.Clear();
        config.Demuxer.AudioFormatOpt.Clear();
        foreach (var kv in formatOpts)
        {
            config.Demuxer.FormatOpt[kv.Key] = kv.Value;
            config.Demuxer.AudioFormatOpt[kv.Key] = kv.Value;
        }
        config.Demuxer.FormatOptToUnderlying = true;

        // 严格遵守 Flyleaf 双向联动约束：BufferDuration >= MinBufferDuration
        var minTicks = Math.Max(100L * 10_000, options.MinBufferTicks);
        var maxTicks = Math.Max(minTicks, options.MaxBufferTicks);
        config.Playback.MinBufferDuration = minTicks;
        config.Demuxer.BufferDuration = maxTicks;
        if (config.Demuxer.BufferDuration < config.Playback.MinBufferDuration)
            config.Demuxer.BufferDuration = config.Playback.MinBufferDuration;

        // 禁用包数量上限，确保 25–30 Mbps 4K 高码率流持续预读不被队列上限提前阻塞
        config.Demuxer.BufferPackets = 0;
        config.Demuxer.MaxAudioPackets = 0;
        if (config.Demuxer.IOStreamBufferSize < 0x200000)
            config.Demuxer.IOStreamBufferSize = 0x200000;
        if (config.Demuxer.OpenTimeout <= 0 || config.Demuxer.OpenTimeout > MaxOpenTimeoutTicks)
            config.Demuxer.OpenTimeout = MaxOpenTimeoutTicks;

        // 由 FlyleafPlayerEngine 显式控制 Play() 时序（方便挂接外部音轨/起始定位）
        config.Playback.AutoPlay = false;

        // 硬件解码（D3D11VA）与软解线程数
        config.Video.HWAcceleration = options.HardwareDecoding;
        config.Video.DecoderThreads = options.HardwareDecoding
            ? Math.Max(4, Environment.ProcessorCount)
            : Math.Max(1, options.SoftwareDecodeThreads > 0 ? options.SoftwareDecodeThreads : Environment.ProcessorCount);

        // 保持 FP16 scRGB 管线开启，消除 HDR/杜比视界切换黑屏
        config.Video.AllowHDRSwapchain = true;

        // 禁用在线字幕搜索（B 站字幕由 BiliDesk 自己渲染）
        config.Subtitles.SearchLocal = false;
        config.Subtitles.SearchOnline = false;
    }
}
