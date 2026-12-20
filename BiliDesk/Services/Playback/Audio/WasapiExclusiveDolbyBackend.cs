using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly Iec61937Eac3Packetizer _packetizer = new();
    private readonly ConcurrentQueue<Iec61937BurstFrame> _queue = new();
    private readonly object _packetGate = new();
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
    private Guid _negotiatedSubFormat;
    private byte[]? _pendingBurst;
    private int _pendingOffset;

    public AudioRouteKind Route => AudioRouteKind.WasapiExclusivePassthrough;
    public IAudioClock Clock => _clock ?? (IAudioClock)_fallbackClock;
    private readonly NullAudioClock _fallbackClock = new();
    public Guid NegotiatedSubFormat => _negotiatedSubFormat;

    public event Action<string>? Faulted;

    /// <summary>供 Flyleaf AudioDecoder.RawPacketTap 挂接的回调（返回 true 跳过 FFmpeg 软解）。</summary>
    public bool OnRawAudioPacket(in RawAudioPacket packet)
    {
        if (_disposed || !_running) return false;
        if (packet.Data.IsEmpty) return true;

        lock (_packetGate)
        {
            if (!_packetizer.PushPacket(packet.Data.Span, packet.TimestampTicks, out var burst))
                return true;

            if (!_anchored)
            {
                _anchored = true;
                _clock?.ResetAnchor(burst.PtsTicks);
            }

            while (_queue.Count >= MaxQueuedBursts)
                _queue.TryDequeue(out _);
            _queue.Enqueue(burst);
        }
        return true;
    }

    public void OnRawAudioFlushed()
    {
        lock (_packetGate)
        {
            _packetizer.Reset();
            while (_queue.TryDequeue(out _)) { }
            _pendingBurst = null;
            _pendingOffset = 0;
            _anchored = false;
        }
    }

    public Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.FromResult(false);

        int sampleRate = request.SampleRate > 0 ? request.SampleRate : 48_000;
        if (sampleRate != 48_000 && sampleRate != 44_100)
        {
            Faulted?.Invoke($"采样率 {sampleRate}Hz 不支持 HDMI IEC 61937 直通");
            return Task.FromResult(false);
        }

        try
        {
            var enumType = Type.GetTypeFromCLSID(WasapiGuids.ClsidMMDeviceEnumerator);
            if (enumType == null)
            {
                Faulted?.Invoke("无法定位 MMDeviceEnumerator COM 类");
                return Task.FromResult(false);
            }

            _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            if (_enumerator.GetDefaultAudioEndpoint(WasapiConstants.E_RENDER, WasapiConstants.E_CONSOLE, out _device) < 0 || _device == null)
            {
                Faulted?.Invoke("未找到默认音频输出设备");
                CleanupCom();
                return Task.FromResult(false);
            }

            var iidAc = WasapiGuids.IidIAudioClient;
            if (_device.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj) < 0 || acObj is not IAudioClient client)
            {
                Faulted?.Invoke("无法激活 IAudioClient");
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
                    if (!WaveFormatExtensibleIec61937.TryCreateForEac3(sampleRate, request.Channels > 0 ? request.Channels : 6, subFormat, out var candidate))
                        continue;
                    Marshal.StructureToPtr(candidate, fmtPtr, false);
                    int hr = client.IsFormatSupported(WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE, fmtPtr, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    if (hr == 0)
                    {
                        chosenFormat = candidate;
                        _negotiatedSubFormat = subFormat;
                        negotiated = true;
                        break;
                    }
                }

                if (!negotiated)
                {
                    Faulted?.Invoke("当前输出设备不支持 E-AC-3 Atmos/DD+ IEC 61937 独占模式");
                    CleanupCom();
                    return Task.FromResult(false);
                }

                Marshal.StructureToPtr(chosenFormat, fmtPtr, false);
                client.GetDevicePeriod(out _, out long minPeriod);
                // 32ms ~ 64ms 缓冲，对齐 24576 字节帧周期（192kHz × 4B/frame = 768,000 B/s → 1 帧 = 32ms）
                long bufferDuration = Math.Max(minPeriod, 320_000L * 2);

                int initHr = client.Initialize(
                    WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE,
                    WasapiConstants.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                    bufferDuration,
                    bufferDuration,
                    fmtPtr,
                    IntPtr.Zero);

                if (initHr == WasapiConstants.AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
                {
                    client.GetBufferSize(out var alignedFrames);
                    bufferDuration = (long)((10_000_000.0 * alignedFrames / chosenFormat.nSamplesPerSec) + 0.5);
                    Marshal.ReleaseComObject(client);
                    _audioClient = null;
                    if (_device.Activate(ref iidAc, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var acObj2) < 0 || acObj2 is not IAudioClient client2)
                    {
                        Faulted?.Invoke("对齐缓冲后重新激活 IAudioClient 失败");
                        CleanupCom();
                        return Task.FromResult(false);
                    }
                    _audioClient = client2;
                    client = client2;
                    initHr = client.Initialize(
                        WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE,
                        WasapiConstants.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                        bufferDuration,
                        bufferDuration,
                        fmtPtr,
                        IntPtr.Zero);
                }

                if (initHr < 0)
                {
                    Faulted?.Invoke($"IAudioClient 独占初始化失败: 0x{initHr:X8}");
                    CleanupCom();
                    return Task.FromResult(false);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            _bufferEvent = new AutoResetEvent(false);
            if (_audioClient.SetEventHandle(_bufferEvent.SafeWaitHandle.DangerousGetHandle()) < 0)
            {
                Faulted?.Invoke("SetEventHandle 失败");
                CleanupCom();
                return Task.FromResult(false);
            }

            _audioClient.GetBufferSize(out _bufferFrames);

            var iidRc = WasapiGuids.IidIAudioRenderClient;
            if (_audioClient.GetService(ref iidRc, out var rcObj) < 0 || rcObj is not IAudioRenderClient rc)
            {
                Faulted?.Invoke("获取 IAudioRenderClient 失败");
                CleanupCom();
                return Task.FromResult(false);
            }
            _renderClient = rc;

            var iidClk = WasapiGuids.IidIAudioClock;
            if (_audioClient.GetService(ref iidClk, out var clkObj) < 0 || clkObj is not IComAudioClock clk)
            {
                Faulted?.Invoke("获取 IAudioClock 失败");
                CleanupCom();
                return Task.FromResult(false);
            }
            _audioClockCom = clk;
            _clock = new WasapiExclusiveAudioClock(new ComAudioClockSource(clk)) { IsActive = true };

            if (_bufferFrames == 0)
            {
                Faulted?.Invoke("WASAPI 缓冲帧数为 0");
                CleanupCom();
                return Task.FromResult(false);
            }

            // Start 之前先预填一帧静音数据，避免部分 HDMI 驱动首帧 underflow
            int prefillHr = rc.GetBuffer(_bufferFrames, out var prefillPtr);
            if (prefillHr < 0)
            {
                Faulted?.Invoke($"WASAPI 首帧预填 GetBuffer 失败: 0x{prefillHr:X8}");
                CleanupCom();
                return Task.FromResult(false);
            }
            FillSilence(prefillPtr, checked((int)(_bufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign)));
            int prefillRelHr = rc.ReleaseBuffer(_bufferFrames, 0);
            if (prefillRelHr < 0)
            {
                Faulted?.Invoke($"WASAPI 首帧预填 ReleaseBuffer 失败: 0x{prefillRelHr:X8}");
                CleanupCom();
                return Task.FromResult(false);
            }

            _running = true;
            _paused = false;
            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "BiliDesk.WasapiIec61937",
            };
            _renderThread.Start();
            int startHr = _audioClient.Start();
            if (startHr < 0)
            {
                _running = false;
                try { _bufferEvent?.Set(); } catch { }
                try { _renderThread.Join(1000); } catch { }
                _renderThread = null;
                Faulted?.Invoke($"IAudioClient.Start 失败: 0x{startHr:X8}");
                CleanupCom();
                return Task.FromResult(false);
            }
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            Faulted?.Invoke($"WASAPI 独占直通启动失败: {ex.Message}");
            CleanupCom();
            return Task.FromResult(false);
        }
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

                // 事件超时或暂停状态绝不调用 GetBuffer，防止 AUDCLNT_E_BUFFER_TOO_LARGE 中断直通线程
                if (!signaled || _paused) continue;

                var rc = _renderClient;
                if (rc == null || _bufferFrames == 0) continue;

                int hr = rc.GetBuffer(_bufferFrames, out var dataPtr);
                if (hr == WasapiConstants.AUDCLNT_E_BUFFER_TOO_LARGE && _paused)
                    continue;
                if (hr < 0)
                {
                    Faulted?.Invoke($"WASAPI GetBuffer 失败: 0x{hr:X8}");
                    _running = false;
                    break;
                }

                int bytesToWrite = checked((int)(_bufferFrames * WaveFormatExtensibleIec61937.DefaultBlockAlign));
                FillOutputBuffer(dataPtr, bytesToWrite);
                int relHr = rc.ReleaseBuffer(_bufferFrames, 0);
                if (relHr < 0)
                {
                    Faulted?.Invoke($"WASAPI ReleaseBuffer 失败: 0x{relHr:X8}");
                    _running = false;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Faulted?.Invoke($"WASAPI 独占渲染线程异常: {ex.Message}");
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

            if (_pendingBurst == null || _pendingOffset >= _pendingBurst.Length)
            {
                if (_queue.TryDequeue(out var next))
                {
                    _pendingBurst = next.Data;
                    _pendingOffset = 0;
                }
                else
                {
                    // 短暂欠载写静音帧以维持 HDMI 功放锁定
                    int chunk = Math.Min(bytesToWrite - written, _silenceBurst.Length);
                    Marshal.Copy(_silenceBurst, 0, dstPtr + written, chunk);
                    written += chunk;
                    continue;
                }
            }

            int copy = Math.Min(bytesToWrite - written, _pendingBurst.Length - _pendingOffset);
            Marshal.Copy(_pendingBurst, _pendingOffset, dstPtr + written, copy);
            _pendingOffset += copy;
            written += copy;
        }
    }

    public void Play()
    {
        _paused = false;
        _clock?.NotifyPauseResume();
        try { _audioClient?.Start(); } catch { }
    }

    public void Pause()
    {
        _paused = true;
        _clock?.NotifyPauseResume();
        try { _audioClient?.Stop(); } catch { }
    }

    public void Seek(double seconds)
    {
        OnRawAudioFlushed();
        if (double.IsFinite(seconds) && seconds >= 0)
            _clock?.ResetAnchor((long)Math.Round(seconds * 10_000_000.0));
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
        if (_clock != null) _clock.IsActive = false;
        try { _bufferEvent?.Set(); } catch { }
        try { _audioClient?.Stop(); } catch { }
        var t = _renderThread;
        _renderThread = null;
        if (t != null && t.IsAlive && t != Thread.CurrentThread)
        {
            try { t.Join(1000); } catch { }
        }
        OnRawAudioFlushed();
    }

    private void CleanupCom()
    {
        if (_audioClockCom != null) { try { Marshal.ReleaseComObject(_audioClockCom); } catch { } _audioClockCom = null; }
        if (_renderClient != null) { try { Marshal.ReleaseComObject(_renderClient); } catch { } _renderClient = null; }
        if (_audioClient != null) { try { Marshal.ReleaseComObject(_audioClient); } catch { } _audioClient = null; }
        if (_device != null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
        if (_enumerator != null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
        _bufferEvent?.Dispose();
        _bufferEvent = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
