using System;
using System.Diagnostics;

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
    private readonly IWasapiClockSource _source;
    private readonly Func<long> _qpc100NsProvider;

    private ulong _frequency;
    private bool _active;
    private bool _discontinuous;
    private bool _hasLastValid;
    private long _basePtsTicks;
    private long _hwOriginTicks;
    private bool _needHwOrigin;
    private long _lastValidHwTicks;
    private long _lastValidQpc100Ns;
    private long _lastReturnedTicks;
    private double _playbackRate = 1.0;

    public WasapiExclusiveAudioClock(IWasapiClockSource source, Func<long>? qpc100NsProvider = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _qpc100NsProvider = qpc100NsProvider ?? DefaultQpc100Ns;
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
            _discontinuous = true;
        }
    }

    public long GetPositionTicks()
    {
        lock (_gate)
        {
            if (_frequency == 0)
            {
                if (_source.GetFrequency(out var freq) >= 0 && freq > 0)
                    _frequency = freq;
                else
                    return _lastReturnedTicks;
            }

            long hwTicks = 0;
            long qpcNow = _qpc100NsProvider();
            bool gotValid = false;

            for (int attempt = 0; attempt < MaxGetPositionRetries; attempt++)
            {
                int hr = _source.GetPosition(out var pos, out var qpcPos);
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
                if (!_hasLastValid)
                    return _lastReturnedTicks;

                long deltaQpc = Math.Max(0, qpcNow - _lastValidQpc100Ns);
                hwTicks = _lastValidHwTicks + deltaQpc;
            }

            long elapsedHw = _needHwOrigin ? 0 : Math.Max(0, hwTicks - _hwOriginTicks);
            long candidate = _basePtsTicks + elapsedHw;
            if (!_discontinuous && candidate < _lastReturnedTicks)
                candidate = _lastReturnedTicks;

            _lastReturnedTicks = candidate;
            return candidate;
        }
    }

    private static long DefaultQpc100Ns()
        => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
}
