using System;
using BiliDesk.Services.Playback.Audio;
using FlyleafLib.MediaPlayer;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 外部音频主时钟测试：
///   · WasapiExclusiveAudioClock：UInt128 换算、S_FALSE 有限重试(≤3)、失败 QPC 回落、单调钳位、Seek 锚点复位；
///   · WinRtAudioClock：低频步进平滑、Seek 硬对齐、前向单调钳位；
///   · FlyleafLib Player.ComputeElapsedTicks / ComputeVideoDistanceMs：1.0x / 1.5x / 2.0x 倍速偏移验证。
/// </summary>
public class ExternalAudioClockTests
{
    private sealed class FakeWasapiClockSource : IWasapiClockSource
    {
        public ulong Frequency { get; set; } = 768_000;
        public Func<int, (int hr, ulong pos, ulong qpc)> OnGetPosition { get; set; } = _ => (0, 0, 0);
        public int CallCount { get; private set; }

        public int GetFrequency(out ulong frequency)
        {
            frequency = Frequency;
            return 0;
        }

        public int GetPosition(out ulong position, out ulong qpcPosition)
        {
            int idx = CallCount++;
            var res = OnGetPosition(idx);
            position = res.pos;
            qpcPosition = res.qpc;
            return res.hr;
        }
    }

    private sealed class FakeWinRtProvider : IWinRtPositionProvider
    {
        public TimeSpan Position { get; set; }
        public double PlaybackRate { get; set; } = 1.0;
        public bool IsPlaying { get; set; } = true;
    }

    private sealed class FakeFlyleafExternalClock : IExternalAudioClock
    {
        public bool IsActive { get; set; } = true;
        public long PositionTicks { get; set; }
        public double PlaybackRate { get; set; } = 1.0;
        public bool IsDiscontinuous { get; set; }
        public long GetPositionTicks() => PositionTicks;
    }

    [Fact]
    public void WasapiClock_ConvertsPositionWithout64BitOverflow()
    {
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            // 100 小时以上的字节位置（直接乘 10_000_000 会逼近或溢出 ulong 上限，UInt128 必须无溢出）
            OnGetPosition = _ => (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 360_000UL, 1_000_000UL),
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 1_000_000) { IsActive = true };

        long ticks = clock.GetPositionTicks();
        Assert.Equal(360_000L * 10_000_000L, ticks);
    }

    [Fact]
    public void WasapiClock_RetriesSFalseAtMostThreeTimes_AndFallsBackToQpcDelta()
    {
        long qpc = 10_000_000;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = call => call switch
            {
                0 => (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 1, 10_000_000UL), // 1.0s
                _ => (WasapiExclusiveAudioClock.HResultFalse, 0, 0),
            },
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => qpc) { IsActive = true };

        Assert.Equal(10_000_000L, clock.GetPositionTicks()); // 1.0s
        Assert.Equal(1, fake.CallCount);

        // 模拟 QPC 前进 250ms，驱动连续返回 S_FALSE -> 必须最多重试 3 次，然后回落到 1.0s + 0.25s
        qpc = 12_500_000;
        long fallback = clock.GetPositionTicks();
        Assert.Equal(1 + WasapiExclusiveAudioClock.MaxGetPositionRetries, fake.CallCount);
        Assert.Equal(12_500_000L, fallback);
    }

    [Fact]
    public void WasapiClock_RecoversWhenSecondSFalseRetrySucceeds()
    {
        int attempt = 0;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ =>
            {
                attempt++;
                return attempt == 1
                    ? (WasapiExclusiveAudioClock.HResultFalse, 0, 0)
                    : (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 2, 20_000_000UL);
            },
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 20_000_000) { IsActive = true };

        Assert.Equal(20_000_000L, clock.GetPositionTicks());
        Assert.Equal(2, fake.CallCount);
    }

    [Fact]
    public void WasapiClock_ClampsBackwardDriverJump_AndResetAnchorAllowsSeek()
    {
        int step = 0;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ => (step++) switch
            {
                0 => (0, 768_000UL * 10, 10_000_000), // 10s
                1 => (0, 768_000UL * 9, 10_500_000),  // 异常驱动倒退至 9s
                _ => (0, 768_000UL * 1, 11_000_000),  // Seek 后新位置 1s
            },
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 10_000_000) { IsActive = true };

        Assert.Equal(100_000_000L, clock.GetPositionTicks());
        Assert.Equal(100_000_000L, clock.GetPositionTicks()); // 单调钳位，绝不倒退到 9s

        clock.ResetAnchor(30_000_000L);
        Assert.True(clock.IsDiscontinuous);
        Assert.Equal(40_000_000L, clock.GetPositionTicks()); // 3s base + 1s hw = 4s
    }

    [Fact]
    public void WinRtClock_SmoothsSmallJitter_AndHardAlignsOnSeek()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider { Position = TimeSpan.FromSeconds(5), PlaybackRate = 1.0, IsPlaying = true };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, clock.GetPositionTicks());

        // QPC 前进 20ms，WinRT 会话仍停在旧值（低频步进），时钟应保持平滑推进不倒退
        qpc = 200_000;
        long smoothed = clock.GetPositionTicks();
        Assert.True(smoothed >= TimeSpan.FromSeconds(5).Ticks);
        Assert.True(smoothed <= TimeSpan.FromMilliseconds(5020).Ticks);

        // Seek 到 30s：大跳变必须硬对齐并标记 IsDiscontinuous
        clock.IsDiscontinuous = false;
        provider.Position = TimeSpan.FromSeconds(30);
        qpc = 400_000;
        long afterSeek = clock.GetPositionTicks();
        Assert.Equal(TimeSpan.FromSeconds(30).Ticks, afterSeek);
        Assert.True(clock.IsDiscontinuous);
    }

    [Theory]
    [InlineData(1.0, 1000, 1000, 0)]
    [InlineData(1.0, 1050, 1000, 50)]
    [InlineData(1.0, 950, 1000, -50)]
    [InlineData(1.5, 1300, 1150, 100)]  // (300/1.5 - 150/1.5) = 200 - 100 = +100ms
    [InlineData(2.0, 1400, 1600, -100)] // (400/2.0 - 600/2.0) = 200 - 300 = -100ms
    public void ScreamerVASD_ExternalClockOffset_MatchesExpectedDistanceMs(
        double speed,
        long frameMs,
        long clockMs,
        int expectedDistanceMs)
    {
        long startTicks = 1000L * 10_000;
        var ext = new FakeFlyleafExternalClock
        {
            IsActive = true,
            PositionTicks = clockMs * 10_000,
            PlaybackRate = speed,
        };

        long elapsed = Player.ComputeElapsedTicks(swElapsedTicks: 999_999, swFreqToTicks: 1.0, ext, startTicks, speed);
        int dist = Player.ComputeVideoDistanceMs(frameMs * 10_000, startTicks, elapsed, speed);

        Assert.Equal(expectedDistanceMs, dist);
    }
}
