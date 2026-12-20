using System;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 52 字节 WAVEFORMATEXTENSIBLE_IEC61937 结构体（用于 WASAPI Exclusive Mode E-AC-3 / Atmos 源码直通）。
/// 字节布局严格对齐 Windows ksmedia.h / mmreg.h。
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WaveFormatExtensibleIec61937
{
    public const ushort WaveFormatExtensibleTag = 0xFFFE;
    public const ushort DefaultChannels = 2;
    public const ushort DefaultBitsPerSample = 16;
    public const ushort DefaultBlockAlign = 4;
    public const ushort DefaultCbSize = 34;
    public const uint SpeakerFrontLeftRight = 0x00000003;

    /// <summary>KSDATAFORMAT_SUBTYPE_IEC61937_DOLBY_DIGITAL_PLUS_ATMOS（优先探测）。</summary>
    public static readonly Guid SubFormatDolbyDigitalPlusAtmos =
        new("0000010a-0cea-0010-8000-00aa00389b71");

    /// <summary>KSDATAFORMAT_SUBTYPE_IEC61937_DOLBY_DIGITAL_PLUS（回退探测）。</summary>
    public static readonly Guid SubFormatDolbyDigitalPlus =
        new("0000000a-0cea-0010-8000-00aa00389b71");

    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;
    public Guid SubFormat;
    public uint dwEncodedSamplesPerSec;
    public uint dwEncodedChannelCount;
    public uint dwAverageBytesPerSec;

    /// <summary>
    /// 按编码采样率构造 E-AC-3 IEC 61937 格式结构。
    /// 48kHz → 192000Hz / 768000B/s；44.1kHz → 176400Hz / 705600B/s；32kHz 及其他采样率返回 false。
    /// </summary>
    public static bool TryCreateForEac3(
        int encodedSampleRate,
        int encodedChannels,
        Guid subFormat,
        out WaveFormatExtensibleIec61937 format)
    {
        uint carrierRate;
        uint avgBytesPerSec;
        switch (encodedSampleRate)
        {
            case 48_000:
                carrierRate = 192_000;
                avgBytesPerSec = 768_000;
                break;
            case 44_100:
                carrierRate = 176_400;
                avgBytesPerSec = 705_600;
                break;
            default:
                // 32kHz 在 HDMI IEC 61937 中不受支持，直接拒绝直通并回退
                format = default;
                return false;
        }

        format = new WaveFormatExtensibleIec61937
        {
            wFormatTag = WaveFormatExtensibleTag,
            nChannels = DefaultChannels,
            nSamplesPerSec = carrierRate,
            nAvgBytesPerSec = avgBytesPerSec,
            nBlockAlign = DefaultBlockAlign,
            wBitsPerSample = DefaultBitsPerSample,
            cbSize = DefaultCbSize,
            wValidBitsPerSample = DefaultBitsPerSample,
            dwChannelMask = SpeakerFrontLeftRight,
            SubFormat = subFormat,
            dwEncodedSamplesPerSec = (uint)encodedSampleRate,
            dwEncodedChannelCount = (uint)Math.Max(1, encodedChannels),
            dwAverageBytesPerSec = 0,
        };
        return true;
    }

    /// <summary>SubFormat 协商顺序：Atmos 优先，DD+ 次之。</summary>
    public static readonly Guid[] Eac3SubFormatPreference =
    {
        SubFormatDolbyDigitalPlusAtmos,
        SubFormatDolbyDigitalPlus,
    };
}
