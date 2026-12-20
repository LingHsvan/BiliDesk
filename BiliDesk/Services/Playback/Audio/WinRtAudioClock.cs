using System;
using System.Diagnostics;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>WinRT 播放会话位置读取抽象（便于单元测试注入模拟数据）。</summary>
public interface IWinRtPositionProvider
{
    TimeSpan Position { get; }
    double PlaybackRate { get; }
    bool IsPlaying { get; }
}

/// <summary>
/// 封装 WinRT MediaPlaybackSession.Position 的平滑主时钟。
/// 结合 QPC 外推与轻量指数滑动平均（EMA）吸收低频步进抖动，在 Seek 或大跳变时硬对齐并置 IsDiscontinuous。
/// </summary>
public sealed class WinRtAudioClock : IAudioClock
{
    private const double SmoothAlpha = 0.2;
    private const long SoftSmoothThresholdTicks = 40L * 10_000;   // 40ms
    private const long HardResyncThresholdTicks = 80L * 10_000;   // 80ms

    private readonly object _gate = new();
    private readonly IWinRtPositionProvider _provider;
    private readonly Func<long> _qpcTicksProvider;

    private bool _active;
    private bool _discontinuous;
    private bool _hasAnchor;
    private long _lastRawSessionTicks;
    private long _lastQpcTicks;
    private long _lastSmoothedTicks;
    private long _lastReturnedTicks;

    public WinRtAudioClock(IWinRtPositionProvider provider, Func<long>? qpcTicksProvider = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _qpcTicksProvider = qpcTicksProvider ?? DefaultQpcTicks;
    }

    public bool IsActive
    {
        get { lock (_gate) return _active; }
        set
        {
            lock (_gate)
            {
                if (_active == value) return;
                _active = value;
                _hasAnchor = false;
                if (value) _discontinuous = true;
            }
        }
    }

    public double PlaybackRate
    {
        get
        {
            var r = _provider.PlaybackRate;
            return double.IsFinite(r) && r > 0 ? r : 1.0;
        }
    }

    public bool IsDiscontinuous
    {
        get { lock (_gate) return _discontinuous; }
        set { lock (_gate) _discontinuous = value; }
    }

    /// <summary>暂停或恢复时重置 QPC 外推锚点，避免长暂停后叠加过期 QPC 增量。</summary>
    public void NotifyPauseResume()
    {
        lock (_gate)
        {
            _hasAnchor = false;
        }
    }

    public void NotifySeek(long targetTicks)
    {
        lock (_gate)
        {
            var clamped = Math.Max(0, targetTicks);
            _lastRawSessionTicks = clamped;
            _lastSmoothedTicks = clamped;
            _lastReturnedTicks = clamped;
            _lastQpcTicks = _qpcTicksProvider();
            _hasAnchor = true;
            _discontinuous = true;
        }
    }

    public long GetPositionTicks()
    {
        var rawTicks = Math.Max(0, _provider.Position.Ticks);
        var rate = PlaybackRate;
        var playing = _provider.IsPlaying;
        var nowQpc = _qpcTicksProvider();

        lock (_gate)
        {
            if (!_hasAnchor)
            {
                _hasAnchor = true;
                _lastRawSessionTicks = rawTicks;
                _lastSmoothedTicks = rawTicks;
                _lastReturnedTicks = rawTicks;
                _lastQpcTicks = nowQpc;
                return rawTicks;
            }

            long qpcDelta = Math.Max(0, nowQpc - _lastQpcTicks);
            long extrapolated = playing
                ? _lastSmoothedTicks + (long)(qpcDelta * rate)
                : _lastSmoothedTicks;

            long error = rawTicks - extrapolated;
            long smoothed;

            if (Math.Abs(error) >= HardResyncThresholdTicks || rawTicks + HardResyncThresholdTicks < _lastRawSessionTicks)
            {
                // Seek 或剧烈跳变：立即硬对齐
                smoothed = rawTicks;
                _discontinuous = true;
            }
            else if (Math.Abs(error) <= SoftSmoothThresholdTicks)
            {
                // 小抖动：EMA 轻量平滑吸收
                smoothed = extrapolated + (long)(error * SmoothAlpha);
            }
            else
            {
                smoothed = extrapolated + (long)(error * 0.5);
            }

            _lastRawSessionTicks = rawTicks;
            _lastQpcTicks = nowQpc;
            _lastSmoothedTicks = Math.Max(0, smoothed);

            // 正常播放期间单调递增钳位（避免低频回读导致微回退）
            if (playing && !_discontinuous && _lastSmoothedTicks < _lastReturnedTicks)
                _lastSmoothedTicks = _lastReturnedTicks;

            _lastReturnedTicks = _lastSmoothedTicks;
            return _lastReturnedTicks;
        }
    }

    private static long DefaultQpcTicks()
        => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
}
