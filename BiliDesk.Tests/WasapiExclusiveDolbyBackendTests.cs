using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services.Playback.Audio;
using Flyleaf.FFmpeg;
using FlyleafLib.MediaFramework.MediaDecoder;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// WasapiExclusiveDolbyBackend 队列背压、Flush/渲染线程并发安全与格式校验回归测试。
/// </summary>
public class WasapiExclusiveDolbyBackendTests
{
    private static RawAudioPacket MakeEac3SingleBurstPacket(
        ushort seq,
        AVCodecID codecId = AVCodecID.Eac3,
        int sampleRate = 48_000,
        long ptsTicks = 0)
    {
        // bsid=16 (data[5]=0x80), fscod=0 (48kHz), numblkscod=3 (data[4]=0x30 -> repeat=1)
        var data = new byte[8];
        data[0] = 0x0B;
        data[1] = 0x77;
        data[2] = 0x00;
        data[3] = 0x00;
        data[4] = 0x30;
        data[5] = 0x80;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(6, 2), seq);

        return new RawAudioPacket(
            data,
            ptsTicks,
            ptsTicks,
            320_000,
            ptsTicks,
            1,
            10_000_000,
            codecId,
            sampleRate,
            6);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + Math.Max(50L, (long)timeout.TotalMilliseconds);
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException($"等待条件超时 ({timeout.TotalMilliseconds:0}ms)");
            await Task.Yield();
        }
    }

    private static ushort ReadBurstSeq(byte[] burstFrame)
    {
        // BuildBurstFrame 做 16-bit 字节序交换：原 big-endian [seqHi, seqLo] 变为 little-endian [seqLo, seqHi]
        return BinaryPrimitives.ReadUInt16LittleEndian(burstFrame.AsSpan(Iec61937Eac3Packetizer.BurstHeaderSize + 6, 2));
    }

    [Fact]
    public async Task QueueBackpressure_PreservesHeadFrames_AndBlocksUntilConsumed()
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000);

        // E-AC-3 (bsid > 10) 保留 1 组边界缓存，推入 QueueCapacity + 1 个包使队列恰好入满 QueueCapacity 个 burst
        for (ushort i = 0; i <= WasapiExclusiveDolbyBackend.QueueCapacity; i++)
        {
            var pkt = MakeEac3SingleBurstPacket(i, ptsTicks: i * 320_000L);
            Assert.True(backend.OnRawAudioPacket(in pkt));
        }

        Assert.Equal(WasapiExclusiveDolbyBackend.QueueCapacity, backend.QueuedBurstCount);

        var enteredWait = new ManualResetEventSlim(false);
        var waitTask = Task.Run(() =>
        {
            enteredWait.Set();
            return backend.WaitForQueueCapacity(CancellationToken.None);
        });

        Assert.True(enteredWait.Wait(TimeSpan.FromSeconds(2)));
        await WaitUntilAsync(() => backend.BackpressureWaiterCountForTest == 1, TimeSpan.FromSeconds(2));
        await Task.Yield();
        Assert.False(waitTask.IsCompleted); // 队列满时必须阻塞，不得丢弃前段音频

        var firstOut = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
        backend.RenderIntoBufferForTest(firstOut);
        Assert.Equal((ushort)0, ReadBurstSeq(firstOut)); // 首帧必须仍是 seq=0，前段未丢失

        Assert.True(await waitTask.WaitAsync(TimeSpan.FromSeconds(2)));

        // 再压入第 66 帧，将缓存中的 seq=64 冲入队列，全部剩余 64 帧须严格按 FIFO 顺序输出 (seq 1..64)
        var extra = MakeEac3SingleBurstPacket((ushort)(WasapiExclusiveDolbyBackend.QueueCapacity + 1), ptsTicks: 65 * 320_000L);
        Assert.True(backend.OnRawAudioPacket(in extra));
        Assert.Equal(WasapiExclusiveDolbyBackend.QueueCapacity, backend.QueuedBurstCount);

        var outBuf = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
        for (ushort expected = 1; expected <= WasapiExclusiveDolbyBackend.QueueCapacity; expected++)
        {
            backend.RenderIntoBufferForTest(outBuf);
            Assert.Equal(expected, ReadBurstSeq(outBuf));
        }
    }

    [Fact]
    public async Task WaitForQueueCapacity_UnblocksImmediatelyOnCancelFlushAndStop()
    {
        // 1) CancellationToken 取消唤醒
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            backend.EnableTestSession(48_000);
            for (ushort i = 0; i <= WasapiExclusiveDolbyBackend.QueueCapacity; i++)
            {
                var pkt = MakeEac3SingleBurstPacket(i);
                Assert.True(backend.OnRawAudioPacket(in pkt));
            }

            using var cts = new CancellationTokenSource();
            var task = Task.Run(() => backend.WaitForQueueCapacity(cts.Token));
            await WaitUntilAsync(() => backend.BackpressureWaiterCountForTest == 1, TimeSpan.FromSeconds(2));
            cts.Cancel();
            Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(2)));
        }

        // 2) OnRawAudioFlushed 唤醒
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            backend.EnableTestSession(48_000);
            for (ushort i = 0; i <= WasapiExclusiveDolbyBackend.QueueCapacity; i++)
            {
                var pkt = MakeEac3SingleBurstPacket(i);
                Assert.True(backend.OnRawAudioPacket(in pkt));
            }

            var task = Task.Run(() => backend.WaitForQueueCapacity(CancellationToken.None));
            await WaitUntilAsync(() => backend.BackpressureWaiterCountForTest == 1, TimeSpan.FromSeconds(2));
            backend.OnRawAudioFlushed();
            Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(2)));
        }

        // 3) Stop 唤醒
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            backend.EnableTestSession(48_000);
            for (ushort i = 0; i <= WasapiExclusiveDolbyBackend.QueueCapacity; i++)
            {
                var pkt = MakeEac3SingleBurstPacket(i);
                Assert.True(backend.OnRawAudioPacket(in pkt));
            }

            var task = Task.Run(() => backend.WaitForQueueCapacity(CancellationToken.None));
            await WaitUntilAsync(() => backend.BackpressureWaiterCountForTest == 1, TimeSpan.FromSeconds(2));
            backend.Stop();
            Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(2)));
        }
    }

    [Fact]
    public async Task ConcurrentPacketPush_UnalignedRender_AndFlush_DoesNotThrow()
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var errors = new List<Exception>();
        var errLock = new object();

        void Record(Exception ex)
        {
            lock (errLock) errors.Add(ex);
        }

        var producer = Task.Run(() =>
        {
            ushort seq = 0;
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var pkt = MakeEac3SingleBurstPacket(seq++, ptsTicks: seq * 320_000L);
                    backend.OnRawAudioPacket(in pkt);
                    if (backend.QueuedBurstCount > WasapiExclusiveDolbyBackend.QueueCapacity * 2)
                        Thread.Yield();
                }
            }
            catch (Exception ex) { Record(ex); }
        });

        var renderer = Task.Run(() =>
        {
            // 故意使用非 24576 整除的缓冲区长度，迫使 FillOutputBuffer 跨多次调用持有 _pendingBurst / _pendingOffset
            var buf = new byte[4096 + 137];
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    backend.RenderIntoBufferForTest(buf);
                }
            }
            catch (Exception ex) { Record(ex); }
        });

        var flusher = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    backend.OnRawAudioFlushed();
                    Thread.SpinWait(50);
                }
            }
            catch (Exception ex) { Record(ex); }
        });

        await Task.WhenAll(producer, renderer, flusher);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(AVCodecID.Aac, 48_000)]
    [InlineData(AVCodecID.Ac3, 48_000)]
    [InlineData(AVCodecID.Eac3, 44_100)]
    [InlineData(AVCodecID.Eac3, 32_000)]
    public void OnRawAudioPacket_RejectsCodecOrSampleRateMismatch_AndRaisesFaulted(AVCodecID codecId, int sampleRate)
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(negotiatedSampleRate: 48_000);

        string? faultReason = null;
        int faultCount = 0;
        backend.Faulted += msg =>
        {
            faultReason = msg;
            Interlocked.Increment(ref faultCount);
        };

        var pkt = MakeEac3SingleBurstPacket(1, codecId, sampleRate);
        Assert.False(backend.OnRawAudioPacket(in pkt));
        Assert.Equal(1, faultCount);
        Assert.False(string.IsNullOrWhiteSpace(faultReason));

        // 故障后重复包不再重复触发 Faulted，且返回 false 交回软解
        Assert.False(backend.OnRawAudioPacket(in pkt));
        Assert.Equal(1, faultCount);
    }

    private sealed class FakeRenderClient(Func<uint, (int hr, IntPtr ptr)> onGetBuffer) : IAudioRenderClient
    {
        public int GetBuffer(uint numFramesRequested, out IntPtr ppData)
        {
            var res = onGetBuffer(numFramesRequested);
            ppData = res.ptr;
            return res.hr;
        }

        public int ReleaseBuffer(uint numFramesWritten, uint dwFlags) => 0;
    }

    private sealed class FakeWasapiClockSource : IWasapiClockSource
    {
        public ulong PositionBytes { get; set; }
        public int GetFrequency(out ulong frequency)
        {
            frequency = 768_000;
            return 0;
        }
        public int GetPosition(out ulong position, out ulong qpcPosition)
        {
            position = PositionBytes;
            qpcPosition = 0;
            return 0;
        }
    }

    [Fact]
    public void RunRenderIteration_BufferTooLargeWhileNotPaused_DoesNotFaultOrStop()
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000);

        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        var rc = new FakeRenderClient(_ => (WasapiConstants.AUDCLNT_E_BUFFER_TOO_LARGE, IntPtr.Zero));
        backend.RunRenderIterationForTest(rc, bufferFrames: 6144);

        Assert.True(backend.IsRunningForTest);
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void RunRenderIteration_ExceptionReleasesBackpressureAndDeduplicatesFaulted()
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000);

        for (ushort i = 0; i <= WasapiExclusiveDolbyBackend.QueueCapacity; i++)
        {
            var pkt = MakeEac3SingleBurstPacket(i, ptsTicks: i * 320_000L);
            Assert.True(backend.OnRawAudioPacket(in pkt));
        }
        Assert.False(backend.HasQueueSpaceForTest);

        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        var rc = new FakeRenderClient(_ => throw new System.Runtime.InteropServices.COMException("device invalidated", unchecked((int)0x88890004)));
        backend.RunRenderIterationForTest(rc, bufferFrames: 6144);

        Assert.False(backend.IsRunningForTest);
        Assert.True(backend.HasQueueSpaceForTest);
        Assert.Equal(1, faultCount);

        // 重复故障不得二次派发 Faulted
        backend.SignalFaultForTest("duplicate");
        Assert.Equal(1, faultCount);
    }

    [Fact]
    public void RenderIntoBuffer_UnderrunSilence_IsDeductedFromClock()
    {
        var clockSource = new FakeWasapiClockSource { PositionBytes = 0 };
        var clock = new WasapiExclusiveAudioClock(clockSource, () => 0, deferHwOrigin: true) { IsActive = true };
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock);

        Assert.Equal(0L, clock.GetPositionTicks());

        // 空队列下渲染 1 帧（24,576 字节 = 32ms @ 768,000 B/s）并同步推进模拟硬件位置
        var silenceOut = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
        backend.RenderIntoBufferForTest(silenceOut);
        clockSource.PositionBytes += (ulong)silenceOut.Length;

        Assert.Equal(0L, clock.GetPositionTicks());
    }

    private sealed class FakeAudioClient(Func<int> onStart) : IAudioClient
    {
        public int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid) => 0;
        public int GetBufferSize(out uint pNumBufferFrames) { pNumBufferFrames = 6144; return 0; }
        public int GetStreamLatency(out long phnsLatency) { phnsLatency = 0; return 0; }
        public int GetCurrentPadding(out uint pNumPaddingFrames) { pNumPaddingFrames = 0; return 0; }
        public int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch) { ppClosestMatch = IntPtr.Zero; return 0; }
        public int GetMixFormat(out IntPtr ppDeviceFormat) { ppDeviceFormat = IntPtr.Zero; return 0; }
        public int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod) { phnsDefaultDevicePeriod = 0; phnsMinimumDevicePeriod = 0; return 0; }
        public int Start() => onStart();
        public int Stop() => 0;
        public int Reset() => 0;
        public int SetEventHandle(IntPtr eventHandle) => 0;
        public int GetService(ref Guid riid, out object ppv) { ppv = null!; return unchecked((int)0x80004002); }
    }

    [Fact]
    public void Seek_WhenAudioClientStartReturnsFailureHresult_SignalsFaultAndReleasesBackpressure()
    {
        var ac = new FakeAudioClient(() => unchecked((int)0x88890004)); // AUDCLNT_E_DEVICE_INVALIDATED
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock: null, audioClient: ac);

        for (ushort i = 0; i < WasapiExclusiveDolbyBackend.QueueCapacity; i++)
        {
            var pkt = MakeEac3SingleBurstPacket(i, ptsTicks: i * 320_000L);
            Assert.True(backend.OnRawAudioPacket(in pkt));
        }
        // Seek 会先清空队列，再模拟重启失败
        int faultCount = 0;
        string? faultReason = null;
        backend.Faulted += msg =>
        {
            faultReason = msg;
            Interlocked.Increment(ref faultCount);
        };

        backend.Seek(12.5);

        Assert.False(backend.IsRunningForTest);
        Assert.True(backend.HasQueueSpaceForTest);
        Assert.Equal(1, faultCount);
        Assert.Contains("Seek", faultReason);
        Assert.Contains("88890004", faultReason, StringComparison.OrdinalIgnoreCase);

        backend.SignalFaultForTest("duplicate");
        Assert.Equal(1, faultCount);
    }

    [Fact]
    public void Seek_WhenAudioClientStartThrows_SignalsFaultAndStopsRunning()
    {
        var ac = new FakeAudioClient(() => throw new System.Runtime.InteropServices.COMException("restart boom", unchecked((int)0x88890004)));
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock: null, audioClient: ac);

        int faultCount = 0;
        string? faultReason = null;
        backend.Faulted += msg =>
        {
            faultReason = msg;
            Interlocked.Increment(ref faultCount);
        };

        backend.Seek(3.0);

        Assert.False(backend.IsRunningForTest);
        Assert.True(backend.HasQueueSpaceForTest);
        Assert.Equal(1, faultCount);
        Assert.Contains("Seek", faultReason);
        Assert.Contains("restart boom", faultReason);
    }

    [Fact]
    public void Seek_WhenAudioClientStartReturnsNotStopped_DoesNotFault()
    {
        var ac = new FakeAudioClient(() => unchecked((int)0x88890005)); // AUDCLNT_E_NOT_STOPPED
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock: null, audioClient: ac);

        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        backend.Seek(5.0);

        Assert.True(backend.IsRunningForTest);
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public async Task Play_And_Dispose_SerializeOnStateAndRenderIoGates()
    {
        var enteredStart = new ManualResetEventSlim(false);
        var releaseStart = new ManualResetEventSlim(false);
        var startFinished = false;
        var ac = new FakeAudioClient(() =>
        {
            enteredStart.Set();
            Assert.True(releaseStart.Wait(TimeSpan.FromSeconds(5)));
            Volatile.Write(ref startFinished, true);
            return 0;
        });

        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock: null, audioClient: ac);
        backend.Pause();

        var playTask = Task.Run(() => backend.Play());
        Assert.True(enteredStart.Wait(TimeSpan.FromSeconds(2)));

        // Dispose 会依次调用 Stop 与 CleanupCom：必须等待持有 _stateGate -> _renderIoGate 的 Play 退出后才能返回
        var disposeTask = Task.Run(() => backend.Dispose());
        await WaitUntilAsync(() => backend.IsDisposedForTest && backend.StateGateWaiterCountForTest >= 1, TimeSpan.FromSeconds(2));
        await Task.Yield();
        Assert.False(disposeTask.IsCompleted);
        Assert.False(Volatile.Read(ref startFinished));

        releaseStart.Set();
        await Task.WhenAll(playTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref startFinished));
    }

    [Fact]
    public async Task StartAsync_WithCanceledToken_ReturnsFalseWithoutFaulting()
    {
        using var backend = new WasapiExclusiveDolbyBackend();
        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var req = new AudioRouteRequest
        {
            AudioTrackId = 30250,
            AudioCodecs = "ec-3",
            SampleRate = 48_000,
            Channels = 6,
            PassthroughEnabled = true,
        };
        Assert.False(await backend.StartAsync(req, cts.Token));
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void ReanchorClockIfUnanchored_ReanchorsOnlyWhenUnanchoredAndValid()
    {
        var clockSource = new FakeWasapiClockSource { PositionBytes = 0 };
        var clock = new WasapiExclusiveAudioClock(clockSource, () => 0, deferHwOrigin: true) { IsActive = true };
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock);

        // 模拟预 Seek 将时钟基线设在 53.5s，但尚未收到首个 E-AC-3 聚合包
        clock.ResetAnchor(535_000_000L);
        clock.IsDiscontinuous = false;
        Assert.Equal(535_000_000L, clock.GetPositionTicks());

        // 无效参数拒绝
        Assert.False(backend.ReanchorClockIfUnanchored(-1));
        Assert.False(backend.ReanchorClockIfUnanchored(double.NaN));
        Assert.False(backend.ReanchorClockIfUnanchored(double.PositiveInfinity));

        // 未锚定时允许按视频实际关键帧 50.0s 重锚，并置位 IsDiscontinuous
        Assert.True(backend.ReanchorClockIfUnanchored(50.0));
        Assert.True(clock.IsDiscontinuous);
        Assert.Equal(500_000_000L, clock.GetPositionTicks());

        // 首组到达并在下一独立帧推进完成正式锚定后，不得再被 ReanchorClockIfUnanchored 覆盖
        var firstPkt = MakeEac3SingleBurstPacket(1, ptsTicks: 502_000_000L);
        var secondPkt = MakeEac3SingleBurstPacket(2, ptsTicks: 505_000_000L);
        Assert.True(backend.OnRawAudioPacket(in firstPkt));
        Assert.True(backend.OnRawAudioPacket(in secondPkt));
        clock.IsDiscontinuous = false;
        Assert.Equal(502_000_000L, clock.GetPositionTicks());

        Assert.False(backend.ReanchorClockIfUnanchored(40.0));
        Assert.False(clock.IsDiscontinuous);
        Assert.Equal(502_000_000L, clock.GetPositionTicks());

        // Flush 后恢复未锚定态，允许再次重锚
        backend.OnRawAudioFlushed();
        Assert.True(backend.ReanchorClockIfUnanchored(42.5));
        Assert.True(clock.IsDiscontinuous);
        Assert.Equal(425_000_000L, clock.GetPositionTicks());

        // Dispose 后拒绝
        backend.Dispose();
        Assert.False(backend.ReanchorClockIfUnanchored(10.0));
    }

    [Fact]
    public void FlushEndOfStream_DrainsLastEac3GroupWithDependentSubstream_AndAnchorsAndIsIdempotent()
    {
        var clockSource = new FakeWasapiClockSource { PositionBytes = 0 };
        var clock = new WasapiExclusiveAudioClock(clockSource, () => 0, deferHwOrigin: true) { IsActive = true };
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock);

        var indepData = new byte[] { 0x0B, 0x77, 0x00, 0x00, 0x30, 0x80, 0x12, 0x34 };
        var depData = new byte[] { 0x0B, 0x77, 0x40, 0x00, 0x30, 0x80 };
        var indepPkt = new RawAudioPacket(indepData, 10_000_000L, 10_000_000L, 320_000, 10_000_000L, 1, 10_000_000, AVCodecID.Eac3, 48_000, 6);
        var depPkt = new RawAudioPacket(depData, 10_000_000L, 10_000_000L, 0, 10_000_000L, 1, 10_000_000, AVCodecID.Eac3, 48_000, 6);

        Assert.True(backend.OnRawAudioPacket(in indepPkt));
        Assert.True(backend.OnRawAudioPacket(in depPkt));
        Assert.Equal(0, backend.QueuedBurstCount);

        // 流尾排空应将 indep + dep 完整尾组入队并完成时钟锚定
        Assert.True(backend.FlushEndOfStream());
        Assert.Equal(1, backend.QueuedBurstCount);
        Assert.Equal(10_000_000L, clock.GetPositionTicks());

        var outBuf = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
        backend.RenderIntoBufferForTest(outBuf);
        Assert.Equal((ushort)(indepData.Length + depData.Length), BinaryPrimitives.ReadUInt16LittleEndian(outBuf.AsSpan(6, 2)));
        Assert.Equal(indepData[1], outBuf[Iec61937Eac3Packetizer.BurstHeaderSize]);
        Assert.Equal(indepData[0], outBuf[Iec61937Eac3Packetizer.BurstHeaderSize + 1]);
        Assert.Equal(depData[3], outBuf[Iec61937Eac3Packetizer.BurstHeaderSize + indepData.Length + 2]);
        Assert.Equal(depData[2], outBuf[Iec61937Eac3Packetizer.BurstHeaderSize + indepData.Length + 3]);

        // 幂等：再次调用返回 false
        Assert.False(backend.FlushEndOfStream());

        // 队列恰好剩 1 槽位时 FlushEndOfStream 入队需同步关闭背压信号
        for (ushort i = 0; i < WasapiExclusiveDolbyBackend.QueueCapacity; i++)
        {
            var pkt = MakeEac3SingleBurstPacket(i, ptsTicks: (i + 2) * 320_000L);
            Assert.True(backend.OnRawAudioPacket(in pkt));
        }
        Assert.Equal(WasapiExclusiveDolbyBackend.QueueCapacity - 1, backend.QueuedBurstCount);
        Assert.True(backend.HasQueueSpaceForTest);
        Assert.True(backend.FlushEndOfStream());
        Assert.Equal(WasapiExclusiveDolbyBackend.QueueCapacity, backend.QueuedBurstCount);
        Assert.False(backend.HasQueueSpaceForTest);

        backend.Stop();
        Assert.False(backend.FlushEndOfStream());
        backend.Dispose();
        Assert.False(backend.FlushEndOfStream());
    }

    private sealed class EventHandleCaptureAudioClient : IAudioClient
    {
        public IntPtr CapturedHandle { get; private set; }
        public int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid) => 0;
        public int GetBufferSize(out uint pNumBufferFrames) { pNumBufferFrames = 6144; return 0; }
        public int GetStreamLatency(out long phnsLatency) { phnsLatency = 0; return 0; }
        public int GetCurrentPadding(out uint pNumPaddingFrames) { pNumPaddingFrames = 0; return 0; }
        public int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch) { ppClosestMatch = IntPtr.Zero; return 0; }
        public int GetMixFormat(out IntPtr ppDeviceFormat) { ppDeviceFormat = IntPtr.Zero; return 0; }
        public int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod) { phnsDefaultDevicePeriod = 0; phnsMinimumDevicePeriod = 0; return 0; }
        public int Start() => 0;
        public int Stop() => 0;
        public int Reset() => 0;
        public int SetEventHandle(IntPtr eventHandle) { CapturedHandle = eventHandle; return 0; }
        public int GetService(ref Guid riid, out object ppv) { ppv = null!; return unchecked((int)0x80004002); }
    }

    [Fact]
    public async Task StartAsync_AfterDispose_ReturnsFalseWithoutFaulting()
    {
        var backend = new WasapiExclusiveDolbyBackend();
        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        backend.Dispose();

        var validReq = new AudioRouteRequest
        {
            AudioTrackId = 30250,
            AudioCodecs = "ec-3",
            SampleRate = 48_000,
            Channels = 6,
            PassthroughEnabled = true,
        };
        var invalidRateReq = validReq with { SampleRate = 32_000 };

        Assert.False(await backend.StartAsync(validReq, CancellationToken.None));
        Assert.False(await backend.StartAsync(invalidRateReq, CancellationToken.None));
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void TryPublishInitializedResources_RejectsDisposedAndCanceled_AndSetEventHandleSafeBalancesRefCount()
    {
        var backend = new WasapiExclusiveDolbyBackend();
        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = new EventHandleCaptureAudioClient();
        IAudioRenderClient? renderClient = null;
        IComAudioClock? clockCom = null;
        AutoResetEvent? ev = new(false);
        WasapiExclusiveAudioClock? clock = null;

        try
        {
            Assert.Equal(0, WasapiExclusiveDolbyBackend.SetEventHandleSafe(audioClient, ev));
            Assert.NotEqual(IntPtr.Zero, ((EventHandleCaptureAudioClient)audioClient).CapturedHandle);

            // 取消令牌：拒绝发布并保留本地引用交由调用方释放
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            int threadStarts = 0;
            Assert.False(backend.TryPublishInitializedResources(
                ref enumerator, ref device, ref audioClient, ref renderClient, ref clockCom, ref ev, ref clock,
                bufferFrames: 6144, sampleRate: 48_000, bytesPerSec: 768_000, Guid.Empty, cts.Token,
                startRenderThread: () => threadStarts++));
            Assert.Equal(0, threadStarts);
            Assert.NotNull(ev);
            Assert.False(backend.IsRunningForTest);

            // 已销毁：拒绝发布且不触发 Faulted
            backend.Dispose();
            Assert.False(backend.TryPublishInitializedResources(
                ref enumerator, ref device, ref audioClient, ref renderClient, ref clockCom, ref ev, ref clock,
                bufferFrames: 6144, sampleRate: 48_000, bytesPerSec: 768_000, Guid.Empty, CancellationToken.None,
                startRenderThread: () => threadStarts++));
            Assert.Equal(0, threadStarts);
            Assert.NotNull(ev);
            Assert.False(backend.IsRunningForTest);
            Assert.Equal(0, faultCount);
        }
        finally
        {
            ev?.Dispose();
        }
        Assert.Throws<ObjectDisposedException>(() => ev.WaitOne(0));
    }

    [Fact]
    public async Task TryPublishInitializedResources_ConcurrentWithDispose_NeverFaultsOrLeaksRunningState()
    {
        var enteredStart = new ManualResetEventSlim(false);
        var releaseStart = new ManualResetEventSlim(false);
        var blockingAc = new FakeAudioClient(() =>
        {
            enteredStart.Set();
            Assert.True(releaseStart.Wait(TimeSpan.FromSeconds(5)));
            return 0;
        });

        var backend = new WasapiExclusiveDolbyBackend();
        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);
        backend.EnableTestSession(48_000, clock: null, audioClient: blockingAc);
        backend.Pause();

        // 持锁阻塞 Dispose，使并发 TryPublishInitializedResources 与 Dispose 在 _stateGate -> _renderIoGate 上严格串行
        var playTask = Task.Run(() => backend.Play());
        Assert.True(enteredStart.Wait(TimeSpan.FromSeconds(2)));

        var disposeTask = Task.Run(() => backend.Dispose());
        await WaitUntilAsync(() => backend.IsDisposedForTest && backend.StateGateWaiterCountForTest >= 1, TimeSpan.FromSeconds(2));

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = new EventHandleCaptureAudioClient();
        IAudioRenderClient? renderClient = null;
        IComAudioClock? clockCom = null;
        AutoResetEvent? ev = new(false);
        WasapiExclusiveAudioClock? clock = null;
        int threadStarts = 0;

        var publishTask = Task.Run(() => backend.TryPublishInitializedResources(
            ref enumerator, ref device, ref audioClient, ref renderClient, ref clockCom, ref ev, ref clock,
            bufferFrames: 6144, sampleRate: 48_000, bytesPerSec: 768_000, Guid.Empty, CancellationToken.None,
            startRenderThread: () => threadStarts++));

        await WaitUntilAsync(() => backend.StateGateWaiterCountForTest >= 2, TimeSpan.FromSeconds(2));
        await Task.Yield();
        Assert.False(disposeTask.IsCompleted);
        Assert.False(publishTask.IsCompleted);

        releaseStart.Set();
        await Task.WhenAll(playTask, disposeTask, publishTask).WaitAsync(TimeSpan.FromSeconds(5));

        bool published = await publishTask;
        if (!published)
        {
            Assert.Equal(0, threadStarts);
            Assert.NotNull(ev);
            ev!.Dispose();
        }
        else
        {
            // 若 publish 先拿到锁，随后 Dispose 必须已完成清理并关闭事件句柄
            Assert.Null(ev);
        }

        Assert.False(backend.IsRunningForTest);
        Assert.Equal(0, faultCount);
    }

    [Fact]
    public void Dispose_NeverSignalsFault_WhenBufferEventDisposedOrRenderLoopThrowsAfterDispose()
    {
        var backend = new WasapiExclusiveDolbyBackend();
        int faultCount = 0;
        backend.Faulted += _ => Interlocked.Increment(ref faultCount);
        backend.EnableTestSession(48_000);

        backend.Dispose();
        backend.SignalFaultForTest("post-dispose fault");

        var throwingClient = new FullFakeRenderClient(_ => throw new ObjectDisposedException("renderClient"));
        backend.RunRenderIterationForTest(throwingClient, 6144);

        Assert.Equal(0, faultCount);
        Assert.False(backend.IsRunningForTest);
    }

    [Fact]
    public void SetPlaybackRate_KeepsHardwareClockAtOneX()
    {
        var logs = new List<string>();
        var clock = new WasapiExclusiveAudioClock(new DummyWasapiClockSource());
        using var backend = new WasapiExclusiveDolbyBackend(logs.Add);
        backend.EnableTestSession(48_000, clock: clock);

        backend.SetPlaybackRate(2.0);
        Assert.Equal(1.0, clock.PlaybackRate);
        Assert.Single(logs);

        backend.SetPlaybackRate(1.0);
        Assert.Equal(1.0, clock.PlaybackRate);
        Assert.Single(logs);
    }

    [Fact]
    public void FlushEndOfStream_DrainsBufferedTailGroupAndAnchorsClock()
    {
        var clock = new WasapiExclusiveAudioClock(new DummyWasapiClockSource()) { IsActive = true };
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock: clock);

        var pkt = MakeEac3SingleBurstPacket(seq: 7, ptsTicks: TimeSpan.FromSeconds(12).Ticks);
        Assert.True(backend.OnRawAudioPacket(in pkt));
        Assert.Equal(0, backend.QueuedBurstCount);

        Assert.True(backend.FlushEndOfStream());
        Assert.Equal(1, backend.QueuedBurstCount);
        Assert.Equal(TimeSpan.FromSeconds(12).Ticks, clock.GetPositionTicks());

        var outBuf = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
        backend.RenderIntoBufferForTest(outBuf);
        Assert.Equal((ushort)7, ReadBurstSeq(outBuf));
        Assert.False(backend.FlushEndOfStream());
    }

    private sealed class DummyWasapiClockSource : IWasapiClockSource
    {
        public int GetFrequency(out ulong frequency) { frequency = 768_000; return 0; }
        public int GetPosition(out ulong position, out ulong qpcPosition) { position = 0; qpcPosition = 0; return 0; }
    }

    private sealed class FullFakeRenderClient(
        Func<uint, (int hr, IntPtr ptr)> onGetBuffer,
        Func<uint, uint, int>? onReleaseBuffer = null) : IAudioRenderClient
    {
        public int GetBuffer(uint numFramesRequested, out IntPtr ppData)
        {
            var res = onGetBuffer(numFramesRequested);
            ppData = res.ptr;
            return res.hr;
        }

        public int ReleaseBuffer(uint numFramesWritten, uint dwFlags)
            => onReleaseBuffer != null ? onReleaseBuffer(numFramesWritten, dwFlags) : 0;
    }

    [Fact]
    public void RunRenderIteration_FaultedCallback_DispatchedOutsideRenderIoGate()
    {
        // GetBuffer 返回错误码
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            backend.EnableTestSession(48_000);
            bool pauseCompletedInCallback = false;
            backend.Faulted += _ =>
            {
                pauseCompletedInCallback = Task.Run(() => backend.Pause()).Wait(TimeSpan.FromSeconds(2));
            };

            var rc = new FullFakeRenderClient(_ => (unchecked((int)0x88890004), IntPtr.Zero));
            backend.RunRenderIterationForTest(rc, bufferFrames: 6144);
            Assert.True(pauseCompletedInCallback);
            Assert.False(backend.IsRunningForTest);
        }

        // ReleaseBuffer 返回错误码
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            backend.EnableTestSession(48_000);
            bool pauseCompletedInCallback = false;
            backend.Faulted += _ =>
            {
                pauseCompletedInCallback = Task.Run(() => backend.Pause()).Wait(TimeSpan.FromSeconds(2));
            };

            var buf = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                var rc = new FullFakeRenderClient(
                    _ => (0, pin.AddrOfPinnedObject()),
                    (_, _) => unchecked((int)0x88890004));
                backend.RunRenderIterationForTest(rc, bufferFrames: 6144);
            }
            finally
            {
                pin.Free();
            }

            Assert.True(pauseCompletedInCallback);
            Assert.False(backend.IsRunningForTest);
        }
    }

    [Fact]
    public void Play_And_Seek_FaultedCallback_DispatchedOutsideStateAndRenderIoGates()
    {
        // Play 启动失败时 Faulted 回调在锁外派发（跨线程 Pause/Dispose 不死锁）
        {
            var ac = new FakeAudioClient(() => unchecked((int)0x88890004));
            var backend = new WasapiExclusiveDolbyBackend();
            backend.EnableTestSession(48_000, clock: null, audioClient: ac);
            backend.Pause();

            bool disposeCompletedInCallback = false;
            backend.Faulted += _ =>
            {
                disposeCompletedInCallback = Task.Run(() => backend.Dispose()).Wait(TimeSpan.FromSeconds(2));
            };

            backend.Play();
            Assert.True(disposeCompletedInCallback);
            Assert.False(backend.IsRunningForTest);
        }

        // Seek 重启失败时 Faulted 回调在锁外派发（跨线程 Pause 不死锁）
        using (var backend = new WasapiExclusiveDolbyBackend())
        {
            var ac = new FakeAudioClient(() => unchecked((int)0x88890004));
            backend.EnableTestSession(48_000, clock: null, audioClient: ac);

            bool pauseCompletedInCallback = false;
            backend.Faulted += _ =>
            {
                pauseCompletedInCallback = Task.Run(() => backend.Pause()).Wait(TimeSpan.FromSeconds(2));
            };

            backend.Seek(4.0);
            Assert.True(pauseCompletedInCallback);
            Assert.False(backend.IsRunningForTest);
        }
    }

    [Fact]
    public async Task RecordUnderrunSilenceBytes_IgnoresStaleEpoch_AndRemainderNeverNegative()
    {
        var clockSource = new FakeWasapiClockSource { PositionBytes = 0 };
        var clock = new WasapiExclusiveAudioClock(clockSource, () => 0, deferHwOrigin: true) { IsActive = true };
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock);

        int epochBeforeFlush = backend.FlushEpochForTest;
        clock.ResetAnchor(0);
        Assert.Equal(0L, clock.GetPositionTicks()); // 锁存硬件基线 0
        clockSource.PositionBytes = 768_000;
        backend.OnRawAudioFlushed();
        int epochAfterFlush = backend.FlushEpochForTest;
        Assert.NotEqual(epochBeforeFlush, epochAfterFlush);

        // 陈旧 epoch 的欠载静音扣减必须被丢弃，时钟与余数均不受影响
        backend.RecordUnderrunSilenceBytesForTest(Iec61937Eac3Packetizer.FrameSizeBytes, epochBeforeFlush);
        Assert.Equal(0L, backend.UnderrunSilenceRemainderForTest);
        Assert.Equal(10_000_000L, clock.GetPositionTicks());

        // 当前 epoch 的正常扣减生效且余数非负
        backend.RecordUnderrunSilenceBytesForTest(Iec61937Eac3Packetizer.FrameSizeBytes, epochAfterFlush);
        Assert.True(backend.UnderrunSilenceRemainderForTest >= 0);
        Assert.Equal(10_000_000L - 320_000L, clock.GetPositionTicks());

        // 并发欠载渲染与 Flush 压测：余数始终 >= 0 且不抛异常
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var errors = new List<Exception>();
        var errLock = new object();
        void RecordErr(Exception ex) { lock (errLock) errors.Add(ex); }

        var renderer = Task.Run(() =>
        {
            var outBuf = new byte[4096];
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    backend.RenderIntoBufferForTest(outBuf);
                    if (backend.UnderrunSilenceRemainderForTest < 0)
                        RecordErr(new InvalidOperationException($"余数为负: {backend.UnderrunSilenceRemainderForTest}"));
                }
            }
            catch (Exception ex) { RecordErr(ex); }
        });

        var flusher = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    backend.OnRawAudioFlushed();
                    Thread.SpinWait(20);
                }
            }
            catch (Exception ex) { RecordErr(ex); }
        });

        await Task.WhenAll(renderer, flusher);
        Assert.Empty(errors);
        Assert.True(backend.UnderrunSilenceRemainderForTest >= 0);
    }

    private sealed class StopSpyAudioClient : IAudioClient
    {
        public int StopCalls;
        public int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid) => 0;
        public int GetBufferSize(out uint pNumBufferFrames) { pNumBufferFrames = 6144; return 0; }
        public int GetStreamLatency(out long phnsLatency) { phnsLatency = 0; return 0; }
        public int GetCurrentPadding(out uint pNumPaddingFrames) { pNumPaddingFrames = 0; return 0; }
        public int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch) { ppClosestMatch = IntPtr.Zero; return 0; }
        public int GetMixFormat(out IntPtr ppDeviceFormat) { ppDeviceFormat = IntPtr.Zero; return 0; }
        public int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod) { phnsDefaultDevicePeriod = 0; phnsMinimumDevicePeriod = 0; return 0; }
        public int Start() => 0;
        public int Stop() { Interlocked.Increment(ref StopCalls); return 0; }
        public int Reset() => 0;
        public int SetEventHandle(IntPtr eventHandle) => 0;
        public int GetService(ref Guid riid, out object ppv) { ppv = null!; return unchecked((int)0x80004002); }
    }

    [Fact]
    public void MuteAndZeroVolume_OutputSilenceWhileConsumingBurstsAndAdvancingClockWithoutPause()
    {
        var clockSource = new FakeWasapiClockSource { PositionBytes = 0 };
        var clock = new WasapiExclusiveAudioClock(clockSource, () => 0, deferHwOrigin: true) { IsActive = true };
        var ac = new StopSpyAudioClient();
        using var backend = new WasapiExclusiveDolbyBackend();
        backend.EnableTestSession(48_000, clock, ac);

        for (ushort i = 0; i < 6; i++)
        {
            var pkt = MakeEac3SingleBurstPacket(i, ptsTicks: i * 320_000L);
            Assert.True(backend.OnRawAudioPacket(in pkt));
        }
        // E-AC-3 bsid > 10 保留 1 组边界缓存，队列内已有 5 个 burst (seq 0..4)
        Assert.Equal(5, backend.QueuedBurstCount);
        Assert.Equal(0L, clock.GetPositionTicks());

        var outBuf = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];

        // 1) SetMute(true)：输出全零静音，照常出队消费 burst，时钟持续推进且不调用 Pause/Stop
        backend.SetMute(true);
        Assert.True(backend.IsMutedForTest);
        backend.RenderIntoBufferForTest(outBuf);
        clockSource.PositionBytes += (ulong)outBuf.Length;
        Assert.All(outBuf, b => Assert.Equal(0, b));
        Assert.Equal(4, backend.QueuedBurstCount);
        Assert.Equal(320_000L, clock.GetPositionTicks());
        Assert.Equal(0, ac.StopCalls);

        // 2) 显式静音期间调用非零 SetVolume(80) 不解除静音
        backend.SetVolume(80);
        Assert.True(backend.IsMutedForTest);
        backend.RenderIntoBufferForTest(outBuf);
        clockSource.PositionBytes += (ulong)outBuf.Length;
        Assert.All(outBuf, b => Assert.Equal(0, b));
        Assert.Equal(3, backend.QueuedBurstCount);
        Assert.Equal(640_000L, clock.GetPositionTicks());

        // 3) 解除静音后恢复原样未缩放输出 (seq=2)
        backend.SetMute(false);
        Assert.False(backend.IsMutedForTest);
        backend.RenderIntoBufferForTest(outBuf);
        clockSource.PositionBytes += (ulong)outBuf.Length;
        Assert.Equal((ushort)2, ReadBurstSeq(outBuf));
        Assert.Equal(2, backend.QueuedBurstCount);
        Assert.Equal(960_000L, clock.GetPositionTicks());

        // 4) SetVolume(0) / SetVolume(-5) 启用静音并照常消费 (seq=3)
        backend.SetVolume(0);
        Assert.True(backend.IsMutedForTest);
        backend.RenderIntoBufferForTest(outBuf);
        clockSource.PositionBytes += (ulong)outBuf.Length;
        Assert.All(outBuf, b => Assert.Equal(0, b));
        Assert.Equal(1, backend.QueuedBurstCount);

        // 5) 同时置位 _mute 与 _volumeMuted：仅解除其一仍保持静音
        backend.SetMute(true);
        backend.SetVolume(-5);
        backend.SetVolume(50);
        Assert.True(backend.IsMutedForTest);
        backend.SetMute(false);
        Assert.False(backend.IsMutedForTest);

        // 两者均解除后恢复原样输出 (seq=4)
        backend.RenderIntoBufferForTest(outBuf);
        clockSource.PositionBytes += (ulong)outBuf.Length;
        Assert.Equal((ushort)4, ReadBurstSeq(outBuf));
        Assert.Equal(0, backend.QueuedBurstCount);
        Assert.Equal(0, ac.StopCalls);
        Assert.Equal(1_600_000L, clock.GetPositionTicks());
    }
}
