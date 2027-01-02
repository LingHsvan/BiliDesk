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
    private readonly Iec61937Eac3Packetizer _packetizer;
    private readonly Action<string>? _log;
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
    private AutoResetEvent? _deferredDisposeEvent;
    private Thread? _renderThread;
    private Thread? _timedOutRenderThread;
    private uint _bufferFrames;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile bool _muted;
    private volatile bool _volumeMuted;
    private bool IsEffectivelyMuted => _muted || _volumeMuted;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;
    private int _backpressureWaiters;
    private int _stateGateWaiters;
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
    internal bool IsMutedForTest => IsEffectivelyMuted;
    internal bool IsDisposedForTest => _disposed;
    internal int BackpressureWaiterCountForTest => Volatile.Read(ref _backpressureWaiters);
    internal int StateGateWaiterCountForTest => Volatile.Read(ref _stateGateWaiters);
    internal bool HasQueueSpaceForTest => _queueHasSpace.IsSet;
    internal int FlushEpochForTest => Volatile.Read(ref _flushEpoch);
    internal long UnderrunSilenceRemainderForTest { get { lock (_queueGate) return _underrunSilenceBytesRemainder; } }

    public event Action<string>? Faulted;

    public WasapiExclusiveDolbyBackend(Action<string>? log = null)
    {
        _log = log;
        _packetizer = new Iec61937Eac3Packetizer(msg => _log?.Invoke("[iec61937] " + msg));
    }

    internal void EnableTestSession(int negotiatedSampleRate = 48_000, WasapiExclusiveAudioClock? clock = null, IAudioClient? audioClient = null)
    {
        lock (_packetGate)
        {
            _packetizer.Reset();
            _anchored = false;
            lock (_queueGate)
            {
                _underrunSilenceBytesRemainder = 0;
                _queue.Clear();
                Interlocked.Increment(ref _flushEpoch);
                _queueHasSpace.Set();
            }
        }
        _negotiatedSampleRate = negotiatedSampleRate;
        _negotiatedBytesPerSec = negotiatedSampleRate == 44_100 ? 705_600u : 768_000u;
        _clock = clock;
        _audioClient = audioClient;
        _bufferFrames = Iec61937Eac3Packetizer.FrameSizeBytes / WaveFormatExtensibleIec61937.DefaultBlockAlign;
        Interlocked.Exchange(ref _faultSignaled, 0);
        _paused = false;
        _muted = false;
        _volumeMuted = false;
        Volatile.Write(ref _disposedFlag, 0);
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

    internal void RecordUnderrunSilenceBytesForTest(int bytes, int expectedEpoch)
        => RecordUnderrunSilenceBytes(bytes, expectedEpoch);

    /// <summary>等待直通发送队列出现空闲槽位，供 AudioDecoder 在获取 lockCodecCtx 前施加背压。</summary>
    public bool WaitForQueueCapacity(CancellationToken cancellationToken)
    {
        if (_disposed || !_running || cancellationToken.IsCancellationRequested)
            return false;
        if (_queueHasSpace.IsSet)
            return true;

        Interlocked.Increment(ref _backpressureWaiters);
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
        finally
        {
            Interlocked.Decrement(ref _backpressureWaiters);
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
        if (_disposed) return;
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
            lock (_queueGate)
            {
                _underrunSilenceBytesRemainder = 0;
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

    private void SignalFaultIfNotDisposed(string reason)
    {
        if (_disposed) return;
        SignalFault(reason);
    }

    private static void SafeReleaseCom<T>(ref T? comObj) where T : class
    {
        var current = comObj;
        comObj = null;
        if (current != null && Marshal.IsComObject(current))
        {
            try { Marshal.ReleaseComObject(current); } catch { }
        }
    }

    private static void ReleaseLocalResources(
        ref IComAudioClock? audioClockCom,
        ref IAudioRenderClient? renderClient,
        ref IAudioClient? audioClient,
        ref IMMDevice? device,
        ref IMMDeviceEnumerator? enumerator,
        ref AutoResetEvent? bufferEvent)
    {
        SafeReleaseCom(ref audioClockCom);
        SafeReleaseCom(ref renderClient);
        SafeReleaseCom(ref audioClient);
        SafeReleaseCom(ref device);
        SafeReleaseCom(ref enumerator);
        var ev = bufferEvent;
        bufferEvent = null;
        try { ev?.Dispose(); } catch { }
    }

    internal static int SetEventHandleSafe(IAudioClient client, AutoResetEvent bufferEvent)
    {
        var handle = bufferEvent.SafeWaitHandle;
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            return client.SetEventHandle(handle.DangerousGetHandle());
        }
        finally
        {
            if (addedRef)
                handle.DangerousRelease();
        }
    }

    internal bool TryPublishInitializedResources(
        ref IMMDeviceEnumerator? enumerator,
        ref IMMDevice? device,
        ref IAudioClient? audioClient,
        ref IAudioRenderClient? renderClient,
        ref IComAudioClock? audioClockCom,
        ref AutoResetEvent? bufferEvent,
        ref WasapiExclusiveAudioClock? clock,
        uint bufferFrames,
        int sampleRate,
        uint bytesPerSec,
        Guid subFormat,
        CancellationToken cancellationToken,
        Action? startRenderThread = null)
    {
        // 统一锁序 _stateGate -> _renderIoGate，与 Dispose() -> CleanupCom() 严格互斥发布到实例字段。
        bool decremented = false;
        Interlocked.Increment(ref _stateGateWaiters);
        try
        {
            lock (_stateGate)
            {
                Interlocked.Decrement(ref _stateGateWaiters);
                decremented = true;
                lock (_renderIoGate)
            {
                if (_disposed || cancellationToken.IsCancellationRequested)
                    return false;

                _enumerator = enumerator;
                enumerator = null;
                _device = device;
                device = null;
                _audioClient = audioClient;
                audioClient = null;
                _renderClient = renderClient;
                renderClient = null;
                _audioClockCom = audioClockCom;
                audioClockCom = null;
                _bufferEvent = bufferEvent;
                bufferEvent = null;
                _clock = clock;
                clock = null;
                _bufferFrames = bufferFrames;
                _negotiatedSampleRate = sampleRate;
                _negotiatedBytesPerSec = bytesPerSec;
                _negotiatedSubFormat = subFormat;
                _running = true;
                _paused = true;

                if (startRenderThread != null)
                {
                    startRenderThread();
                }
                else
                {
                    _renderThread = new Thread(RenderLoop)
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.Highest,
                        Name = "BiliDesk.WasapiIec61937",
                    };
                    _renderThread.Start();
                }
                return true;
            }
        }
        }
        finally
        {
            if (!decremented)
                Interlocked.Decrement(ref _stateGateWaiters);
        }
    }

    public Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested) return Task.FromResult(false);
        Interlocked.Exchange(ref _faultSignaled, 0);

        int sampleRate = request.SampleRate > 0 ? request.SampleRate : 48_000;
        if (sampleRate != 48_000 && sampleRate != 44_100)
        {
            SignalFaultIfNotDisposed($"采样率 {sampleRate}Hz 不支持 HDMI IEC 61937 直通");
            return Task.FromResult(false);
        }

        IMMDeviceEnumerator? localEnumerator = null;
        IMMDevice? localDevice = null;
        IAudioClient? localAudioClient = null;
        IAudioRenderClient? localRenderClient = null;
        IComAudioClock? localAudioClockCom = null;
        AutoResetEvent? localBufferEvent = null;
        WasapiExclusiveAudioClock? localClock = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            var enumType = Type.GetTypeFromCLSID(WasapiGuids.ClsidMMDeviceEnumerator);
            if (enumType == null)
            {
                SignalFaultIfNotDisposed("无法定位 MMDeviceEnumerator COM 类");
                return Task.FromResult(false);
            }

            localEnumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            if (localEnumerator.GetDefaultAudioEndpoint(WasapiConstants.E_RENDER, WasapiConstants.E_CONSOLE, out localDevice) < 0 || localDevice == null)
            {
                SignalFaultIfNotDisposed("未找到默认音频输出设备");
                return Task.FromResult(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            var iidAc = WasapiGuids.IidIAudioClient;
            if (localDevice.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj) < 0 || acObj is not IAudioClient client)
            {
                SignalFaultIfNotDisposed("无法激活 IAudioClient");
                return Task.FromResult(false);
            }
            localAudioClient = client;

            WaveFormatExtensibleIec61937 chosenFormat = default;
            Guid localSubFormat = default;
            uint localBytesPerSec = 768_000;
            bool negotiated = false;
            int fmtSize = Marshal.SizeOf<WaveFormatExtensibleIec61937>();
            IntPtr fmtPtr = Marshal.AllocHGlobal(fmtSize);
            try
            {
                foreach (var subFormat in WaveFormatExtensibleIec61937.Eac3SubFormatPreference)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed) return Task.FromResult(false);
                    if (!WaveFormatExtensibleIec61937.TryCreateForEac3(sampleRate, request.Channels > 0 ? request.Channels : 6, subFormat, out var candidate))
                        continue;
                    Marshal.StructureToPtr(candidate, fmtPtr, false);
                    int hr = localAudioClient.IsFormatSupported(WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE, fmtPtr, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    if (hr == 0)
                    {
                        chosenFormat = candidate;
                        localSubFormat = subFormat;
                        localBytesPerSec = candidate.nAvgBytesPerSec;
                        negotiated = true;
                        break;
                    }
                }

                if (!negotiated)
                {
                    SignalFaultIfNotDisposed("当前输出设备不支持 E-AC-3 Atmos/DD+ IEC 61937 独占模式");
                    return Task.FromResult(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) return Task.FromResult(false);
                Marshal.StructureToPtr(chosenFormat, fmtPtr, false);
                localAudioClient.GetDevicePeriod(out long defaultPeriod, out long minPeriod);
                // 32ms ~ 64ms 缓冲，对齐 24576 字节帧周期（192kHz × 4B/frame = 768,000 B/s → 1 帧 = 32ms）
                long preferredDuration = Math.Max(minPeriod, 320_000L * 2);
                long fallbackDuration = defaultPeriod > 0 ? Math.Max(minPeriod, defaultPeriod) : minPeriod;
                long bufferDuration = preferredDuration;

                int initHr = InitializeWithAlignment(localDevice, ref localAudioClient, iidAc, chosenFormat.nSamplesPerSec, fmtPtr, ref bufferDuration);
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) return Task.FromResult(false);
                if ((initHr == AudclntEBufferSizeError || initHr == AudclntEInvalidDevicePeriod) &&
                    fallbackDuration > 0 && fallbackDuration != preferredDuration)
                {
                    bufferDuration = fallbackDuration;
                    if (!ReactivateAudioClient(localDevice, ref localAudioClient, iidAc))
                    {
                        SignalFaultIfNotDisposed("回退 defaultPeriod 后重新激活 IAudioClient 失败");
                        return Task.FromResult(false);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed) return Task.FromResult(false);
                    initHr = InitializeWithAlignment(localDevice, ref localAudioClient, iidAc, chosenFormat.nSamplesPerSec, fmtPtr, ref bufferDuration);
                }

                if (initHr < 0)
                {
                    SignalFaultIfNotDisposed($"IAudioClient 独占初始化失败: 0x{initHr:X8}");
                    return Task.FromResult(false);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || localAudioClient == null) return Task.FromResult(false);

            localBufferEvent = new AutoResetEvent(false);
            if (SetEventHandleSafe(localAudioClient, localBufferEvent) < 0)
            {
                SignalFaultIfNotDisposed("SetEventHandle 失败");
                return Task.FromResult(false);
            }

            int bufSizeHr = localAudioClient.GetBufferSize(out uint localBufferFrames);
            if (bufSizeHr < 0 || localBufferFrames == 0)
            {
                SignalFaultIfNotDisposed(bufSizeHr < 0 ? $"GetBufferSize 失败: 0x{bufSizeHr:X8}" : "WASAPI 缓冲帧数为 0");
                return Task.FromResult(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            var iidRc = WasapiGuids.IidIAudioRenderClient;
            if (localAudioClient.GetService(ref iidRc, out var rcObj) < 0 || rcObj is not IAudioRenderClient rc)
            {
                SignalFaultIfNotDisposed("获取 IAudioRenderClient 失败");
                return Task.FromResult(false);
            }
            localRenderClient = rc;

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            var iidClk = WasapiGuids.IidIAudioClock;
            if (localAudioClient.GetService(ref iidClk, out var clkObj) < 0 || clkObj is not IComAudioClock clk)
            {
                SignalFaultIfNotDisposed("获取 IAudioClock 失败");
                return Task.FromResult(false);
            }
            localAudioClockCom = clk;
            localClock = new WasapiExclusiveAudioClock(new ComAudioClockSource(clk), deferHwOrigin: true) { IsActive = true };
            localClock.SetPaused(true);

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return Task.FromResult(false);

            // 预填一帧静音数据，避免部分 HDMI 驱动首帧 underflow；保持暂停态直至 Play() 显式启动硬件流
            int prefillHr = localRenderClient.GetBuffer(localBufferFrames, out var prefillPtr);
            if (prefillHr < 0)
            {
                SignalFaultIfNotDisposed($"WASAPI 首帧预填 GetBuffer 失败: 0x{prefillHr:X8}");
                return Task.FromResult(false);
            }
            FillSilence(prefillPtr, checked((int)(localBufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign)));
            int prefillRelHr = localRenderClient.ReleaseBuffer(localBufferFrames, 0);
            if (prefillRelHr < 0)
            {
                SignalFaultIfNotDisposed($"WASAPI 首帧预填 ReleaseBuffer 失败: 0x{prefillRelHr:X8}");
                return Task.FromResult(false);
            }

            bool published = TryPublishInitializedResources(
                ref localEnumerator,
                ref localDevice,
                ref localAudioClient,
                ref localRenderClient,
                ref localAudioClockCom,
                ref localBufferEvent,
                ref localClock,
                localBufferFrames,
                sampleRate,
                localBytesPerSec,
                localSubFormat,
                cancellationToken);
            return Task.FromResult(published);
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(false);
        }
        catch (Exception ex)
        {
            if (!_disposed && !cancellationToken.IsCancellationRequested)
                SignalFault($"WASAPI 独占直通启动失败: {ex.Message}");
            return Task.FromResult(false);
        }
        finally
        {
            localClock?.Detach();
            ReleaseLocalResources(
                ref localAudioClockCom,
                ref localRenderClient,
                ref localAudioClient,
                ref localDevice,
                ref localEnumerator,
                ref localBufferEvent);
        }
    }

    private static bool ReactivateAudioClient(IMMDevice device, ref IAudioClient? client, Guid iidAc)
    {
        SafeReleaseCom(ref client);
        if (device.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj) < 0 || acObj is not IAudioClient next)
            return false;
        client = next;
        return true;
    }

    private static int InitializeWithAlignment(IMMDevice device, ref IAudioClient? client, Guid iidAc, uint carrierSampleRate, IntPtr fmtPtr, ref long bufferDuration)
    {
        if (client == null) return AudclntEBufferSizeError;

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
        if (!ReactivateAudioClient(device, ref client, iidAc) || client == null)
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
                AutoResetEvent? ev;
                lock (_renderIoGate)
                {
                    if (!_running || _disposed) break;
                    ev = _bufferEvent;
                }
                if (ev == null) break;

                bool signaled;
                try
                {
                    signaled = ev.WaitOne(50);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (!_running || _disposed) break;

                // 事件超时或暂停状态绝不调用 GetBuffer，防止无意义唤醒
                if (!signaled || _paused) continue;

                IAudioRenderClient? rc;
                uint bufferFrames;
                lock (_renderIoGate)
                {
                    if (!_running || _disposed || _paused) continue;
                    rc = _renderClient;
                    bufferFrames = _bufferFrames;
                }
                if (rc == null || bufferFrames == 0) continue;

                if (!ExecuteRenderIteration(rc))
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
            // Dispose/CleanupCom 并发释放事件句柄时正常退出，绝不误报 Fault
        }
        catch (Exception ex)
        {
            SignalFaultIfNotDisposed($"WASAPI 独占渲染线程异常: {ex.Message}");
        }
        finally
        {
            if (_disposed || !_running)
            {
                var deferred = Interlocked.Exchange(ref _deferredDisposeEvent, null);
                try { deferred?.Dispose(); } catch { }
            }
        }
    }

    private bool ExecuteRenderIteration(IAudioRenderClient rc)
    {
        string? faultReason = null;
        bool ok = true;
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
                    faultReason = $"WASAPI GetBuffer 失败: 0x{hr:X8}";
                    ok = false;
                }
                else
                {
                    int bytesToWrite = checked((int)(_bufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign));
                    FillOutputBuffer(dataPtr, bytesToWrite);
                    int relHr = rc.ReleaseBuffer(_bufferFrames, 0);
                    if (relHr < 0)
                    {
                        faultReason = $"WASAPI ReleaseBuffer 失败: 0x{relHr:X8}";
                        ok = false;
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            faultReason = $"WASAPI 独占渲染线程异常: {ex.Message}";
            ok = false;
        }

        if (faultReason != null)
            SignalFaultIfNotDisposed(faultReason);
        return ok;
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
                int underrunEpoch = currentEpoch;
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

                    underrunEpoch = epochNow;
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
                    RecordUnderrunSilenceBytes(chunk, underrunEpoch);
                    written += chunk;
                    continue;
                }
            }

            int copy = Math.Min(bytesToWrite - written, burst.Length - offset);
            if (IsEffectivelyMuted)
                FillSilence(dstPtr + written, copy);
            else
                Marshal.Copy(burst, offset, dstPtr + written, copy);
            _pendingOffset = offset + copy;
            written += copy;
        }
    }

    private void RecordUnderrunSilenceBytes(int bytes, int expectedEpoch)
    {
        if (bytes <= 0 || _negotiatedBytesPerSec == 0) return;
        lock (_queueGate)
        {
            if (_flushEpoch != expectedEpoch)
                return;

            long total = _underrunSilenceBytesRemainder + bytes;
            long ticks = (long)((UInt128)total * 10_000_000UL / _negotiatedBytesPerSec);
            if (ticks <= 0)
            {
                _underrunSilenceBytesRemainder = total;
                return;
            }
            long consumed = (long)((UInt128)ticks * _negotiatedBytesPerSec / 10_000_000UL);
            _underrunSilenceBytesRemainder = Math.Max(0, total - consumed);
            _clock?.RecordUnderrunSilence(ticks);
        }
    }

    private void RestartAudioClientLocked(IAudioClient ac, string errorPrefix, out string? faultReason)
    {
        faultReason = null;
        try
        {
            int hr = ac.Start();
            if (hr < 0 && hr != AudclntENotStopped)
            {
                faultReason = $"{errorPrefix}失败: 0x{hr:X8}";
                return;
            }
            _clock?.SetPaused(false);
            _paused = false;
            try { _bufferEvent?.Set(); } catch { }
        }
        catch (Exception ex)
        {
            faultReason = $"{errorPrefix}异常: {ex.Message}";
        }
    }

    public void Play()
    {
        string? faultReason = null;
        // 统一锁序 _stateGate -> _renderIoGate，防止 CleanupCom 在 RestartAudioClientLocked 执行期间提前释放 COM RCW
        lock (_stateGate)
        {
            lock (_renderIoGate)
            {
                if (_disposed || !_running || !_paused) return;
                var ac = _audioClient;
                if (ac == null) return;
                RestartAudioClientLocked(ac, "IAudioClient.Start ", out faultReason);
            }
        }
        if (faultReason != null)
            SignalFaultIfNotDisposed(faultReason);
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
        string? faultReason = null;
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
                    RestartAudioClientLocked(ac, "Seek 后重启 IAudioClient.Start ", out faultReason);
            }
        }
        if (faultReason != null)
            SignalFaultIfNotDisposed(faultReason);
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

    // 源码直通模式不可在 PCM 域缩放非零音量，交给外接功放/回音壁控制；
    // 但显式静音或音量 <= 0 时输出静音 burst 并照常消费队列与推进时钟，绝不调用 Pause()。
    public void SetVolume(double volume)
    {
        if (!double.IsFinite(volume)) return;
        _volumeMuted = volume <= 0.0;
    }
    public void SetMute(bool mute) => _muted = mute;
    public void SetPlaybackRate(double rate)
    {
        // WASAPI 独占直通时钟由硬件载波 1.0x 驱动，忽略非 1.0 倍速以免主时钟与实际音频漂移
        if (double.IsFinite(rate) && Math.Abs(rate - 1.0) > 0.01)
            _log?.Invoke($"[audio-route] WASAPI 独占直通仅支持 1.0x 时钟速率，忽略 SetPlaybackRate({rate:0.##})");
    }

    public void Stop() => StopCore();

    private bool StopCore()
    {
        _running = false;
        _clock?.Detach();
        ReleaseBackpressureWaiters();
        try { Volatile.Read(ref _bufferEvent)?.Set(); } catch { }

        // 先唤醒并等待渲染线程退出（带超时），避免渲染线程卡死在 _renderIoGate 上导致 Stop 死锁
        bool exited = true;
        var t = Interlocked.Exchange(ref _renderThread, null);
        if (t != null && t.IsAlive && t != Thread.CurrentThread)
        {
            try
            {
                exited = t.Join(1000);
                if (!exited)
                    Volatile.Write(ref _timedOutRenderThread, t);
            }
            catch
            {
                exited = false;
                Volatile.Write(ref _timedOutRenderThread, t);
            }
        }

        if (exited)
        {
            bool decremented = false;
            Interlocked.Increment(ref _stateGateWaiters);
            try
            {
                lock (_stateGate)
                {
                    Interlocked.Decrement(ref _stateGateWaiters);
                    decremented = true;
                    lock (_renderIoGate)
                    {
                        try { _audioClient?.Stop(); } catch { }
                    }
                }
            }
            finally
            {
                if (!decremented)
                    Interlocked.Decrement(ref _stateGateWaiters);
            }
        }
        else
        {
            bool stateTaken = false;
            bool ioTaken = false;
            try
            {
                Monitor.TryEnter(_stateGate, 100, ref stateTaken);
                if (stateTaken)
                {
                    Monitor.TryEnter(_renderIoGate, 100, ref ioTaken);
                    if (ioTaken)
                    {
                        try { _audioClient?.Stop(); } catch { }
                    }
                }
            }
            finally
            {
                if (ioTaken) Monitor.Exit(_renderIoGate);
                if (stateTaken) Monitor.Exit(_stateGate);
            }
        }

        OnRawAudioFlushed();
        return exited;
    }

    private void CleanupCom(bool renderThreadExited = true)
    {
        _clock?.Detach();
        AutoResetEvent? ev = null;
        try { Volatile.Read(ref _bufferEvent)?.Set(); } catch { }

        // 统一锁序 _stateGate -> _renderIoGate，与 StartAsync 发布/Play/Pause/Seek/Stop 互斥释放并置空 COM 对象；
        // 若渲染线程超时未退出则改用 TryEnter，避免死锁。
        if (renderThreadExited)
        {
            lock (_stateGate)
            {
                lock (_renderIoGate)
                {
                    SafeReleaseCom(ref _audioClockCom);
                    SafeReleaseCom(ref _renderClient);
                    SafeReleaseCom(ref _audioClient);
                    SafeReleaseCom(ref _device);
                    SafeReleaseCom(ref _enumerator);
                    ev = _bufferEvent;
                    _bufferEvent = null;
                }
            }
        }
        else
        {
            bool stateTaken = false;
            bool ioTaken = false;
            try
            {
                Monitor.TryEnter(_stateGate, 100, ref stateTaken);
                if (stateTaken)
                {
                    Monitor.TryEnter(_renderIoGate, 100, ref ioTaken);
                    if (ioTaken)
                    {
                        SafeReleaseCom(ref _audioClockCom);
                        SafeReleaseCom(ref _renderClient);
                        SafeReleaseCom(ref _audioClient);
                        SafeReleaseCom(ref _device);
                        SafeReleaseCom(ref _enumerator);
                        ev = _bufferEvent;
                        _bufferEvent = null;
                    }
                }
            }
            finally
            {
                if (ioTaken) Monitor.Exit(_renderIoGate);
                if (stateTaken) Monitor.Exit(_stateGate);
            }
        }

        try { ev?.Set(); } catch { }

        bool canDisposeEvent = renderThreadExited;
        if (!canDisposeEvent)
        {
            var timedOut = Volatile.Read(ref _timedOutRenderThread);
            canDisposeEvent = timedOut == null || !timedOut.IsAlive || timedOut == Thread.CurrentThread;
        }
        if (canDisposeEvent)
        {
            Volatile.Write(ref _timedOutRenderThread, null);
            var deferred = Interlocked.Exchange(ref _deferredDisposeEvent, null);
            try { deferred?.Dispose(); } catch { }
            try { ev?.Dispose(); } catch { }
        }
        else if (ev != null)
        {
            // 移交 _deferredDisposeEvent 并 Dekker 复检，确保超时渲染线程最终退出时回收内核事件句柄
            var prevDeferred = Interlocked.Exchange(ref _deferredDisposeEvent, ev);
            try { prevDeferred?.Dispose(); } catch { }
            var timedOut = Volatile.Read(ref _timedOutRenderThread);
            if (timedOut == null || !timedOut.IsAlive || timedOut == Thread.CurrentThread)
            {
                Volatile.Write(ref _timedOutRenderThread, null);
                var toDispose = Interlocked.Exchange(ref _deferredDisposeEvent, null);
                try { toDispose?.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        ReleaseBackpressureWaiters();
        bool exited = StopCore();
        CleanupCom(exited);
    }

    private sealed class NullAudioClock : IAudioClock
    {
        public bool IsActive => false;
        public long GetPositionTicks() => 0;
        public double PlaybackRate => 1.0;
        public bool IsDiscontinuous { get; set; }
    }
}
