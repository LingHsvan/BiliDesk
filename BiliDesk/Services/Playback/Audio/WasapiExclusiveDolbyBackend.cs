using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyleaf.FFmpeg;
using FlyleafLib.MediaFramework.MediaDecoder;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 路由 C：WASAPI Exclusive Mode IEC 61937-3 E-AC-3 源码直通后端。
/// 消费 Flyleaf Raw Audio Packet Tap 的未解码 E-AC-3 压缩包，经 Iec61937Eac3Packetizer
/// 封包为 24,576 字节直通帧后由高优先级事件驱动线程送入功放/回音壁。
/// </summary>
public sealed class WasapiExclusiveDolbyBackend : IAudioSinkBackend
{
    private const int MaxQueuedBursts = 64;
    private const int AudclntENotStopped = unchecked((int)0x88890005);
    private const int AudclntEBufferSizeError = unchecked((int)0x88890016);
    private const int AudclntEInvalidDevicePeriod = unchecked((int)0x88890020);
    internal const int QueueCapacity = MaxQueuedBursts;
    private readonly Iec61937Eac3Packetizer _packetizer = new();
    private readonly Queue<Iec61937BurstFrame> _queue = new();
    private readonly object _packetGate = new();
    private readonly object _queueGate = new();
    private readonly object _stateGate = new();
    private readonly object _renderIoGate = new();
    private readonly ManualResetEventSlim _queueHasSpace = new(initialState: true);
    private readonly byte[] _silenceBurst = new byte[Iec61937Eac3Packetizer.FrameSizeBytes];

    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioClient? _audioClient;
    private IAudioRenderClient? _renderClient;
    private IComAudioClock? _audioClockCom;
    private WasapiExclusiveAudioClock? _clock;
    private AutoResetEvent? _bufferEvent;
    private Thread? _renderThread;
    private uint _bufferFrames;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile bool _disposed;
    private bool _anchored;
    private int _negotiatedSampleRate;
    private uint _negotiatedBytesPerSec = 768_000;
    private long _underrunSilenceBytesRemainder;
    private int _faultSignaled;
    private int _flushEpoch;
    private int _renderFlushEpoch;
    private Guid _negotiatedSubFormat;
    private byte[]? _pendingBurst;
    private int _pendingOffset;

    public AudioRouteKind Route => AudioRouteKind.WasapiExclusivePassthrough;
    public IAudioClock Clock => _clock ?? (IAudioClock)_fallbackClock;
    private readonly NullAudioClock _fallbackClock = new();
    public Guid NegotiatedSubFormat => _negotiatedSubFormat;
    internal int QueuedBurstCount { get { lock (_queueGate) return _queue.Count; } }
    internal bool IsRunningForTest => _running;
    internal bool HasQueueSpaceForTest => _queueHasSpace.IsSet;

    public event Action<string>? Faulted;

    internal void EnableTestSession(int negotiatedSampleRate = 48_000, WasapiExclusiveAudioClock? clock = null, IAudioClient? audioClient = null)
    {
        lock (_packetGate)
        {
            _packetizer.Reset();
            _anchored = false;
            lock (_queueGate)
            {
                _queue.Clear();
                Interlocked.Increment(ref _flushEpoch);
                _queueHasSpace.Set();
            }
        }
        _negotiatedSampleRate = negotiatedSampleRate;
        _negotiatedBytesPerSec = negotiatedSampleRate == 44_100 ? 705_600u : 768_000u;
        _underrunSilenceBytesRemainder = 0;
        _clock = clock;
        _audioClient = audioClient;
        _bufferFrames = Iec61937Eac3Packetizer.FrameSizeBytes / WaveFormatExtensibleIec61937.DefaultBlockAlign;
        Interlocked.Exchange(ref _faultSignaled, 0);
        _paused = false;
        _disposed = false;
        _running = true;
    }

