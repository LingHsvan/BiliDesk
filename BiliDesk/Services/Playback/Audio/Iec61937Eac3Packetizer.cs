using System;
using System.Buffers.Binary;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>已完成 IEC 61937-3 封包的 24,576 字节直通帧。</summary>
public readonly record struct Iec61937BurstFrame(byte[] Data, int PayloadBytes, long PtsTicks);

/// <summary>
/// IEC 61937-3 E-AC-3 封包器（严格对齐 FFmpeg libavformat/spdifenc.c &amp; spdif.h）：
///   · Preamble（8 字节，4 个 16-bit 小端字）：Pa=0xF872, Pb=0x4E1F, Pc=0x0015（禁混 bitstream_mode）,
///     Pd=payloadByteLength（单位为字节 bytes，严禁乘 8）；
///   · 当 bsid &gt; 10 &amp;&amp; fscod != 3 时，按 eac3_repeat[4] = {6, 3, 2, 1} 聚满 6 个音频块（1,536 samples）再封包；
///   · 附属 substream（strmtyp == 1）并入当前聚合缓存，不计入独立帧数；
///   · 固定输出 24,576 字节帧，载荷区执行 16-bit 字节交换，奇数末尾字节按 last_byte &lt;&lt; 8 MSB 对齐，尾部补 0。
/// </summary>
public sealed class Iec61937Eac3Packetizer
{
    public const ushort SyncWordPa = 0xF872;
    public const ushort SyncWordPb = 0x4E1F;
    public const ushort BurstInfoPcEac3 = 0x0015; // 21 (IEC61937_EAC3)
    public const int BurstHeaderSize = 8;
    public const int FrameSizeBytes = 24_576;     // 4 * 6144
    public const int MaxPayloadBytes = FrameSizeBytes - BurstHeaderSize;

    private static readonly int[] Eac3Repeat = { 6, 3, 2, 1 };

    private readonly byte[] _buffer = new byte[MaxPayloadBytes];
    private int _filledBytes;
    private int _independentFrames;
    private int _targetRepeat = 1;
    private long _burstPtsTicks;

    public int BufferedBytes => _filledBytes;

    public void Reset()
    {
        _filledBytes = 0;
        _independentFrames = 0;
        _targetRepeat = 1;
        _burstPtsTicks = 0;
    }

    public bool PushPacket(ReadOnlySpan<byte> data, long ptsTicks, out Iec61937BurstFrame burst)
    {
        burst = default;
        if (data.Length < 6)
            return false;

        int bsid = data[5] >> 3;
        int fscod = data[4] >> 6;
        int strmtyp = (data[2] >> 6) & 0x3;

        if (_filledBytes == 0)
        {
            _burstPtsTicks = ptsTicks;
            _independentFrames = 0;
            if (bsid > 10 && fscod != 3)
            {
                int numblkscod = (data[4] & 0x30) >> 4;
                _targetRepeat = Eac3Repeat[numblkscod];
            }
            else
            {
                _targetRepeat = 1;
            }
        }

        if (_filledBytes + data.Length > MaxPayloadBytes)
        {
            Reset();
            return false;
        }

        data.CopyTo(_buffer.AsSpan(_filledBytes));
        _filledBytes += data.Length;

        // 仅在独立帧（strmtyp != 1）时累加计数；附属 Atmos/7.1 子流并入当前聚合缓存
        if (strmtyp != 1)
            _independentFrames++;

        if (_independentFrames < _targetRepeat)
            return false;

        var frame = BuildBurstFrame(_buffer.AsSpan(0, _filledBytes), _burstPtsTicks);
        Reset();
        burst = frame;
        return true;
    }

    /// <summary>直接将完整载荷封装为固定 24,576 字节的 IEC 61937-3 E-AC-3 帧。</summary>
    public static Iec61937BurstFrame BuildBurstFrame(ReadOnlySpan<byte> payload, long ptsTicks)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"载荷长度 {payload.Length} 超过上限 {MaxPayloadBytes} 字节。");

        var frame = new byte[FrameSizeBytes];
        Span<byte> dst = frame;

        // 8 字节 Preamble（4 个 16-bit 小端字）
        BinaryPrimitives.WriteUInt16LittleEndian(dst[0..2], SyncWordPa);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], SyncWordPb);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..6], BurstInfoPcEac3);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], (ushort)payload.Length); // 单位：bytes

        // 16-bit 字节交换（等价 ff_spdif_bswap_buf16）
        int offset = BurstHeaderSize;
        int evenLen = payload.Length & ~1;
        for (int i = 0; i < evenLen; i += 2)
        {
            dst[offset + i] = payload[i + 1];
            dst[offset + i + 1] = payload[i];
        }

        // 奇数长度末尾字节：last_byte << 8（MSB 对齐，按小端 16-bit 写入 [0x00, last_byte]）
        if ((payload.Length & 1) != 0)
        {
            ushort lastWord = (ushort)(payload[^1] << 8);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset + evenLen, 2), lastWord);
        }

        // 其余尾部字节已由 new byte[FrameSizeBytes] 默认零填充
        return new Iec61937BurstFrame(frame, payload.Length, ptsTicks);
    }
}
