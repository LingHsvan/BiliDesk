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
                0 => (0, 768_000UL * 10, 10_000_000UL), // 10s
                1 => (0, 768_000UL * 9, 10_500_000UL),  // 异常驱动倒退至 9s
                2 => (0, 768_000UL * 11, 11_000_000UL), // Seek 后硬件计数继续涨到 11s（锁存基线）
                3 => (0, 768_000UL * 12, 12_000_000UL), // 12s -> base 3s + 1s = 4s
                4 => (0, 768_000UL * 13, 13_000_000UL), // 13s -> base 3s + 2s = 5s
                _ => (0, 768_000UL * 12, 13_500_000UL), // Seek 后异常倒退至 12s（钳位）
            },
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 10_000_000) { IsActive = true };

        Assert.Equal(100_000_000L, clock.GetPositionTicks());
        Assert.Equal(100_000_000L, clock.GetPositionTicks()); // 单调钳位，绝不倒退到 9s

        clock.ResetAnchor(30_000_000L);
        Assert.True(clock.IsDiscontinuous);
        Assert.Equal(30_000_000L, clock.GetPositionTicks()); // 首次采样锁存硬件基线 11s -> 精确输出 3s

        clock.IsDiscontinuous = false;
        Assert.Equal(40_000_000L, clock.GetPositionTicks()); // 3s + (12s - 11s) = 4s
        Assert.Equal(50_000_000L, clock.GetPositionTicks()); // 3s + (13s - 11s) = 5s
        Assert.Equal(50_000_000L, clock.GetPositionTicks()); // Seek 后同样保持单调钳位
    }

    [Fact]
    public void WasapiClock_AfterSeek_SFalseKeepsAnchorAndLatchesOriginOnFirstOkThenUsesRelativeQpcFallback()
    {
        long qpc = 100_000_000;
        int phase = 0;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ => phase switch
            {
                0 => (WasapiExclusiveAudioClock.HResultFalse, 0UL, 0UL),
                1 => (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 20, 101_000_000UL),
                _ => (WasapiExclusiveAudioClock.HResultFalse, 0UL, 0UL),
            },
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => qpc) { IsActive = true };

        clock.ResetAnchor(30_000_000L); // 3s
        // 首次采样连续 S_FALSE -> 维持 3s 锚点，等待锁存硬件基线
        Assert.Equal(30_000_000L, clock.GetPositionTicks());

        // 首次有效硬件读数 20s -> 锁存 _hwOriginTicks = 20s，输出精确 3s
        phase = 1;
        qpc = 101_000_000;
        Assert.Equal(30_000_000L, clock.GetPositionTicks());

        // 后续再次 S_FALSE，QPC 前进 300ms -> 相对于 _hwOriginTicks 推进到 3.3s，而不是加上 20s
        phase = 2;
        qpc = 104_000_000;
        Assert.Equal(33_000_000L, clock.GetPositionTicks());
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

    [Fact]
    public void ScreamerVASD_TryReanchorExternalClock_UpdatesStartTicksAndClearsDiscontinuous()
    {
        var ext = new FakeFlyleafExternalClock
        {
            IsActive = true,
            IsDiscontinuous = true,
            PositionTicks = 42L * 10_000_000,
        };
        long startTicks = 10L * 10_000_000;

        Assert.True(Player.TryReanchorExternalClock(ext, fallbackFrameTicks: 15L * 10_000_000, ref startTicks));
        Assert.Equal(42L * 10_000_000, startTicks);
        Assert.False(ext.IsDiscontinuous);

        // 非不连续或未激活时不应改动 startTicks
        Assert.False(Player.TryReanchorExternalClock(ext, fallbackFrameTicks: 99L * 10_000_000, ref startTicks));
        Assert.Equal(42L * 10_000_000, startTicks);

        ext.IsActive = false;
        ext.IsDiscontinuous = true;
        Assert.False(Player.TryReanchorExternalClock(ext, fallbackFrameTicks: 99L * 10_000_000, ref startTicks));
        Assert.Equal(42L * 10_000_000, startTicks);
    }

    [Fact]
    public void WinRtClock_NotifyPauseResume_PreventsStaleQpcExtrapolation()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.FromSeconds(12),
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        Assert.Equal(TimeSpan.FromSeconds(12).Ticks, clock.GetPositionTicks());

        // 模拟暂停 10 秒后恢复播放：不应把 10 秒 QPC 差值外推到位置中
        clock.NotifyPauseResume();
        qpc = TimeSpan.FromSeconds(10).Ticks;
        provider.IsPlaying = true;
        provider.Position = TimeSpan.FromSeconds(12);
        Assert.Equal(TimeSpan.FromSeconds(12).Ticks, clock.GetPositionTicks());
    }

    [Fact]
    public void WinRtClock_NotifySeek_MasksStalePosition_AcrossNotifyPauseResume_UntilConvergedOrTimedOut()
    {
        long qpc = 10_000_000;
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.FromSeconds(5),
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, clock.GetPositionTicks());

        // Seek 到 60s，但 WinRT Position 仍停留在旧的 5s
        long target = TimeSpan.FromSeconds(60).Ticks;
        clock.NotifySeek(target);
        qpc += TimeSpan.FromMilliseconds(100).Ticks;
        Assert.Equal(target, clock.GetPositionTicks());

        // OnBufferingCompleted 调用 Play() -> NotifyPauseResume() 不得提前清除 Seek 保护窗口
        clock.NotifyPauseResume();
        qpc += TimeSpan.FromMilliseconds(200).Ticks;
        Assert.Equal(target, clock.GetPositionTicks());

        // Position 收敛到容差内（60.1s）后解除屏蔽
        provider.Position = TimeSpan.FromMilliseconds(60_100);
        qpc += TimeSpan.FromMilliseconds(100).Ticks;
        Assert.Equal(TimeSpan.FromMilliseconds(60_100).Ticks, clock.GetPositionTicks());

        // 再次 Seek 到 90s：2.5s 时仍处于统一 4s 超时窗口内继续屏蔽；满 4s 后允许采信真实 Position
        long target2 = TimeSpan.FromSeconds(90).Ticks;
        clock.NotifySeek(target2);
        provider.Position = TimeSpan.FromSeconds(62);
        qpc += TimeSpan.FromMilliseconds(2_500).Ticks;
        Assert.Equal(target2, clock.GetPositionTicks());
        qpc += (WinRtAudioClock.SeekPendingTimeoutTicks - TimeSpan.FromMilliseconds(2_500).Ticks) + 1;
        Assert.Equal(TimeSpan.FromSeconds(62).Ticks, clock.GetPositionTicks());
    }

    [Fact]
    public void WinRtClock_Detach_PreventsReadingDisposedProvider()
    {
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.FromSeconds(15),
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => 0) { IsActive = true };
        Assert.Equal(TimeSpan.FromSeconds(15).Ticks, clock.GetPositionTicks());

        clock.Detach();
        Assert.False(clock.IsActive);
        Assert.Equal(TimeSpan.FromSeconds(15).Ticks, clock.GetPositionTicks());
    }

    [Fact]
    public void WasapiClock_PausedSFalse_DoesNotExtrapolateWithQpc()
    {
        long qpc = 10_000_000;
        bool returnSFalse = false;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ => returnSFalse
                ? (WasapiExclusiveAudioClock.HResultFalse, 0UL, 0UL)
                : (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 4, (ulong)qpc),
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => qpc) { IsActive = true };

        Assert.Equal(TimeSpan.FromSeconds(4).Ticks, clock.GetPositionTicks());

        // 暂停后即使驱动返回 S_FALSE 且 QPC 前进 5 秒，时钟也必须冻结在 4s
        clock.SetPaused(true);
        returnSFalse = true;
        qpc += TimeSpan.FromSeconds(5).Ticks;
        Assert.Equal(TimeSpan.FromSeconds(4).Ticks, clock.GetPositionTicks());
    }

    [Fact]
    public void WasapiClock_DeductsUnderrunSilence_AndResetsOnSeekAnchor()
    {
        ulong hwSec = 10;
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ => (WasapiExclusiveAudioClock.HResultOk, 768_000UL * hwSec, 0UL),
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 0, deferHwOrigin: true) { IsActive = true };

        // 初始 deferHwOrigin=true，首次读取 10s 锁存原点并输出 0
        Assert.Equal(0L, clock.GetPositionTicks());

        // 硬件推进 2 秒，其中 500ms 为欠载静音 -> 输出 1.5s
        hwSec = 12;
        clock.RecordUnderrunSilence(TimeSpan.FromMilliseconds(500).Ticks);
        Assert.Equal(TimeSpan.FromMilliseconds(1_500).Ticks, clock.GetPositionTicks());

        // Seek 后重置锚点与欠载静音累计
        clock.ResetAnchor(TimeSpan.FromSeconds(30).Ticks);
        Assert.Equal(TimeSpan.FromSeconds(30).Ticks, clock.GetPositionTicks());
        hwSec = 13;
        Assert.Equal(TimeSpan.FromSeconds(31).Ticks, clock.GetPositionTicks());
    }

    [Fact]
    public void WasapiClock_Detach_ReturnsLastTicksWithoutCallingComSource()
    {
        var fake = new FakeWasapiClockSource
        {
            Frequency = 768_000,
            OnGetPosition = _ => (WasapiExclusiveAudioClock.HResultOk, 768_000UL * 7, 0UL),
        };
        var clock = new WasapiExclusiveAudioClock(fake, () => 0) { IsActive = true };
        Assert.Equal(TimeSpan.FromSeconds(7).Ticks, clock.GetPositionTicks());
        int callsBeforeDetach = fake.CallCount;

        clock.Detach();
        Assert.False(clock.IsActive);
        Assert.Equal(TimeSpan.FromSeconds(7).Ticks, clock.GetPositionTicks());
        Assert.Equal(callsBeforeDetach, fake.CallCount);
    }

    [Theory]
    [InlineData(2001, true, false)]
    [InlineData(10000, true, false)]
    [InlineData(2001, false, true)]
    [InlineData(2000, false, false)]
    public void ScreamerVASD_ShouldRebufferOnEarlyVideo_DisablesRebufferLoopForExternalClock(
        int vDistanceMs,
        bool isExternalClockActive,
        bool expectedRebuffer)
    {
        Assert.Equal(expectedRebuffer, Player.ShouldRebufferOnEarlyVideo(vDistanceMs, isExternalClockActive));
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]   // VideoDecoder.IsRunning 瞬态为 false 但 Player.IsPlaying=true 时仍须启动音频管线
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    public void DecoderContext_ShouldStartAudioAfterSeek_StartsWhenPlayerPlayingEvenIfVideoDecoderTransientlyNotRunning(
        bool interrupt,
        bool videoDecoderRunning,
        bool playerIsPlaying,
        bool expected)
    {
        Assert.Equal(
            expected,
            FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldStartAudioAfterSeek(
                interrupt,
                videoDecoderRunning,
                playerIsPlaying));
    }

    [Fact]
    public void Player_PlanEnsureNativeAudioStarted_CoversDemuxerDecoderVoiceAndScreamerContract()
    {
        // 1) 外置时钟仍激活 / 暂停 / 未打开 / 禁音轨 -> 全部跳过
        var extActive = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, externalAudioActive: true, true, true, false, false, false, false, false, false, true, false);
        Assert.Equal(default, extActive);

        var paused = Player.PlanEnsureNativeAudioStarted(
            Status.Paused, false, false, true, true, false, false, false, false, false, false, true, false);
        Assert.Equal(default, paused);

        var closed = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, false, audioOpenedRealtime: false, true, false, false, false, false, false, false, true, false);
        Assert.Equal(default, closed);

        var disabled = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, false, true, audioEnabled: false, false, false, false, false, false, false, true, false);
        Assert.Equal(default, disabled);

        // 2) 外置时钟已清空、Playing 态且管线/设备/Screamer 均未启动 -> 先拉起解复用解码与设备初始化，设备未就绪前不启动 Screamer
        var fullWake = Player.PlanEnsureNativeAudioStarted(
            Status.Playing,
            requiresBuffering: false,
            externalAudioActive: false,
            audioOpenedRealtime: true,
            audioEnabled: true,
            audioDecoderDisposed: false,
            audioDecoderRunning: false,
            onVideoDemuxer: false,
            audioDemuxerDisposed: false,
            audioDemuxerRunning: false,
            audioDeviceReady: false,
            videoOpened: true,
            screamerAudioRunning: false);
        Assert.True(fullWake.StartDemuxerAndDecoder);
        Assert.True(fullWake.EnsureAudioDeviceInitialized);
        Assert.False(fullWake.StartAudioScreamer);

        // 2b) 设备就绪后 -> 计划启动 Screamer
        var readyWake = Player.PlanEnsureNativeAudioStarted(
            Status.Playing,
            requiresBuffering: false,
            externalAudioActive: false,
            audioOpenedRealtime: true,
            audioEnabled: true,
            audioDecoderDisposed: false,
            audioDecoderRunning: false,
            onVideoDemuxer: false,
            audioDemuxerDisposed: false,
            audioDemuxerRunning: false,
            audioDeviceReady: true,
            videoOpened: true,
            screamerAudioRunning: false);
        Assert.True(readyWake.StartDemuxerAndDecoder);
        Assert.False(readyWake.EnsureAudioDeviceInitialized);
        Assert.True(readyWake.StartAudioScreamer);

        // 3) 仅 AudioDemuxer 停止 -> 仍拉起解复用与解码
        var demuxerStopped = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, false, true, true, false, true, false, false, false, true, true, true);
        Assert.True(demuxerStopped.StartDemuxerAndDecoder);
        Assert.False(demuxerStopped.EnsureAudioDeviceInitialized);
        Assert.False(demuxerStopped.StartAudioScreamer);

        // 4) 仅 Screamer 未启动且无缓冲 -> 启动 Screamer，不重复拉起已在跑的解码与设备
        var screamerOnly = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, false, true, true, false, true, false, false, true, true, true, false);
        Assert.False(screamerOnly.StartDemuxerAndDecoder);
        Assert.False(screamerOnly.EnsureAudioDeviceInitialized);
        Assert.True(screamerOnly.StartAudioScreamer);

        // 5) Screamer 已运行 -> 绝不重复重启打断音频
        var alreadyRunning = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, false, false, true, true, false, true, false, false, true, true, true, true);
        Assert.False(alreadyRunning.StartAudioScreamer);

        // 6) requiresBuffering=true -> 不抢跑启动 Screamer，但仍允许拉起解码与初始化设备
        var buffering = Player.PlanEnsureNativeAudioStarted(
            Status.Playing, requiresBuffering: true, false, true, true, false, false, false, false, false, false, true, false);
        Assert.True(buffering.StartDemuxerAndDecoder);
        Assert.True(buffering.EnsureAudioDeviceInitialized);
        Assert.False(buffering.StartAudioScreamer);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void Player_ShouldStopAudioScreamerForClockTransition_StopsOnBothDirections(
        bool latestIsExternal,
        bool wasExternalAudio,
        bool expected)
    {
        Assert.Equal(
            expected,
            Player.ShouldStopAudioScreamerForClockTransition(latestIsExternal, wasExternalAudio));
    }

    [Fact]
    public void WinRtClock_PendingSeekTimeoutAtZero_HoldsTargetAndRecoversOnceSessionAdvances()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.Zero,
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        long target = TimeSpan.FromSeconds(45).Ticks;
        clock.NotifySeek(target);

        // 2.5s 时仍处于统一 4s 超时窗口内，未锁存超时状态
        qpc += TimeSpan.FromMilliseconds(2_500).Ticks;
        Assert.Equal(target, clock.GetPositionTicks());
        Assert.False(clock.IsSeekTimedOutUnconverged);

        // 超过统一 4s 超时窗口且会话仍停在 0：绝不回退到 0 误导外部同步
        qpc += (WinRtAudioClock.SeekPendingTimeoutTicks - TimeSpan.FromMilliseconds(2_500).Ticks) + 1;
        Assert.Equal(target, clock.GetPositionTicks());
        Assert.True(clock.IsSeekTimedOutUnconverged);

        // 后续读取只要 rawTicks 仍为 0 继续维持目标
        qpc += TimeSpan.FromMilliseconds(500).Ticks;
        Assert.Equal(target, clock.GetPositionTicks());
        Assert.True(clock.IsSeekTimedOutUnconverged);

        // 会话开始推进到目标附近（44s，落入收敛容差内）后解除并硬对齐
        provider.Position = TimeSpan.FromSeconds(44);
        qpc += TimeSpan.FromMilliseconds(200).Ticks;
        Assert.Equal(TimeSpan.FromSeconds(44).Ticks, clock.GetPositionTicks());
        Assert.False(clock.IsSeekTimedOutUnconverged);
        Assert.True(clock.IsDiscontinuous);
    }

    [Fact]
    public void WinRtClock_SeekTimeoutUnifiedWithStateMachine_AndNotifySeekTimedOutPreservesZeroLatch()
    {
        Assert.Equal(
            WinRtAudioClock.SeekPendingTimeoutTicks,
            WinRtDolbyAudioBackend.PlaybackStateMachine.SeekInFlightTimeoutTicks);
        Assert.Equal(WinRtAudioClock.SeekPendingTimeoutTicks, TimeSpan.FromSeconds(4).Ticks);

        long qpc = 0;
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.Zero,
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        long target = TimeSpan.FromSeconds(45).Ticks;
        clock.NotifySeek(target);

        // 位置停在 0 时调用超时清理：锁存 IsSeekTimedOutUnconverged 并维持目标位置
        clock.NotifySeekTimedOut();
        Assert.True(clock.IsSeekTimedOutUnconverged);
        Assert.Equal(target, clock.GetPositionTicks());

        // 再次调用 NotifySeekTimedOut 不得清除既有 _pendingSeekTimedOutAtZero 锁存
        clock.NotifySeekTimedOut();
        Assert.True(clock.IsSeekTimedOutUnconverged);
        Assert.Equal(target, clock.GetPositionTicks());

        // 只有收到真实 NotifySeekCompleted 才清除锁存
        clock.NotifySeekCompleted();
        Assert.False(clock.IsSeekTimedOutUnconverged);
    }

    [Fact]
    public void WinRtClock_PendingSeekTimedOutAtZero_RequiresNearTargetOrRealSeekCompletedToClear()
    {
        long qpc = 0;
        var provider = new FakeWinRtProvider
        {
            Position = TimeSpan.Zero,
            PlaybackRate = 1.0,
            IsPlaying = true,
        };
        var clock = new WinRtAudioClock(provider, () => qpc) { IsActive = true };

        long target = TimeSpan.FromSeconds(45).Ticks;
        clock.NotifySeek(target);
        qpc += WinRtAudioClock.SeekPendingTimeoutTicks + 1;
        Assert.Equal(target, clock.GetPositionTicks());
        Assert.True(clock.IsSeekTimedOutUnconverged);

        // 任意远离目标的非零 rawTicks（50ms / 500ms / 5s）不得提前解除锁存
        foreach (var staleMs in new[] { 50, 500, 5_000 })
        {
            provider.Position = TimeSpan.FromMilliseconds(staleMs);
            qpc += TimeSpan.FromMilliseconds(200).Ticks;
            Assert.Equal(target, clock.GetPositionTicks());
            Assert.True(clock.IsSeekTimedOutUnconverged);
        }

        // 接近目标（44s，落入 2s 收敛容差内）后解除锁存并置 IsDiscontinuous
        clock.IsDiscontinuous = false;
        provider.Position = TimeSpan.FromSeconds(44);
        qpc += TimeSpan.FromMilliseconds(200).Ticks;
        Assert.Equal(TimeSpan.FromSeconds(44).Ticks, clock.GetPositionTicks());
        Assert.False(clock.IsSeekTimedOutUnconverged);
        Assert.True(clock.IsDiscontinuous);
    }

    [Fact]
    public void WasapiClock_PlaybackRateRemainsFixedAtOneX()
    {
        var clock = new WasapiExclusiveAudioClock(new FakeWasapiClockSource());
        Assert.Equal(1.0, clock.PlaybackRate);

        clock.PlaybackRate = 2.0;
        Assert.Equal(1.0, clock.PlaybackRate);

        clock.PlaybackRate = 0.5;
        Assert.Equal(1.0, clock.PlaybackRate);
    }
}
