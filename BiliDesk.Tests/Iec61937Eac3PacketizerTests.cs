using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using BiliDesk.Services.Playback.Audio;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// IEC 61937-3 E-AC-3 封包器与 52 字节 WAVEFORMATEXTENSIBLE_IEC61937 契约测试。
/// 严格锁死 FFmpeg libavformat/spdifenc.c (L141-165) 口径。
/// </summary>
public class Iec61937Eac3PacketizerTests
{
    private static byte[] MakeEac3Frame(int bsid, int fscod, int numblkscod, int strmtyp, int length, byte seed = 0x10)
    {
        var buf = new byte[length];
        buf[0] = 0x0B;
        buf[1] = 0x77;
        buf[2] = (byte)((strmtyp & 0x3) << 6);
        buf[3] = 0x00;
        buf[4] = (byte)(((fscod & 0x3) << 6) | ((numblkscod & 0x3) << 4));
        buf[5] = (byte)((bsid & 0x1F) << 3);
        for (int i = 6; i < length; i++)
            buf[i] = (byte)(seed + (i - 6));
        return buf;
    }

    [Fact]
    public void BurstHeader_PaPbPcPdBytes_AndFixed24576FrameWithZeroPadding()
    {
        // 偶数长度载荷
        var payload = new byte[] { 0x0B, 0x77, 0x11, 0x22, 0x33, 0x44 };
        var frame = Iec61937Eac3Packetizer.BuildBurstFrame(payload, ptsTicks: 123_456);

        Assert.Equal(24_576, frame.Data.Length);
        Assert.Equal(payload.Length, frame.PayloadBytes);
        Assert.Equal(123_456, frame.PtsTicks);

        // Pa = 0xF872, Pb = 0x4E1F, Pc = 0x0015 (禁止混入 bitstream_mode), Pd = 字节长度 (6, 绝不是 48!)
        Assert.Equal(0x72, frame.Data[0]);
        Assert.Equal(0xF8, frame.Data[1]);
        Assert.Equal(0x1F, frame.Data[2]);
        Assert.Equal(0x4E, frame.Data[3]);
        Assert.Equal(0x15, frame.Data[4]);
        Assert.Equal(0x00, frame.Data[5]);
        Assert.Equal((ushort)payload.Length, BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(6, 2)));
        Assert.NotEqual((ushort)(payload.Length * 8), BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(6, 2)));

        // 16-bit 字节序交换
        Assert.Equal(0x77, frame.Data[8]);
        Assert.Equal(0x0B, frame.Data[9]);
        Assert.Equal(0x22, frame.Data[10]);
        Assert.Equal(0x11, frame.Data[11]);
        Assert.Equal(0x44, frame.Data[12]);
        Assert.Equal(0x33, frame.Data[13]);

        // 尾部全零填充
        for (int i = 14; i < frame.Data.Length; i++)
            Assert.Equal(0, frame.Data[i]);
    }

    [Fact]
    public void OddLengthPayload_TrailingByteIsMsbAligned_AndPdRemainsExactOddByteLength()
    {
        var payload = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
        var frame = Iec61937Eac3Packetizer.BuildBurstFrame(payload, ptsTicks: 999);

        Assert.Equal(5, BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(6, 2)));
        Assert.Equal(0xBB, frame.Data[8]);
        Assert.Equal(0xAA, frame.Data[9]);
        Assert.Equal(0xDD, frame.Data[10]);
        Assert.Equal(0xCC, frame.Data[11]);
        // last_byte << 8 -> 0xEE00 -> little-endian bytes [0x00, 0xEE]
        Assert.Equal(0x00, frame.Data[12]);
        Assert.Equal(0xEE, frame.Data[13]);
        Assert.Equal(0x00, frame.Data[14]);
        Assert.Equal(0x00, frame.Data[24_575]);
    }

    [Theory]
    [InlineData(0, 6)] // numblkscod=0 -> repeat 6
    [InlineData(1, 3)] // numblkscod=1 -> repeat 3
    [InlineData(2, 2)] // numblkscod=2 -> repeat 2
    [InlineData(3, 1)] // numblkscod=3 -> repeat 1
    public void Eac3Repeat_AggregatesUntilSixBlocks(int numblkscod, int expectedCount)
    {
        var pkt = new Iec61937Eac3Packetizer();
        Iec61937BurstFrame burst = default;

        for (int i = 0; i < expectedCount; i++)
        {
            var part = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: numblkscod, strmtyp: 0, length: 10, seed: (byte)i);
            Assert.False(pkt.PushPacket(part, ptsTicks: 1000 + i * 100, out burst));
        }
        Assert.Equal(10 * expectedCount, pkt.BufferedBytes);

        // E-AC-3 (bsid > 10) 默认等待下一独立帧到达再输出上一组，保留尾随附属子流
        var nextGroup = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: numblkscod, strmtyp: 0, length: 10, seed: 0x50);
        Assert.True(pkt.PushPacket(nextGroup, ptsTicks: 9999, out burst));
        Assert.Equal(10 * expectedCount, burst.PayloadBytes);
        Assert.Equal(1000, burst.PtsTicks);
        Assert.Equal(24_576, burst.Data.Length);
        Assert.Equal(10, pkt.BufferedBytes);

        Assert.True(pkt.TryFlush(out var tail));
        Assert.Equal(10, tail.PayloadBytes);
        Assert.Equal(9999, tail.PtsTicks);
        Assert.Equal(0, pkt.BufferedBytes);
    }

    [Fact]
    public void DependentSubstream_MergedIntoCurrentBurstWithoutCountingAsIndependentFrame()
    {
        var pkt = new Iec61937Eac3Packetizer();
        var indep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 0, length: 12); // repeat=2
        var dep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 1, length: 8);
        var indep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 0, length: 12);
        var dep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 1, length: 8);
        var indep3 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 0, length: 12);

        Assert.False(pkt.PushPacket(indep1, ptsTicks: 500, out _));
        Assert.False(pkt.PushPacket(dep1, ptsTicks: 500, out _));
        Assert.False(pkt.PushPacket(indep2, ptsTicks: 600, out _));
        Assert.False(pkt.PushPacket(dep2, ptsTicks: 600, out _));
        Assert.True(pkt.PushPacket(indep3, ptsTicks: 700, out var burst));
        Assert.Equal(40, burst.PayloadBytes);
        Assert.Equal(500, burst.PtsTicks);

        Assert.True(pkt.TryFlush(out var tail));
        Assert.Equal(12, tail.PayloadBytes);
        Assert.Equal(700, tail.PtsTicks);
    }

    [Fact]
    public void LegacyBsidOrFscod3_StandardAc3EmitsImmediately_WhileEac3DefersToBoundary()
    {
        var pkt = new Iec61937Eac3Packetizer();
        var ac3 = MakeEac3Frame(bsid: 8, fscod: 0, numblkscod: 0, strmtyp: 0, length: 16);
        Assert.True(pkt.PushPacket(ac3, ptsTicks: 100, out var burst1));
        Assert.Equal(16, burst1.PayloadBytes);
        Assert.Equal(0, pkt.BufferedBytes);

        // E-AC-3 (bsid > 10) fscod=3 同样 targetRepeat=1，但启用边界延迟以保留可能紧随的附属子流
        var fscod3 = MakeEac3Frame(bsid: 16, fscod: 3, numblkscod: 0, strmtyp: 0, length: 14);
        Assert.False(pkt.PushPacket(fscod3, ptsTicks: 200, out _));
        Assert.Equal(14, pkt.BufferedBytes);
        Assert.True(pkt.TryFlush(out var burst2));
        Assert.Equal(14, burst2.PayloadBytes);
        Assert.Equal(200, burst2.PtsTicks);
    }

    [Fact]
    public void Reset_ClearsPartiallyAggregatedBuffer()
    {
        var pkt = new Iec61937Eac3Packetizer();
        var part = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 12); // repeat=3
        Assert.False(pkt.PushPacket(part, ptsTicks: 100, out _));
        Assert.True(pkt.BufferedBytes > 0);

        pkt.Reset();
        Assert.Equal(0, pkt.BufferedBytes);
    }

    [Fact]
    public void WaveFormatExtensibleIec61937_LayoutAndSampleRateRules()
    {
        Assert.Equal(52, Marshal.SizeOf<WaveFormatExtensibleIec61937>());
        Assert.Equal(new Guid("0000010a-0cea-0010-8000-00aa00389b71"), WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos);
        Assert.Equal(new Guid("0000000a-0cea-0010-8000-00aa00389b71"), WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus);

        Assert.True(WaveFormatExtensibleIec61937.TryCreateForEac3(48_000, 6, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, out var f48));
        Assert.Equal((ushort)0xFFFE, f48.wFormatTag);
        Assert.Equal((ushort)34, f48.cbSize);
        Assert.Equal((ushort)2, f48.nChannels);
        Assert.Equal((ushort)16, f48.wBitsPerSample);
        Assert.Equal((ushort)4, f48.nBlockAlign);
        Assert.Equal(192_000u, f48.nSamplesPerSec);
        Assert.Equal(768_000u, f48.nAvgBytesPerSec);
        Assert.Equal(WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, f48.SubFormat);

        Assert.True(WaveFormatExtensibleIec61937.TryCreateForEac3(44_100, 6, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus, out var f44));
        Assert.Equal(176_400u, f44.nSamplesPerSec);
        Assert.Equal(705_600u, f44.nAvgBytesPerSec);

        // 32kHz 在 HDMI IEC 61937 中不受支持，必须拒绝
        Assert.False(WaveFormatExtensibleIec61937.TryCreateForEac3(32_000, 6, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, out _));
        Assert.False(WaveFormatExtensibleIec61937.TryCreateForEac3(96_000, 6, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus, out _));
    }

    [Theory]
    [InlineData(8, 0x40)]
    [InlineData(8, 0x7F)]
    [InlineData(10, 0x40)]
    [InlineData(10, 0x7F)]
    public void StandardAc3_Byte2HighBits01_NotMisreadAsDependentSubstream(int bsid, byte crc1HighByte)
    {
        var pkt = new Iec61937Eac3Packetizer();
        var ac3 = MakeEac3Frame(bsid: bsid, fscod: 0, numblkscod: 0, strmtyp: 0, length: 16);
        ac3[2] = crc1HighByte; // 标准 AC-3 字节 2 为 crc1，高两位为 01 时严禁误判为 strmtyp == 1

        Assert.True(pkt.PushPacket(ac3, ptsTicks: 1234, out var burst));
        Assert.Equal(16, burst.PayloadBytes);
        Assert.Equal(1234, burst.PtsTicks);
        Assert.Equal(0, pkt.BufferedBytes);
    }

    [Fact]
    public void TrailingDependentSubstream_IsPreservedInInitialGroup_AndDrainedOnTryFlush()
    {
        var pkt = new Iec61937Eac3Packetizer();
        var indep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x10);
        var dep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 1, length: 8, seed: 0x20);
        var indep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x30);
        var dep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 1, length: 8, seed: 0x40);
        var indep3 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x50);

        // 起播首组 E-AC-3 (bsid > 10) 默认等待下一独立帧，首个 Atmos 附属子流 dep1 完整并入首个 burst
        Assert.False(pkt.PushPacket(indep1, ptsTicks: 100, out _));
        Assert.False(pkt.PushPacket(dep1, ptsTicks: 100, out _));
        Assert.Equal(20, pkt.BufferedBytes);

        // indep2 到达时输出 indep1 + dep1
        Assert.True(pkt.PushPacket(indep2, ptsTicks: 200, out var b1));
        Assert.Equal(20, b1.PayloadBytes);
        Assert.Equal(100, b1.PtsTicks);
        Assert.Equal(indep1[1], b1.Data[8]);
        Assert.Equal(indep1[0], b1.Data[9]);
        Assert.Equal(dep1[1], b1.Data[8 + 12]);
        Assert.Equal(dep1[0], b1.Data[9 + 12]);

        Assert.False(pkt.PushPacket(dep2, ptsTicks: 200, out _));
        Assert.True(pkt.PushPacket(indep3, ptsTicks: 300, out var b2));
        Assert.Equal(20, b2.PayloadBytes);
        Assert.Equal(200, b2.PtsTicks);
        Assert.Equal(indep2[1], b2.Data[8]);
        Assert.Equal(indep2[0], b2.Data[9]);
        Assert.Equal(indep2[3], b2.Data[10]);
        Assert.Equal(indep2[2], b2.Data[11]);

        // 流结束可由 TryFlush 排空尾组 indep3
        Assert.True(pkt.TryFlush(out var b3));
        Assert.Equal(12, b3.PayloadBytes);
        Assert.Equal(300, b3.PtsTicks);
        Assert.False(pkt.TryFlush(out _));
    }

    [Fact]
    public void Reset_PreservesFirstPostSeekDependentSubstream_AndDropsOrphanLeadingDependent()
    {
        var pkt = new Iec61937Eac3Packetizer();
        var stale = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x01);
        Assert.False(pkt.PushPacket(stale, ptsTicks: 10, out _));

        pkt.Reset();
        Assert.Equal(0, pkt.BufferedBytes);

        // Seek 后首个到达的若是孤立附属子流，仍必须丢弃且绝不拼入下一独立帧头部
        var orphanDep = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 1, length: 8, seed: 0x11);
        Assert.False(pkt.PushPacket(orphanDep, ptsTicks: 5000, out _));
        Assert.Equal(0, pkt.BufferedBytes);

        // Seek 后首组独立帧 + Atmos 附属子流必须完整并入同一个 burst（零丢弃）
        var seekIndep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x22);
        var seekDep1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 1, length: 8, seed: 0x33);
        var seekIndep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12, seed: 0x44);
        var seekDep2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 1, length: 8, seed: 0x55);

        Assert.False(pkt.PushPacket(seekIndep1, ptsTicks: 5100, out _));
        Assert.False(pkt.PushPacket(seekDep1, ptsTicks: 5100, out _));
        Assert.True(pkt.PushPacket(seekIndep2, ptsTicks: 5200, out var firstAfterSeek));
        Assert.Equal(20, firstAfterSeek.PayloadBytes);
        Assert.Equal(5100, firstAfterSeek.PtsTicks);
        Assert.Equal(seekIndep1[1], firstAfterSeek.Data[8]);
        Assert.Equal(seekIndep1[0], firstAfterSeek.Data[9]);
        Assert.Equal(seekIndep1[3], firstAfterSeek.Data[10]);
        Assert.Equal(seekIndep1[2], firstAfterSeek.Data[11]);
        Assert.Equal(seekDep1[1], firstAfterSeek.Data[8 + 12]);
        Assert.Equal(seekDep1[0], firstAfterSeek.Data[9 + 12]);

        Assert.False(pkt.PushPacket(seekDep2, ptsTicks: 5200, out _));
        Assert.True(pkt.TryFlush(out var tailAfterSeek));
        Assert.Equal(20, tailAfterSeek.PayloadBytes);
        Assert.Equal(5200, tailAfterSeek.PtsTicks);
        Assert.False(pkt.TryFlush(out _));
    }

    [Fact]
    public void PushPacket_OverflowWithBufferedData_FlushesPreviousAndPreservesNewValidPacket()
    {
        var pkt = new Iec61937Eac3Packetizer();
        // numblkscod=1 -> repeat=3
        var f1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 12_000, seed: 0x10);
        var f2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 12_000, seed: 0x20);
        var f3 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 1_000, seed: 0x30);

        Assert.False(pkt.PushPacket(f1, ptsTicks: 100, out _));
        Assert.False(pkt.PushPacket(f2, ptsTicks: 200, out _));
        Assert.Equal(24_000, pkt.BufferedBytes);

        // 24,000 + 1,000 > MaxPayloadBytes(24,568)：应先输出已聚合的 24,000B，再保留合法的 f3 开启新一组
        Assert.True(pkt.PushPacket(f3, ptsTicks: 300, out var flushed));
        Assert.Equal(24_000, flushed.PayloadBytes);
        Assert.Equal(100, flushed.PtsTicks);
        Assert.Equal(1_000, pkt.BufferedBytes);

        Assert.True(pkt.TryFlush(out var tail));
        Assert.Equal(1_000, tail.PayloadBytes);
        Assert.Equal(300, tail.PtsTicks);
        Assert.Equal(f3[7], tail.Data[Iec61937Eac3Packetizer.BurstHeaderSize + 6]);
        Assert.Equal(f3[6], tail.Data[Iec61937Eac3Packetizer.BurstHeaderSize + 7]);
    }

    [Fact]
    public void PushPacket_OverflowWithOversizedOrDependentPacket_FlushesPreviousWithoutCorruptingNextGroup()
    {
        // 单包超限非法输入：空缓存直接丢弃
        var emptyPkt = new Iec61937Eac3Packetizer();
        var oversized = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: Iec61937Eac3Packetizer.MaxPayloadBytes + 1);
        Assert.False(emptyPkt.PushPacket(oversized, ptsTicks: 1, out _));
        Assert.Equal(0, emptyPkt.BufferedBytes);

        // 缓存已有数据时来超限单包：刷出前一组，丢弃非法单包
        var pkt = new Iec61937Eac3Packetizer();
        var valid = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 120);
        Assert.False(pkt.PushPacket(valid, ptsTicks: 42, out _));
        Assert.True(pkt.PushPacket(oversized, ptsTicks: 99, out var flushed));
        Assert.Equal(120, flushed.PayloadBytes);
        Assert.Equal(42, flushed.PtsTicks);
        Assert.Equal(0, pkt.BufferedBytes);

        // 缓存溢出时来附属子流：刷出前一组，不得把附属子流当成新一组头部
        var pktDep = new Iec61937Eac3Packetizer();
        var big1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 24_000);
        var depOverflow = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 1, length: 1_000);
        Assert.False(pktDep.PushPacket(big1, ptsTicks: 50, out _));
        Assert.True(pktDep.PushPacket(depOverflow, ptsTicks: 60, out var flushedDep));
        Assert.Equal(24_000, flushedDep.PayloadBytes);
        Assert.Equal(50, flushedDep.PtsTicks);
        Assert.Equal(0, pktDep.BufferedBytes);
    }

    [Fact]
    public void PushPacket_SwitchFromEac3ToStandardAc3_ResetsDeferFlagAndEmitsCleanly()
    {
        // 1) 未满组的 E-AC-3 切入标准 AC-3：复位 _deferUntilNextIndependent，凑够 repeat 后立即输出
        var pkt1 = new Iec61937Eac3Packetizer();
        var eac3Part = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 2, strmtyp: 0, length: 12); // repeat=2
        var ac3 = MakeEac3Frame(bsid: 8, fscod: 0, numblkscod: 0, strmtyp: 0, length: 16);
        Assert.False(pkt1.PushPacket(eac3Part, ptsTicks: 100, out _));
        Assert.True(pkt1.PushPacket(ac3, ptsTicks: 200, out var combined));
        Assert.Equal(28, combined.PayloadBytes);
        Assert.Equal(0, pkt1.BufferedBytes);

        // 2) 已满组待延迟的 E-AC-3 切到标准 AC-3：先输出 E-AC-3，随后新 AC-3 不再被延迟标志滞留
        var pkt2 = new Iec61937Eac3Packetizer();
        var eac3Full = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 12); // repeat=1
        var ac3First = MakeEac3Frame(bsid: 8, fscod: 0, numblkscod: 0, strmtyp: 0, length: 16);
        var ac3Second = MakeEac3Frame(bsid: 8, fscod: 0, numblkscod: 0, strmtyp: 0, length: 18);
        Assert.False(pkt2.PushPacket(eac3Full, ptsTicks: 300, out _));
        Assert.True(pkt2.PushPacket(ac3First, ptsTicks: 400, out var outEac3));
        Assert.Equal(12, outEac3.PayloadBytes);
        Assert.Equal(300, outEac3.PtsTicks);
        Assert.True(pkt2.PushPacket(ac3Second, ptsTicks: 500, out var outAc3First));
        Assert.Equal(16, outAc3First.PayloadBytes);
        Assert.Equal(400, outAc3First.PtsTicks);
        Assert.True(pkt2.TryFlush(out var outAc3Second));
        Assert.Equal(18, outAc3Second.PayloadBytes);
        Assert.Equal(500, outAc3Second.PtsTicks);
    }

    [Fact]
    public void PushPacket_DeferredFullGroupFollowedByOversizedEac3Independent_FlushesPreviousAndResetsDeferState()
    {
        var pkt = new Iec61937Eac3Packetizer();
        // 先聚满 1 组 E-AC-3 (bsid=16, numblkscod=3 -> repeat=1)，处于 _deferUntilNextIndependent=true 待延迟输出态
        var validFull = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 120, seed: 0x11);
        var oversizedEac3 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: Iec61937Eac3Packetizer.MaxPayloadBytes + 1, seed: 0x22);

        Assert.False(pkt.PushPacket(validFull, ptsTicks: 100, out _));
        Assert.Equal(120, pkt.BufferedBytes);

        // 超大 E-AC-3 独立帧到达：先输出前一组，再丢弃自身并复位延迟标志
        Assert.True(pkt.PushPacket(oversizedEac3, ptsTicks: 200, out var flushed));
        Assert.Equal(120, flushed.PayloadBytes);
        Assert.Equal(100, flushed.PtsTicks);
        Assert.Equal(0, pkt.BufferedBytes);

        // 若延迟标志已正确复位，随后到达的孤立附属子流仍会被安全隔离，再来的正常 E-AC-3 组完整封包输出
        var nextValid1 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 20, seed: 0x33);
        var nextValid2 = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: 24, seed: 0x44);
        Assert.False(pkt.PushPacket(nextValid1, ptsTicks: 300, out _));
        Assert.True(pkt.PushPacket(nextValid2, ptsTicks: 400, out var emitted));
        Assert.Equal(20, emitted.PayloadBytes);
        Assert.Equal(300, emitted.PtsTicks);
        Assert.True(pkt.TryFlush(out var tail));
        Assert.Equal(24, tail.PayloadBytes);
        Assert.Equal(400, tail.PtsTicks);
    }

    [Fact]
    public void WaveFormatExtensibleIec61937_TryCreateForEac3_PopulatesEncodedMetadataAndClampsChannels()
    {
        Assert.Equal(
            [WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus],
            WaveFormatExtensibleIec61937.Eac3SubFormatPreference);

        foreach (var (channels, expected) in new[] { (6, 6u), (8, 8u), (0, 1u), (-2, 1u) })
        {
            Assert.True(WaveFormatExtensibleIec61937.TryCreateForEac3(
                48_000, channels, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlusAtmos, out var fmt));
            Assert.Equal(48_000u, fmt.dwEncodedSamplesPerSec);
            Assert.Equal(expected, fmt.dwEncodedChannelCount);
            Assert.Equal(0u, fmt.dwAverageBytesPerSec);
            Assert.Equal((ushort)16, fmt.wValidBitsPerSample);
            Assert.Equal(WaveFormatExtensibleIec61937.SpeakerFrontLeftRight, fmt.dwChannelMask);
        }

        foreach (var badRate in new[] { 0, -48_000 })
        {
            Assert.False(WaveFormatExtensibleIec61937.TryCreateForEac3(
                badRate, 6, WaveFormatExtensibleIec61937.SubFormatDolbyDigitalPlus, out var badFmt));
            Assert.Equal(default, badFmt);
        }
    }

    [Fact]
    public void PushPacket_RecordsDropCountersAndInvokesDiagnosticCallback()
    {
        var diagnostics = new System.Collections.Generic.List<string>();
        var pkt = new Iec61937Eac3Packetizer(diagnostics.Add);

        // 单包超限：递增 DroppedOversizedPackets 并记录诊断
        var oversized = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 3, strmtyp: 0, length: Iec61937Eac3Packetizer.MaxPayloadBytes + 1);
        Assert.False(pkt.PushPacket(oversized, ptsTicks: 100, out _));
        Assert.Equal(1, pkt.DroppedOversizedPackets);
        Assert.Equal(0, pkt.DroppedDependentOverflowPackets);
        Assert.Single(diagnostics);
        Assert.Contains("超限", diagnostics[0]);

        // 缓存溢出附属子流：递增 DroppedDependentOverflowPackets 并记录诊断
        var big = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 0, length: 24_000);
        var depOverflow = MakeEac3Frame(bsid: 16, fscod: 0, numblkscod: 1, strmtyp: 1, length: 1_000);
        Assert.False(pkt.PushPacket(big, ptsTicks: 200, out _));
        Assert.True(pkt.PushPacket(depOverflow, ptsTicks: 300, out var flushed));
        Assert.Equal(24_000, flushed.PayloadBytes);
        Assert.Equal(1, pkt.DroppedOversizedPackets);
        Assert.Equal(1, pkt.DroppedDependentOverflowPackets);
        Assert.Equal(2, diagnostics.Count);
        Assert.Contains("附属子流", diagnostics[1]);
    }
}
