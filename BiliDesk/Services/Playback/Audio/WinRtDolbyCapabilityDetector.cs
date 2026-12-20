using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.Core;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 检测 WinRT 是否具备可解码 Dolby Atmos (E-AC-3 JOC) 依赖子流的第三方扩展（如 Dolby Access / Dolby Audio Extensions），
/// 显式规避系统内置 CLSID_CMSDDPlusDecMFT（Msauddecmft.dll）跳过 dependent substreams 的限制。
/// </summary>
public static class WinRtDolbyCapabilityDetector
{
    public const string InboxDdPlusDecoderName = "Microsoft Dolby Digital Plus Decoder MFT";
    public const string InboxDdPlusClsid = "CLSID_CMSDDPlusDecMFT";

    /// <summary>
    /// 评估音轨打开后的解码器支持状态。
    /// 仅当 DecoderStatus == FullySupported 且非系统内置 MFT 独占时才判定为完整支持 Atmos。
    /// </summary>
    public static WinRtDolbyProbeResult EvaluateTrackSupport(
        MediaDecoderStatus decoderStatus,
        bool hasNonInboxAtmosDecoder,
        string? decoderDisplayName = null)
    {
        var statusName = decoderStatus.ToString();
        if (decoderStatus != MediaDecoderStatus.FullySupported)
        {
            return new WinRtDolbyProbeResult(
                Supported: false,
                IsInboxFallbackOnly: false,
                DecoderStatusName: statusName,
                DecoderDisplayName: decoderDisplayName,
                FailureReason: $"AudioTrackSupportInfo.DecoderStatus={statusName}，不支持完整杜比解码");
        }

        if (!hasNonInboxAtmosDecoder)
        {
            return new WinRtDolbyProbeResult(
                Supported: false,
                IsInboxFallbackOnly: true,
                DecoderStatusName: statusName,
                DecoderDisplayName: decoderDisplayName ?? InboxDdPlusDecoderName,
                FailureReason: "仅检测到系统内置 Microsoft Dolby Digital Plus Decoder MFT，无法解码 Atmos 依赖子流");
        }

        return new WinRtDolbyProbeResult(
            Supported: true,
            IsInboxFallbackOnly: false,
            DecoderStatusName: statusName,
            DecoderDisplayName: decoderDisplayName);
    }

    /// <summary>判定 CodecInfo 显示名称是否属于系统内置不支持 Atmos JOC 的基础 DD+ MFT。</summary>
    public static bool IsInboxDdPlusDecoder(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        return displayName.Contains(InboxDdPlusDecoderName, StringComparison.OrdinalIgnoreCase)
            || displayName.Contains(InboxDdPlusClsid, StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("msauddecmft", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判定 CodecInfo 显示名称是否为 Dolby Access / Dolby Audio Extensions 等支持 JOC 的扩展解码器。</summary>
    public static bool IsDolbyExtensionDecoder(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName) || IsInboxDdPlusDecoder(displayName)) return false;
        return displayName.Contains("Dolby", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Atmos", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>实时通过 WinRT CodecQuery 枚举 E-AC-3 解码器扩展。</summary>
    public static async Task<WinRtDolbyProbeResult> ProbeAsync()
    {
        try
        {
            var query = new CodecQuery();
            var decoders = await query.FindAllAsync(
                CodecKind.Audio,
                CodecCategory.Decoder,
                CodecSubtypes.AudioFormatDolbyDDPlus);

            return EvaluateCodecInfos(decoders.Select(d => d.DisplayName));
        }
        catch (Exception ex)
        {
            return new WinRtDolbyProbeResult(
                Supported: false,
                IsInboxFallbackOnly: false,
                FailureReason: $"CodecQuery 探测失败: {ex.Message}");
        }
    }

    public static WinRtDolbyProbeResult EvaluateCodecInfos(IEnumerable<string?> displayNames)
    {
        bool sawInbox = false;
        foreach (var name in displayNames)
        {
            if (IsDolbyExtensionDecoder(name))
            {
                return new WinRtDolbyProbeResult(
                    Supported: true,
                    IsInboxFallbackOnly: false,
                    DecoderStatusName: "ExtensionInstalled",
                    DecoderDisplayName: name);
            }
            if (IsInboxDdPlusDecoder(name))
                sawInbox = true;
        }

        if (sawInbox)
        {
            return new WinRtDolbyProbeResult(
                Supported: false,
                IsInboxFallbackOnly: true,
                DecoderStatusName: "InboxOnly",
                DecoderDisplayName: InboxDdPlusDecoderName,
                FailureReason: "仅检测到系统内置 Microsoft Dolby Digital Plus Decoder MFT，未安装 Dolby Access 扩展");
        }

        return new WinRtDolbyProbeResult(
            Supported: false,
            IsInboxFallbackOnly: false,
            DecoderStatusName: "Missing",
            FailureReason: "未检测到 E-AC-3 / Dolby Atmos 解码器");
    }
}
