using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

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
    private const long SeekSettleToleranceTicks = 250L * 10_000;  // 250ms
    internal const long SeekPendingTimeoutTicks = 4_000L * 10_000; // 4s（与 PlaybackStateMachine.SeekInFlightTimeoutTicks 统一）
    private const long SeekTimedOutConvergeToleranceTicks = 2_000L * 10_000; // 2s
    private const long UnseekedZeroTargetThresholdTicks = 500L * 10_000; // 0.5s

    private static long ComputeTimedOutConvergeTolerance(long targetTicks)
        => Math.Min(SeekTimedOutConvergeToleranceTicks, Math.Max(SeekSettleToleranceTicks, targetTicks / 4));

    private readonly object _gate = new();
    private IWinRtPositionProvider? _provider;
    private readonly Func<long> _qpcTicksProvider;

    private bool _active;
    private bool _detached;
    private bool _discontinuous;
    private bool _hasAnchor;
    private bool _pendingSeek;
    private bool _pendingSeekTimedOutAtZero;
    private long _pendingSeekTargetTicks;
    private long _pendingSeekDeadlineQpcTicks;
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
                if (value)
                    _discontinuous = true;
                else
                    _pendingSeekTimedOutAtZero = false;
            }
        }
    }

    /// <summary>Gets whether the last pending seek timed out while the session position remained stuck at zero.</summary>
    public bool IsSeekTimedOutUnconverged
    {
        get { lock (_gate) return _pendingSeekTimedOutAtZero; }
    }

    /// <summary>销毁底层 WinRT 会话前调用，确保并发时钟读取不再访问已关闭对象。</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _active = false;
            _detached = true;
            _hasAnchor = false;
            _pendingSeek = false;
            _pendingSeekTimedOutAtZero = false;
            _provider = null;
        }
    }

    public double PlaybackRate
    {
        get
        {
            lock (_gate)
            {
                if (_detached || _provider is not { } provider)
                    return 1.0;
                try
                {
                    var r = provider.PlaybackRate;
                    return double.IsFinite(r) && r > 0 ? r : 1.0;
                }
                catch (Exception ex) when (ex is ObjectDisposedException or COMException or InvalidComObjectException)
                {
                    return 1.0;
                }
            }
        }
    }

    public bool IsDiscontinuous
    {
        get { lock (_gate) return _discontinuous; }
        set { lock (_gate) _discontinuous = value; }
    }

    /// <summary>暂停或恢复时重置 QPC 外推锚点，避免长暂停后叠加过期 QPC 增量；不提前清除在途 Seek 保护窗口。</summary>
    public void NotifyPauseResume()
    {
        lock (_gate)
        {
            if (_pendingSeek)
            {
                _lastQpcTicks = _qpcTicksProvider();
                return;
            }
            _hasAnchor = false;
        }
    }

    public void NotifySeekCompleted()
    {
        lock (_gate)
        {
            _pendingSeekTimedOutAtZero = false;
            if (!_pendingSeek) return;
            _pendingSeek = false;
            _hasAnchor = false;
            _discontinuous = true;
        }
    }

    /// <summary>在途 Seek 超时或被强制清理时调用：不误清除已锁存的 _pendingSeekTimedOutAtZero。</summary>
    public void NotifySeekTimedOut()
    {
        lock (_gate)
        {
            if (!_pendingSeek) return;
            _pendingSeek = false;

            long rawTicks = -1;
            if (!_detached && _provider is { } provider)
            {
                try { rawTicks = Math.Max(0, provider.Position.Ticks); }
                catch (Exception ex) when (ex is ObjectDisposedException or COMException or InvalidComObjectException)
                {
                    rawTicks = -1;
                }
            }

            if ((rawTicks < 0 || rawTicks == 0) && _pendingSeekTargetTicks > UnseekedZeroTargetThresholdTicks)
            {
                _pendingSeekTimedOutAtZero = true;
                _lastRawSessionTicks = 0;
                _lastSmoothedTicks = _pendingSeekTargetTicks;
                _lastReturnedTicks = _pendingSeekTargetTicks;
                _lastQpcTicks = _qpcTicksProvider();
                _hasAnchor = true;
                _discontinuous = true;
                return;
            }

            if (rawTicks >= 0 && Math.Abs(rawTicks - _pendingSeekTargetTicks) <= SeekSettleToleranceTicks)
            {
                _pendingSeekTimedOutAtZero = false;
                _lastRawSessionTicks = rawTicks;
                _lastSmoothedTicks = rawTicks;
                _lastReturnedTicks = rawTicks;
                _lastQpcTicks = _qpcTicksProvider();
                _hasAnchor = true;
                _discontinuous = true;
                return;
            }

            _hasAnchor = false;
            _discontinuous = true;
        }
    }

    public void NotifySeek(long targetTicks)
    {
        lock (_gate)
        {
            var clamped = Math.Max(0, targetTicks);
            var nowQpc = _qpcTicksProvider();
            _lastRawSessionTicks = clamped;
            _lastSmoothedTicks = clamped;
            _lastReturnedTicks = clamped;
            _lastQpcTicks = nowQpc;
            _hasAnchor = true;
            _pendingSeek = true;
            _pendingSeekTimedOutAtZero = false;
            _pendingSeekTargetTicks = clamped;
            _pendingSeekDeadlineQpcTicks = nowQpc + SeekPendingTimeoutTicks;
            _discontinuous = true;
        }
    }

    public long GetPositionTicks()
    {
        lock (_gate)
        {
            if (!_active || _detached || _provider is not { } provider)
                return _lastReturnedTicks;

            long rawTicks;
            double rate;
            bool playing;
            try
            {
                rawTicks = Math.Max(0, provider.Position.Ticks);
                var r = provider.PlaybackRate;
                rate = double.IsFinite(r) && r > 0 ? r : 1.0;
                playing = provider.IsPlaying;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or COMException or InvalidComObjectException)
            {
                return _lastReturnedTicks;
            }

            var nowQpc = _qpcTicksProvider();

            if (_pendingSeek)
            {
                bool converged = Math.Abs(rawTicks - _pendingSeekTargetTicks) <= SeekSettleToleranceTicks;
                bool timedOut = nowQpc >= _pendingSeekDeadlineQpcTicks;
                if (!converged && !timedOut)
                {
                    _lastQpcTicks = nowQpc;
                    return _pendingSeekTargetTicks;
                }

                // 超时后若会话位置仍停在 0 且目标明显非零，保持目标位置避免以 0 误导外部音画同步
                if (timedOut && !converged && rawTicks == 0 && _pendingSeekTargetTicks > UnseekedZeroTargetThresholdTicks)
                {
                    _pendingSeek = false;
                    _pendingSeekTimedOutAtZero = true;
                    _lastRawSessionTicks = 0;
                    _lastSmoothedTicks = _pendingSeekTargetTicks;
                    _lastReturnedTicks = _pendingSeekTargetTicks;
                    _lastQpcTicks = nowQpc;
                    _hasAnchor = true;
                    _discontinuous = true;
                    return _pendingSeekTargetTicks;
                }

                _pendingSeek = false;
                _pendingSeekTimedOutAtZero = false;
                _lastRawSessionTicks = rawTicks;
                _lastSmoothedTicks = rawTicks;
                _lastReturnedTicks = rawTicks;
                _lastQpcTicks = nowQpc;
                _hasAnchor = true;
                _discontinuous = true;
                return rawTicks;
            }

            if (_pendingSeekTimedOutAtZero)
            {
                long tolerance = ComputeTimedOutConvergeTolerance(_pendingSeekTargetTicks);
                if (rawTicks == 0 || Math.Abs(rawTicks - _pendingSeekTargetTicks) > tolerance)
                {
                    _lastQpcTicks = nowQpc;
                    return _lastReturnedTicks;
                }

                _pendingSeekTimedOutAtZero = false;
                _lastRawSessionTicks = rawTicks;
                _lastSmoothedTicks = rawTicks;
                _lastReturnedTicks = rawTicks;
                _lastQpcTicks = nowQpc;
                _hasAnchor = true;
                _discontinuous = true;
                return rawTicks;
            }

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
