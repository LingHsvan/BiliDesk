using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 检测 WinRT 是否具备可用的 E-AC-3 / Dolby Digital Plus 解码器。
/// Windows 11 开启 Dolby Access（Dolby Atmos for Home Theater / Headphones）后，
/// WinRT MediaPlayer 依赖系统官方 Microsoft Dolby Digital Plus Decoder MFT 配合
/// Windows Spatial Audio / Dolby MAT 管线输出全景声，因此只要存在可用 E-AC-3 解码器即放行路由 B。
/// </summary>
public static class WinRtDolbyCapabilityDetector
{
    public const string InboxDdPlusDecoderName = "Microsoft Dolby Digital Plus Decoder MFT";
    public const string InboxDdPlusClsid = "CLSID_CMSDDPlusDecMFT";

    /// <summary>
    /// 评估音轨打开后的解码器支持状态。
    /// 以 DecoderStatus == FullySupported 为核心放行条件，不再因仅检测到系统官方 DD+ MFT 而拦截。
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

        var isInboxOnly = !hasNonInboxAtmosDecoder;
        return new WinRtDolbyProbeResult(
            Supported: true,
            IsInboxFallbackOnly: isInboxOnly,
            DecoderStatusName: statusName,
            DecoderDisplayName: isInboxOnly
                ? (decoderDisplayName ?? InboxDdPlusDecoderName)
                : decoderDisplayName);
    }

    /// <summary>判定 CodecInfo 显示名称是否属于系统官方内置 DD+ MFT。</summary>
    public static bool IsInboxDdPlusDecoder(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        return displayName.Contains(InboxDdPlusDecoderName, StringComparison.OrdinalIgnoreCase)
            || displayName.Contains(InboxDdPlusClsid, StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("msauddecmft", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判定 CodecInfo 显示名称是否为第三方 Dolby Access / Dolby Audio Extensions 等扩展解码器。</summary>
    public static bool IsDolbyExtensionDecoder(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName) || IsInboxDdPlusDecoder(displayName)) return false;
        return displayName.Contains("Dolby", StringComparison.OrdinalIgnoreCase)
            || displayName.Contains("Atmos", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>实时通过 WinRT CodecQuery 枚举 E-AC-3 解码器扩展。</summary>
    public static async Task<WinRtDolbyProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var query = new CodecQuery();
            var decoders = await query.FindAllAsync(
                CodecKind.Audio,
                CodecCategory.Decoder,
                CodecSubtypes.AudioFormatDolbyDDPlus).AsTask(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return EvaluateCodecInfos(decoders.Select(d => d.DisplayName));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
        string? inboxDecoderName = null;
        string? fallbackDecoderName = null;
        foreach (var name in displayNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;

            if (IsDolbyExtensionDecoder(name))
            {
                return new WinRtDolbyProbeResult(
                    Supported: true,
                    IsInboxFallbackOnly: false,
                    DecoderStatusName: "ExtensionInstalled",
                    DecoderDisplayName: name);
            }

            if (IsInboxDdPlusDecoder(name))
            {
                inboxDecoderName ??= name;
                continue;
            }

            fallbackDecoderName ??= name;
        }

        if (inboxDecoderName != null)
        {
            return new WinRtDolbyProbeResult(
                Supported: true,
                IsInboxFallbackOnly: true,
                DecoderStatusName: "InboxOnly",
                DecoderDisplayName: inboxDecoderName);
        }

        if (fallbackDecoderName != null)
        {
            return new WinRtDolbyProbeResult(
                Supported: true,
                IsInboxFallbackOnly: false,
                DecoderStatusName: "DecoderAvailable",
                DecoderDisplayName: fallbackDecoderName);
        }

        return new WinRtDolbyProbeResult(
            Supported: false,
            IsInboxFallbackOnly: false,
            DecoderStatusName: "Missing",
            FailureReason: "未检测到 E-AC-3 / Dolby Atmos 解码器");
    }
}
