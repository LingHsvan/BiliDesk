using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>WASAPI IAudioClock 最小抽象（便于单元测试注入 S_FALSE 与驱动回退）。</summary>
public interface IWasapiClockSource
{
    int GetFrequency(out ulong frequency);
    int GetPosition(out ulong position, out ulong qpcPosition);
}

/// <summary>
/// WASAPI 独占模式主时钟：
///   · 按 pu64Position / GetFrequency()（UInt128 中间精度防溢出）换算为 100ns ticks；
///   · S_FALSE 最多重试 3 次防死循环，全部失败时沿用上次有效时间戳叠加 QPC 增量；
///   · 正常播放期间对时间戳执行单调递增钳位，防止异常驱动回退导致视频卡顿。
/// </summary>
public sealed class WasapiExclusiveAudioClock : IAudioClock
{
    public const int HResultOk = 0;
    public const int HResultFalse = 1;
    public const int MaxGetPositionRetries = 3;

    private readonly object _gate = new();
    private IWasapiClockSource? _source;
    private readonly Func<long> _qpc100NsProvider;

    private ulong _frequency;
    private bool _active;
    private bool _detached;
    private bool _paused;
    private bool _discontinuous;
    private bool _hasLastValid;
    private long _basePtsTicks;
    private long _hwOriginTicks;
    private bool _needHwOrigin;
    private long _lastValidHwTicks;
    private long _lastValidQpc100Ns;
    private long _lastReturnedTicks;
    private long _underrunSilenceTicks;
    private double _playbackRate = 1.0;

    public WasapiExclusiveAudioClock(IWasapiClockSource source, Func<long>? qpc100NsProvider = null, bool deferHwOrigin = false)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _qpc100NsProvider = qpc100NsProvider ?? DefaultQpc100Ns;
        _needHwOrigin = deferHwOrigin;
    }

    public bool IsActive
    {
        get { lock (_gate) return _active; }
        set { lock (_gate) _active = value; }
    }

    public double PlaybackRate
    {
        get { lock (_gate) return _playbackRate; }
        set { lock (_gate) _playbackRate = double.IsFinite(value) && value > 0 ? value : 1.0; }
    }

    public bool IsDiscontinuous
    {
        get { lock (_gate) return _discontinuous; }
        set { lock (_gate) _discontinuous = value; }
    }

    /// <summary>释放底层 COM 时钟源引用前调用，确保并发读取线程安全退出。</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _active = false;
            _detached = true;
            _source = null;
        }
    }

    /// <summary>设置暂停状态；暂停期间禁止按 QPC 增量向外外推硬件时钟。</summary>
    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            _lastValidQpc100Ns = _qpc100NsProvider();
        }
    }

    /// <summary>累计欠载静音帧时长，读取主时钟时予以扣除以防止音画永久超前偏移。</summary>
    public void RecordUnderrunSilence(long durationTicks)
    {
        if (durationTicks <= 0) return;
        lock (_gate)
        {
            _underrunSilenceTicks += durationTicks;
        }
    }

    /// <summary>暂停或恢复时刷新 QPC 基准，避免长暂停后回退补偿产生时钟跳变。</summary>
    public void NotifyPauseResume()
    {
        lock (_gate)
        {
            _lastValidQpc100Ns = _qpc100NsProvider();
        }
    }

    /// <summary>Seek 或设备重连后重置锚点并允许位置跳回（保留硬件流连续性，在下次采样时锁存硬件基线）。</summary>
    public void ResetAnchor(long basePtsTicks)
    {
        lock (_gate)
        {
            _basePtsTicks = Math.Max(0, basePtsTicks);
            _hwOriginTicks = 0;
            _needHwOrigin = true;
            _hasLastValid = false;
            _lastValidHwTicks = 0;
            _lastValidQpc100Ns = _qpc100NsProvider();
            _lastReturnedTicks = _basePtsTicks;
            _underrunSilenceTicks = 0;
            _discontinuous = true;
        }
    }

    public long GetPositionTicks()
    {
        lock (_gate)
        {
            if (!_active || _detached || _source is not { } source)
                return _lastReturnedTicks;

            try
            {
                if (_frequency == 0)
                {
                    if (source.GetFrequency(out var freq) >= 0 && freq > 0)
                        _frequency = freq;
                    else
                        return _lastReturnedTicks;
                }

                long hwTicks = 0;
                long qpcNow = _qpc100NsProvider();
                bool gotValid = false;

                for (int attempt = 0; attempt < MaxGetPositionRetries; attempt++)
                {
                    int hr = source.GetPosition(out var pos, out var qpcPos);
                    if (hr == HResultOk)
                    {
                        hwTicks = (long)((UInt128)pos * 10_000_000UL / _frequency);
                        qpcNow = qpcPos > 0 ? unchecked((long)qpcPos) : _qpc100NsProvider();
                        if (_needHwOrigin)
                        {
                            _hwOriginTicks = hwTicks;
                            _needHwOrigin = false;
                        }
                        _lastValidHwTicks = hwTicks;
                        _lastValidQpc100Ns = qpcNow;
                        _hasLastValid = true;
                        gotValid = true;
                        break;
                    }

                    if (hr != HResultFalse)
                        break;
                }

                if (!gotValid)
                {
                    if (!_hasLastValid || _paused)
                        return _lastReturnedTicks;

                    long deltaQpc = Math.Max(0, qpcNow - _lastValidQpc100Ns);
                    hwTicks = _lastValidHwTicks + deltaQpc;
                }

                long elapsedHw = _needHwOrigin ? 0 : Math.Max(0, hwTicks - _hwOriginTicks);
                long compensatedHw = Math.Max(0, elapsedHw - _underrunSilenceTicks);
                long candidate = _basePtsTicks + compensatedHw;
                if (!_discontinuous && candidate < _lastReturnedTicks)
                    candidate = _lastReturnedTicks;

                _lastReturnedTicks = candidate;
                return candidate;
            }
            catch (Exception ex) when (ex is InvalidComObjectException or COMException or ObjectDisposedException)
            {
                return _lastReturnedTicks;
            }
        }
    }

    private static long DefaultQpc100Ns()
        => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
}