    internal void RenderIntoBufferForTest(byte[] dst)
    {
        ArgumentNullException.ThrowIfNull(dst);
        var handle = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            FillOutputBuffer(handle.AddrOfPinnedObject(), dst.Length);
        }
        finally
        {
            handle.Free();
        }
    }

    internal void RunRenderIterationForTest(IAudioRenderClient renderClient, uint bufferFrames)
    {
        _bufferFrames = bufferFrames;
        ExecuteRenderIteration(renderClient);
    }

    internal void SignalFaultForTest(string reason) => SignalFault(reason);

    /// <summary>等待直通发送队列出现空闲槽位，供 AudioDecoder 在获取 lockCodecCtx 前施加背压。</summary>
    public bool WaitForQueueCapacity(CancellationToken cancellationToken)
    {
        if (_disposed || !_running || cancellationToken.IsCancellationRequested)
            return false;
        if (_queueHasSpace.IsSet)
            return true;

        try
        {
            _queueHasSpace.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        return !_disposed && _running && !cancellationToken.IsCancellationRequested;
    }

    private void ReleaseBackpressureWaiters()
    {
        lock (_queueGate)
            _queueHasSpace.Set();
    }

    private void SignalFault(string reason)
    {
        _running = false;
        ReleaseBackpressureWaiters();
        if (Interlocked.Exchange(ref _faultSignaled, 1) == 0)
            Faulted?.Invoke(reason);
    }

    /// <summary>供 Flyleaf AudioDecoder.RawPacketTap 挂接的回调（返回 true 跳过 FFmpeg 软解）。</summary>
    public bool OnRawAudioPacket(in RawAudioPacket packet)
    {
        if (_disposed || !_running) return false;

        if (packet.CodecId != AVCodecID.Eac3)
        {
            SignalFault($"实测音频编码 {packet.CodecId} 非 E-AC-3，已停止直通并热降级");
            return false;
        }

        if (packet.SampleRate > 0 && _negotiatedSampleRate > 0 && packet.SampleRate != _negotiatedSampleRate)
        {
            SignalFault($"实测采样率 {packet.SampleRate}Hz 与协商直通采样率 {_negotiatedSampleRate}Hz 不符，已停止直通并热降级");
            return false;
        }

        if (packet.Data.IsEmpty) return true;

        lock (_packetGate)
        {
            if (_disposed || !_running) return false;

            if (!_packetizer.PushPacket(packet.Data.Span, packet.TimestampTicks, out var burst))
                return true;

            if (!_anchored && burst.PtsTicks >= 0)
            {
                _anchored = true;
                _clock?.ResetAnchor(burst.PtsTicks);
            }

            lock (_queueGate)
            {
                _queue.Enqueue(burst);
                if (_queue.Count >= MaxQueuedBursts)
                    _queueHasSpace.Reset();
            }
        }
        return true;
    }

    public void OnRawAudioFlushed()
    {
        lock (_packetGate)
        {
            _packetizer.Reset();
            _anchored = false;
            Interlocked.Exchange(ref _underrunSilenceBytesRemainder, 0);
            lock (_queueGate)
            {
                _queue.Clear();
                Interlocked.Increment(ref _flushEpoch);
                _queueHasSpace.Set();
            }
        }
    }

    /// <summary>在音频流到达末尾时排空封包器中残留的最后一组完整 E-AC-3 数据并入队输出。</summary>
    public bool FlushEndOfStream()
    {
        if (_disposed || !_running)
            return false;

        lock (_packetGate)
        {
            if (_disposed || !_running)
                return false;

            if (!_packetizer.TryFlush(out var tailBurst))
                return false;

            if (!_anchored && tailBurst.PtsTicks >= 0)
            {
                _anchored = true;
                _clock?.ResetAnchor(tailBurst.PtsTicks);
            }

            lock (_queueGate)
            {
                _queue.Enqueue(tailBurst);
                if (_queue.Count >= MaxQueuedBursts)
                    _queueHasSpace.Reset();
            }
            return true;
        }
    }

    public Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested) return Task.FromResult(false);
        Interlocked.Exchange(ref _faultSignaled, 0);

        int sampleRate = request.SampleRate > 0 ? request.SampleRate : 48_000;
        if (sampleRate != 48_000 && sampleRate != 44_100)
        {
            SignalFault($"采样率 {sampleRate}Hz 不支持 HDMI IEC 61937 直通");
            return Task.FromResult(false);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var enumType = Type.GetTypeFromCLSID(WasapiGuids.ClsidMMDeviceEnumerator);
            if (enumType == null)
            {
                SignalFault("无法定位 MMDeviceEnumerator COM 类");
                return Task.FromResult(false);
            }

            _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            cancellationToken.ThrowIfCancellationRequested();
            if (_enumerator.GetDefaultAudioEndpoint(WasapiConstants.E_RENDER, WasapiConstants.E_CONSOLE, out _device) < 0 || _device == null)
            {
                SignalFault("未找到默认音频输出设备");
                CleanupCom();
                return Task.FromResult(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var iidAc = WasapiGuids.IidIAudioClient;
            if (_device.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj) < 0 || acObj is not IAudioClient client)
            {
                SignalFault("无法激活 IAudioClient");
                CleanupCom();
                return Task.FromResult(false);
            }
            _audioClient = client;

            WaveFormatExtensibleIec61937 chosenFormat = default;
            bool negotiated = false;
            int fmtSize = Marshal.SizeOf<WaveFormatExtensibleIec61937>();
            IntPtr fmtPtr = Marshal.AllocHGlobal(fmtSize);
            try
            {
                foreach (var subFormat in WaveFormatExtensibleIec61937.Eac3SubFormatPreference)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!WaveFormatExtensibleIec61937.TryCreateForEac3(sampleRate, request.Channels > 0 ? request.Channels : 6, subFormat, out var candidate))
                        continue;
                    Marshal.StructureToPtr(candidate, fmtPtr, false);
                    int hr = client.IsFormatSupported(WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE, fmtPtr, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    if (hr == 0)
                    {
                        chosenFormat = candidate;
                        _negotiatedSubFormat = subFormat;
                        _negotiatedSampleRate = sampleRate;
                        _negotiatedBytesPerSec = candidate.nAvgBytesPerSec;
                        negotiated = true;
                        break;
                    }
                }

                if (!negotiated)
                {
                    SignalFault("当前输出设备不支持 E-AC-3 Atmos/DD+ IEC 61937 独占模式");
                    CleanupCom();
                    return Task.FromResult(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Marshal.StructureToPtr(chosenFormat, fmtPtr, false);
                client.GetDevicePeriod(out long defaultPeriod, out long minPeriod);
                // 32ms ~ 64ms 缓冲，对齐 24576 字节帧周期（192kHz × 4B/frame = 768,000 B/s → 1 帧 = 32ms）
                long preferredDuration = Math.Max(minPeriod, 320_000L * 2);
                long fallbackDuration = defaultPeriod > 0 ? Math.Max(minPeriod, defaultPeriod) : minPeriod;
                long bufferDuration = preferredDuration;

                int initHr = InitializeWithAlignment(ref client, iidAc, chosenFormat.nSamplesPerSec, fmtPtr, ref bufferDuration);
                cancellationToken.ThrowIfCancellationRequested();
                if ((initHr == AudclntEBufferSizeError || initHr == AudclntEInvalidDevicePeriod) &&
                    fallbackDuration > 0 && fallbackDuration != preferredDuration)
                {
                    bufferDuration = fallbackDuration;
                    if (!ReactivateAudioClient(ref client, iidAc))
                    {
                        SignalFault("回退 defaultPeriod 后重新激活 IAudioClient 失败");
                        CleanupCom();
                        return Task.FromResult(false);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    initHr = InitializeWithAlignment(ref client, iidAc, chosenFormat.nSamplesPerSec, fmtPtr, ref bufferDuration);
                }

                if (initHr < 0)
                {
                    SignalFault($"IAudioClient 独占初始化失败: 0x{initHr:X8}");
                    CleanupCom();
                    return Task.FromResult(false);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _bufferEvent = new AutoResetEvent(false);
            if (_audioClient.SetEventHandle(_bufferEvent.SafeWaitHandle.DangerousGetHandle()) < 0)
            {
                SignalFault("SetEventHandle 失败");
                CleanupCom();
                return Task.FromResult(false);
            }

            int bufSizeHr = _audioClient.GetBufferSize(out _bufferFrames);
            if (bufSizeHr < 0 || _bufferFrames == 0)
            {
                SignalFault(bufSizeHr < 0 ? $"GetBufferSize 失败: 0x{bufSizeHr:X8}" : "WASAPI 缓冲帧数为 0");
                CleanupCom();
                return Task.FromResult(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var iidRc = WasapiGuids.IidIAudioRenderClient;
            if (_audioClient.GetService(ref iidRc, out var rcObj) < 0 || rcObj is not IAudioRenderClient rc)
            {
                SignalFault("获取 IAudioRenderClient 失败");
                CleanupCom();
                return Task.FromResult(false);
            }
            _renderClient = rc;

            cancellationToken.ThrowIfCancellationRequested();
            var iidClk = WasapiGuids.IidIAudioClock;
            if (_audioClient.GetService(ref iidClk, out var clkObj) < 0 || clkObj is not IComAudioClock clk)
            {
                SignalFault("获取 IAudioClock 失败");
                CleanupCom();
                return Task.FromResult(false);
            }
            _audioClockCom = clk;
            _clock = new WasapiExclusiveAudioClock(new ComAudioClockSource(clk), deferHwOrigin: true) { IsActive = true };
            _clock.SetPaused(true);

            cancellationToken.ThrowIfCancellationRequested();
            // 预填一帧静音数据，避免部分 HDMI 驱动首帧 underflow；保持暂停态直至 Play() 显式启动硬件流
            int prefillHr = rc.GetBuffer(_bufferFrames, out var prefillPtr);
            if (prefillHr < 0)
            {
                SignalFault($"WASAPI 首帧预填 GetBuffer 失败: 0x{prefillHr:X8}");
                CleanupCom();
                return Task.FromResult(false);
            }
            FillSilence(prefillPtr, checked((int)(_bufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign)));
            int prefillRelHr = rc.ReleaseBuffer(_bufferFrames, 0);
            if (prefillRelHr < 0)
            {
                SignalFault($"WASAPI 首帧预填 ReleaseBuffer 失败: 0x{prefillRelHr:X8}");
                CleanupCom();
                return Task.FromResult(false);
            }

            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                CleanupCom();
                return Task.FromResult(false);
            }

            _running = true;
            _paused = true;
            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "BiliDesk.WasapiIec61937",
            };
            _renderThread.Start();
            return Task.FromResult(true);
        }
        catch (OperationCanceledException)
        {
            CleanupCom();
            return Task.FromResult(false);
        }
        catch (Exception ex)
        {
            SignalFault($"WASAPI 独占直通启动失败: {ex.Message}");
            CleanupCom();
            return Task.FromResult(false);
        }
    }

    private bool ReactivateAudioClient(ref IAudioClient client, Guid iidAc)
    {
        try { Marshal.ReleaseComObject(client); } catch { }
        _audioClient = null;
        if (_device == null || _device.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj) < 0 || acObj is not IAudioClient next)
            return false;
        _audioClient = next;
        client = next;
        return true;
    }

    private int InitializeWithAlignment(ref IAudioClient client, Guid iidAc, uint carrierSampleRate, IntPtr fmtPtr, ref long bufferDuration)
    {
        int initHr = client.Initialize(
            WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE,
            WasapiConstants.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
            bufferDuration,
            bufferDuration,
            fmtPtr,
            IntPtr.Zero);

        if (initHr != WasapiConstants.AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
            return initHr;

        int getBufHr = client.GetBufferSize(out var alignedFrames);
        if (getBufHr < 0 || alignedFrames == 0)
            return getBufHr < 0 ? getBufHr : AudclntEBufferSizeError;

        bufferDuration = (long)((10_000_000.0 * alignedFrames / carrierSampleRate) + 0.5);
        if (!ReactivateAudioClient(ref client, iidAc))
            return AudclntEBufferSizeError;

        return client.Initialize(
            WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE,
            WasapiConstants.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
            bufferDuration,
            bufferDuration,
            fmtPtr,
            IntPtr.Zero);
    }

    private void RenderLoop()
    {
        try
        {
            while (_running && !_disposed)
            {
                var ev = _bufferEvent;
                if (ev == null) break;

                bool signaled = ev.WaitOne(50);
                if (!_running || _disposed) break;

                // 事件超时或暂停状态绝不调用 GetBuffer，防止无意义唤醒
                if (!signaled || _paused) continue;

                var rc = _renderClient;
                if (rc == null || _bufferFrames == 0) continue;

                if (!ExecuteRenderIteration(rc))
                    break;
            }
        }
        catch (Exception ex)
        {
            SignalFault($"WASAPI 独占渲染线程异常: {ex.Message}");
        }
    }

    private bool ExecuteRenderIteration(IAudioRenderClient rc)
    {
        try
        {
            lock (_renderIoGate)
            {
                if (!_running || _disposed || _paused || _bufferFrames == 0)
                    return _running && !_disposed;

                int hr = rc.GetBuffer(_bufferFrames, out var dataPtr);
                if (hr == WasapiConstants.AUDCLNT_E_BUFFER_TOO_LARGE)
                    return true;
                if (hr < 0)
                {
                    SignalFault($"WASAPI GetBuffer 失败: 0x{hr:X8}");
                    return false;
                }

                int bytesToWrite = checked((int)(_bufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign));
                FillOutputBuffer(dataPtr, bytesToWrite);
                int relHr = rc.ReleaseBuffer(_bufferFrames, 0);
                if (relHr < 0)
                {
                    SignalFault($"WASAPI ReleaseBuffer 失败: 0x{relHr:X8}");
                    return false;
                }

                return true;
            }
        }
        catch (Exception ex)
        {
            SignalFault($"WASAPI 独占渲染线程异常: {ex.Message}");
            return false;
        }
    }

    private void FillSilence(IntPtr dstPtr, int bytesToWrite)
    {
        int written = 0;
        while (written < bytesToWrite)
        {
            int chunk = Math.Min(bytesToWrite - written, _silenceBurst.Length);
            Marshal.Copy(_silenceBurst, 0, dstPtr + written, chunk);
            written += chunk;
        }
    }

    private void FillOutputBuffer(IntPtr dstPtr, int bytesToWrite)
    {
        int written = 0;
        while (written < bytesToWrite)
        {
            if (_paused)
            {
                int chunk = Math.Min(bytesToWrite - written, _silenceBurst.Length);
                Marshal.Copy(_silenceBurst, 0, dstPtr + written, chunk);
                written += chunk;
                continue;
            }

            int currentEpoch = Volatile.Read(ref _flushEpoch);
            if (currentEpoch != _renderFlushEpoch)
            {
                _pendingBurst = null;
                _pendingOffset = 0;
                _renderFlushEpoch = currentEpoch;
            }

            var burst = _pendingBurst;
            int offset = _pendingOffset;
            if (burst == null || offset >= burst.Length)
            {
                bool hasNext = false;
                Iec61937BurstFrame next = default;
                lock (_queueGate)
                {
                    int epochNow = Volatile.Read(ref _flushEpoch);
                    if (epochNow != _renderFlushEpoch)
                    {
                        _pendingBurst = null;
                        _pendingOffset = 0;
                        _renderFlushEpoch = epochNow;
                        continue;
                    }

                    hasNext = _queue.TryDequeue(out next);
                    if (_queue.Count < MaxQueuedBursts)
                        _queueHasSpace.Set();
                }

                if (hasNext)
                {
                    burst = next.Data;
                    offset = 0;
                    _pendingBurst = burst;
                    _pendingOffset = 0;
                }
                else
                {
                    // 短暂欠载写静音帧以维持 HDMI 功放锁定，并向时钟扣除静音时长防止音画永久偏移
                    int chunk = Math.Min(bytesToWrite - written, _silenceBurst.Length);
                    Marshal.Copy(_silenceBurst, 0, dstPtr + written, chunk);
                    RecordUnderrunSilenceBytes(chunk);
                    written += chunk;
                    continue;
                }
            }

            int copy = Math.Min(bytesToWrite - written, burst.Length - offset);
            Marshal.Copy(burst, offset, dstPtr + written, copy);
            _pendingOffset = offset + copy;
            written += copy;
        }
    }

    private void RecordUnderrunSilenceBytes(int bytes)
    {
        if (bytes <= 0 || _negotiatedBytesPerSec == 0) return;
        long total = Interlocked.Add(ref _underrunSilenceBytesRemainder, bytes);
        long ticks = (long)((UInt128)total * 10_000_000UL / _negotiatedBytesPerSec);
        if (ticks <= 0) return;
        long consumed = (long)((UInt128)ticks * _negotiatedBytesPerSec / 10_000_000UL);
        Interlocked.Add(ref _underrunSilenceBytesRemainder, -consumed);
        _clock?.RecordUnderrunSilence(ticks);
    }

    private void RestartAudioClientLocked(IAudioClient ac, string errorPrefix)
    {
        try
        {
            int hr = ac.Start();
            if (hr < 0 && hr != AudclntENotStopped)
            {
                SignalFault($"{errorPrefix}失败: 0x{hr:X8}");
                return;
            }
            _clock?.SetPaused(false);
            _paused = false;
            try { _bufferEvent?.Set(); } catch { }
        }
        catch (Exception ex)
        {
            SignalFault($"{errorPrefix}异常: {ex.Message}");
        }
    }

    public void Play()
    {
        // 统一锁序 _stateGate -> _renderIoGate，防止 CleanupCom 在 RestartAudioClientLocked 执行期间提前释放 COM RCW
        lock (_stateGate)
        {
            lock (_renderIoGate)
            {
                if (_disposed || !_running || !_paused) return;
                var ac = _audioClient;
                if (ac == null) return;
                RestartAudioClientLocked(ac, "IAudioClient.Start ");
            }
        }
    }

    public void Pause()
    {
        lock (_stateGate)
        {
            _paused = true;
            _clock?.SetPaused(true);
            lock (_renderIoGate)
            {
                try { _audioClient?.Stop(); } catch { }
            }
        }
    }

    public void Seek(double seconds)
    {
        lock (_stateGate)
        {
            bool wasPaused = _paused;
            _paused = true;
            _clock?.SetPaused(true);
            lock (_renderIoGate)
            {
                try { _audioClient?.Stop(); } catch { }
                OnRawAudioFlushed();
                try { _audioClient?.Reset(); } catch { }
                if (double.IsFinite(seconds) && seconds >= 0)
                    _clock?.ResetAnchor((long)Math.Round(seconds * 10_000_000.0));
                if (!wasPaused && _running && !_disposed && _audioClient is { } ac)
                    RestartAudioClientLocked(ac, "Seek 后重启 IAudioClient.Start ");
            }
        }
    }

    /// <summary>
    /// 在尚未收到首个聚合直通包完成正式锚定前，按视频实际关键帧时间修正时钟基线（不置位 _anchored）。
    /// </summary>
    public bool ReanchorClockIfUnanchored(double seconds)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0)
            return false;

        lock (_packetGate)
        {
            if (_disposed || _anchored || _clock == null)
                return false;

            long targetTicks = (long)Math.Round(seconds * 10_000_000.0);
            _clock.ResetAnchor(targetTicks);
            return true;
        }
    }

    // 源码直通模式不可在 PCM 域缩放音量，交给外接功放/回音壁控制
    public void SetVolume(double volume) { }
    public void SetMute(bool mute) { }
    public void SetPlaybackRate(double rate)
    {
        if (_clock != null) _clock.PlaybackRate = rate;
    }

    public void Stop()
    {
        _running = false;
        _clock?.Detach();
        ReleaseBackpressureWaiters();
        try { _bufferEvent?.Set(); } catch { }
        lock (_stateGate)
        {
            lock (_renderIoGate)
            {
                try { _audioClient?.Stop(); } catch { }
            }
        }
        // Join 必须在锁外执行，避免与渲染线程内 SignalFault / 回调形成互等
        var t = Interlocked.Exchange(ref _renderThread, null);
        if (t != null && t.IsAlive && t != Thread.CurrentThread)
        {
            try { t.Join(1000); } catch { }
        }
        OnRawAudioFlushed();
    }

    private void CleanupCom()
    {
        _clock?.Detach();
        AutoResetEvent? ev;
        // 统一锁序 _stateGate -> _renderIoGate，与 Play/Pause/Seek/Stop 互斥释放并置空 COM 对象
        lock (_stateGate)
        {
            lock (_renderIoGate)
            {
                if (_audioClockCom != null) { try { Marshal.ReleaseComObject(_audioClockCom); } catch { } _audioClockCom = null; }
                if (_renderClient != null) { try { Marshal.ReleaseComObject(_renderClient); } catch { } _renderClient = null; }
                if (_audioClient != null) { try { Marshal.ReleaseComObject(_audioClient); } catch { } _audioClient = null; }
                if (_device != null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
                if (_enumerator != null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
                ev = _bufferEvent;
                _bufferEvent = null;
            }
        }
        ev?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBackpressureWaiters();
        Stop();
        CleanupCom();
    }

    private sealed class NullAudioClock : IAudioClock
    {
        public bool IsActive => false;
        public long GetPositionTicks() => 0;
        public double PlaybackRate => 1.0;
        public bool IsDiscontinuous { get; set; }
    }
}
