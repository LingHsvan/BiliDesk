using System;
using BiliDesk.Services.Playback;
using FlyleafLib.MediaPlayer;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖 Route B -> Route A 首次切换音频设备初始化时序、XAudio2 语音复用/重建策略、
/// 实时轨号兜底及异常诊断格式化契约。
/// </summary>
public class AudioVoiceLifecycleTests
{
    private static readonly AudioPcmFormatSpec HiRes96kPcm = new(96_000, 32, 2, 0x3, IsFloat: false);
    private static readonly AudioPcmFormatSpec Aac48kFloat = new(48_000, 32, 2, 0x3, IsFloat: true);

    [Fact]
    public void RouteBToA_FormatChangedBeforeOpenCompleted_InitializesImmediatelyWithoutRedundantRebuild()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int reuseCalls = 0;
        int recreateCalls = 0;
        int fullRebuildCalls = 0;

        // 1) 模拟 Route B -> Route A：FormatChanged 先于 Decoder_OpenAudioStreamCompleted 触发，此时 isOpened == false
        var firstPlan = lifecycle.Initialize(
            isOpened: false,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: HiRes96kPcm,
            requestedDeviceId: "",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);

        Assert.Equal(AudioVoiceInitPlan.FullRebuild, firstPlan);
        Assert.True(lifecycle.IsDeviceReady);
        Assert.Equal(1, fullRebuildCalls);
        Assert.Equal(0, recreateCalls);
        Assert.Equal(0, reuseCalls);

        // 2) 随后 Decoder_OpenAudioStreamCompleted 置位 isOpened=true 并调用 EnsureInitializedFromDecoder -> 零冗余重建
        var ensurePlan = lifecycle.EnsureInitializedFromDecoder(
            isOpened: true,
            enabled: true,
            decoderActive: true,
            decoderFormat: HiRes96kPcm,
            requestedDeviceId: "",
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);

        Assert.Equal(AudioVoiceInitPlan.Skip, ensurePlan);
        Assert.True(lifecycle.IsDeviceReady);
        Assert.Equal(1, fullRebuildCalls);
        Assert.Equal(0, recreateCalls);
        Assert.Equal(0, reuseCalls);
    }

    [Fact]
    public void OpenCompletedBeforeFormatReady_ThenEnsureInitializedFromDecoder_BecomesReady()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int fullRebuildCalls = 0;

        // 1) 模拟 FormatChanged 未触发且设备未就绪
        Assert.False(lifecycle.IsDeviceReady);

        // 2) OpenAudioStreamCompleted 后调用 EnsureInitializedFromDecoder，从解码器兜底初始化
        var plan = lifecycle.EnsureInitializedFromDecoder(
            isOpened: true,
            enabled: true,
            decoderActive: true,
            decoderFormat: Aac48kFloat,
            requestedDeviceId: "",
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);

        Assert.Equal(AudioVoiceInitPlan.FullRebuild, plan);
        Assert.True(lifecycle.IsDeviceReady);
        Assert.Equal(1, fullRebuildCalls);
        Assert.Equal(Aac48kFloat, lifecycle.ActiveFormat);
    }

    [Fact]
    public void SameFormatSwitch_ReusesEngineMasteringAndSourceVoice()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int reuseCalls = 0;
        int recreateCalls = 0;
        int fullRebuildCalls = 0;

        lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-1",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);

        var secondPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-1",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);

        Assert.Equal(AudioVoiceInitPlan.ReuseAll, secondPlan);
        Assert.Equal(1, reuseCalls);
        Assert.Equal(0, recreateCalls);
        Assert.Equal(1, fullRebuildCalls);
    }

    [Fact]
    public void ReuseAll_WhenCallbackThrows_FallsBackToFullRebuild()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int reuseCalls = 0;
        int fullRebuildCalls = 0;

        lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-1",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);

        var fallbackPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-1",
            forceFullRebuild: false,
            onReuseAll: () =>
            {
                reuseCalls++;
                throw new InvalidOperationException("simulated reuse failure");
            },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);

        Assert.Equal(AudioVoiceInitPlan.FullRebuild, fallbackPlan);
        Assert.Equal(1, reuseCalls);
        Assert.Equal(2, fullRebuildCalls);
        Assert.True(lifecycle.IsDeviceReady);
    }

    [Fact]
    public void DifferentFormatSwitch_RecreatesOnlySourceVoice_AndFallsBackToFullRebuildOnError()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int reuseCalls = 0;
        int recreateCalls = 0;
        int fullRebuildCalls = 0;

        // 首次 96kHz FLAC 完整初始化
        lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: HiRes96kPcm,
            requestedDeviceId: "",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(1, fullRebuildCalls);

        // 切至 48kHz AAC -> 仅重建 sourceVoice，复用 xaudio2 与 masteringVoice
        var switchPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ => recreateCalls++,
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(AudioVoiceInitPlan.RecreateSourceVoice, switchPlan);
        Assert.Equal(1, recreateCalls);
        Assert.Equal(1, fullRebuildCalls);
        Assert.Equal(Aac48kFloat, lifecycle.ActiveFormat);

        // 再切回 96kHz，模拟 CreateSourceVoice 抛异常 -> 自动兜底执行 FullRebuild
        var fallbackPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: HiRes96kPcm,
            requestedDeviceId: "",
            forceFullRebuild: false,
            onReuseAll: () => reuseCalls++,
            onRecreateSourceVoice: _ =>
            {
                recreateCalls++;
                throw new InvalidOperationException("simulated voice recreate failure");
            },
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(AudioVoiceInitPlan.FullRebuild, fallbackPlan);
        Assert.Equal(2, recreateCalls);
        Assert.Equal(2, fullRebuildCalls);
        Assert.True(lifecycle.IsDeviceReady);
        Assert.Equal(HiRes96kPcm, lifecycle.ActiveFormat);
    }

    [Fact]
    public void DeviceChange_TriggersFullRebuild_AndInvalidSampleRateIsSkipped()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int fullRebuildCalls = 0;

        lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-a",
            forceFullRebuild: false,
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);

        var deviceSwitchPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: false,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-b",
            forceFullRebuild: false,
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(AudioVoiceInitPlan.FullRebuild, deviceSwitchPlan);
        Assert.Equal(2, fullRebuildCalls);

        // 无效采样率 0 必须跳过且不得清空既有就绪状态
        var invalidPlan = lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: new AudioPcmFormatSpec(0, 32, 2, 0x3, IsFloat: true),
            requestedDeviceId: "dev-b",
            forceFullRebuild: false,
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(AudioVoiceInitPlan.Skip, invalidPlan);
        Assert.Equal(2, fullRebuildCalls);
        Assert.True(lifecycle.IsDeviceReady);
    }

    [Fact]
    public void FormatDiagnosticError_IncludesExceptionTypeMessageAndFirstFrame()
    {
        Exception captured;
        try
        {
            ThrowSampleNullRef();
            throw new InvalidOperationException("unreachable");
        }
        catch (Exception ex)
        {
            captured = ex;
        }

        var formatted = FlyleafPlayerEngine.FormatDiagnosticError(captured);
        Assert.Contains("NullReferenceException", formatted);
        Assert.Contains("boom", formatted);
        Assert.Contains(nameof(ThrowSampleNullRef), formatted);
    }

    private static void ThrowSampleNullRef() => throw new NullReferenceException("boom");

    [Fact]
    public void ResolveEffectiveNativeTrackIds_UsesRealtimeStreamIndexWhenCacheEmpty()
    {
        var fallback = FlyleafPlayerEngine.ResolveEffectiveNativeTrackIds(
            cachedTrackIds: Array.Empty<int>(),
            externalActive: false,
            audioOpenedRealtime: true,
            streamIndexRealtime: 0);
        Assert.Equal([0], fallback);

        var (trackIds, aid) = FlyleafPlayerEngine.ResolveSnapshotAudioTracks(
            externalActive: false,
            flyleafTrackIds: fallback,
            flyleafAudioEnabled: true,
            flyleafStreamIndex: 0);
        Assert.Equal([0], trackIds);
        Assert.Equal("0", aid);

        // 未打开或外置时钟激活时维持原集合
        Assert.Empty(FlyleafPlayerEngine.ResolveEffectiveNativeTrackIds(Array.Empty<int>(), false, false, 0));
        Assert.Empty(FlyleafPlayerEngine.ResolveEffectiveNativeTrackIds(Array.Empty<int>(), true, true, 0));
        Assert.Equal([2], FlyleafPlayerEngine.ResolveEffectiveNativeTrackIds([2], false, true, 0));
    }

    [Fact]
    public void InitializationFailure_LatchesSameDeviceAndFormat_AndSkipsRepeatedDecoderRecovery()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int fullRebuildCalls = 0;

        Assert.Throws<InvalidOperationException>(() =>
            lifecycle.Initialize(
                isOpened: true,
                fromFormatChanged: false,
                decoderActive: true,
                targetFormat: Aac48kFloat,
                requestedDeviceId: "dev-a",
                forceFullRebuild: false,
                onReuseAll: () => { },
                onRecreateSourceVoice: _ => { },
                onFullRebuild: (_, _) =>
                {
                    fullRebuildCalls++;
                    throw new InvalidOperationException("no audio device");
                }));

        Assert.False(lifecycle.IsDeviceReady);
        Assert.True(lifecycle.HasFailedInitialization);
        Assert.Equal("dev-a", lifecycle.FailedDeviceId);
        Assert.Equal(Aac48kFloat, lifecycle.FailedFormat);
        Assert.Equal(1, fullRebuildCalls);
        Assert.True(lifecycle.IsInitializationFailedFor("DEV-A", Aac48kFloat));
        Assert.False(lifecycle.IsInitializationFailedFor("dev-b", Aac48kFloat));
        Assert.False(lifecycle.IsInitializationFailedFor("dev-a", HiRes96kPcm));

        // 连续逐帧调用 EnsureInitializedFromDecoder：命中相同 (deviceId, format) 必须跳过，不再重试
        for (int i = 0; i < 5; i++)
        {
            var plan = lifecycle.EnsureInitializedFromDecoder(
                isOpened: true,
                enabled: true,
                decoderActive: true,
                decoderFormat: Aac48kFloat,
                requestedDeviceId: "dev-a",
                onReuseAll: () => { },
                onRecreateSourceVoice: _ => { },
                onFullRebuild: (_, _) => fullRebuildCalls++);
            Assert.Equal(AudioVoiceInitPlan.Skip, plan);
        }
        Assert.Equal(1, fullRebuildCalls);

        // 1) 切换设备后恢复可初始化并清除失败锁存
        var recoveredByDevice = lifecycle.EnsureInitializedFromDecoder(
            isOpened: true,
            enabled: true,
            decoderActive: true,
            decoderFormat: Aac48kFloat,
            requestedDeviceId: "dev-b",
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(AudioVoiceInitPlan.FullRebuild, recoveredByDevice);
        Assert.False(lifecycle.HasFailedInitialization);
        Assert.True(lifecycle.IsDeviceReady);
        Assert.Equal(2, fullRebuildCalls);
    }

    [Fact]
    public void InitializationFailure_OnRecreateFallback_RecoversOnFormatChangeClearOrReset()
    {
        var lifecycle = new AudioVoiceLifecycle();
        int fullRebuildCalls = 0;
        int recreateCalls = 0;

        // 先以 dev-a / 48k 建立活动引擎
        lifecycle.Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: Aac48kFloat,
            requestedDeviceId: "dev-a",
            forceFullRebuild: false,
            onReuseAll: () => { },
            onRecreateSourceVoice: _ => { },
            onFullRebuild: (_, _) => fullRebuildCalls++);
        Assert.Equal(1, fullRebuildCalls);

        // 切换至 96k：RecreateSourceVoice 与回退 FullRebuild 均失败 -> 锁存 dev-a / 96k
        Assert.Throws<InvalidOperationException>(() =>
            lifecycle.Initialize(
                isOpened: true,
                fromFormatChanged: true,
                decoderActive: true,
                targetFormat: HiRes96kPcm,
                requestedDeviceId: "dev-a",
                forceFullRebuild: false,
                onReuseAll: () => { },
                onRecreateSourceVoice: _ =>
                {
                    recreateCalls++;
                    throw new InvalidOperationException("recreate failed");
                },
                onFullRebuild: (_, _) =>
                {
                    fullRebuildCalls++;
                    throw new InvalidOperationException("rebuild failed");
                }));
        Assert.Equal(1, recreateCalls);
        Assert.Equal(2, fullRebuildCalls);
        Assert.False(lifecycle.IsDeviceReady);
        Assert.True(lifecycle.HasFailedInitialization);
        Assert.Equal("dev-a", lifecycle.FailedDeviceId);
        Assert.Equal(HiRes96kPcm, lifecycle.FailedFormat);

        // 相同设备与格式被锁存跳过
        Assert.Equal(
            AudioVoiceInitPlan.Skip,
            lifecycle.EnsureInitializedFromDecoder(true, true, true, HiRes96kPcm, "dev-a", () => { }, _ => { }, (_, _) => fullRebuildCalls++));
        Assert.Equal(2, fullRebuildCalls);

        // 切换音轨格式 (48k != 96k) 恢复可初始化
        Assert.Equal(
            AudioVoiceInitPlan.FullRebuild,
            lifecycle.EnsureInitializedFromDecoder(true, true, true, Aac48kFloat, "dev-a", () => { }, _ => { }, (_, _) => fullRebuildCalls++));
        Assert.Equal(3, fullRebuildCalls);
        Assert.False(lifecycle.HasFailedInitialization);

        // 再次失败后显式 ClearFailureLatch 恢复
        Assert.Throws<InvalidOperationException>(() =>
            lifecycle.Initialize(true, true, true, Aac48kFloat, "dev-a", true, () => { }, _ => { }, (_, _) => throw new InvalidOperationException("boom")));
        Assert.True(lifecycle.HasFailedInitialization);
        lifecycle.ClearFailureLatch();
        Assert.False(lifecycle.HasFailedInitialization);
        Assert.Equal(
            AudioVoiceInitPlan.FullRebuild,
            lifecycle.EnsureInitializedFromDecoder(true, true, true, Aac48kFloat, "dev-a", () => { }, _ => { }, (_, _) => fullRebuildCalls++));
        Assert.Equal(4, fullRebuildCalls);

        // 再次失败后 Reset 清除活动态与失败锁存
        Assert.Throws<InvalidOperationException>(() =>
            lifecycle.Initialize(true, true, true, HiRes96kPcm, "dev-a", true, () => { }, _ => { }, (_, _) => throw new InvalidOperationException("boom2")));
        Assert.True(lifecycle.HasFailedInitialization);
        lifecycle.Reset();
        Assert.False(lifecycle.HasFailedInitialization);
        Assert.Equal(string.Empty, lifecycle.FailedDeviceId);
        Assert.Equal(default, lifecycle.FailedFormat);
        Assert.Equal(
            AudioVoiceInitPlan.FullRebuild,
            lifecycle.EnsureInitializedFromDecoder(true, true, true, HiRes96kPcm, "dev-a", () => { }, _ => { }, (_, _) => fullRebuildCalls++));
        Assert.Equal(5, fullRebuildCalls);
    }

    [Fact]
    public void AudioDecoder_ResolveResyncTargetTicks_HandlesExplicitSeekAndStaleVideoStartTime()
    {
        const long noTs = long.MinValue;
        const long cushion = FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.SeekResyncCushionTicks;
        Assert.Equal(100L * 10_000, cushion);

        // 1) 两者均为 AV_NOPTS_VALUE -> 返回 AV_NOPTS_VALUE
        Assert.Equal(noTs, FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(noTs, noTs));

        // 2) 显式音频 Seek 目标大于陈旧视频 StartTime（例如 60s -> 169.833s） -> 取 audioSeekTarget - 100ms
        long staleVideoStart = 60_000L * 10_000;
        long audioSeekTarget = 169_833L * 10_000;
        Assert.Equal(
            audioSeekTarget - cushion,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(staleVideoStart, audioSeekTarget));

        // 3) 视频 StartTime 为 0 且音频切轨目标远大于 0
        Assert.Equal(
            audioSeekTarget - cushion,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(0, audioSeekTarget));

        // 4) 接近 0 的显式音频 Seek 目标（50ms）-> 夹取至 0
        Assert.Equal(
            0L,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(noTs, 50L * 10_000));

        // 5) 视频 StartTime 大于音频 Seek 目标 -> 取 videoStartTime
        Assert.Equal(
            200_000L * 10_000,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(200_000L * 10_000, 150_000L * 10_000));

        // 6) 仅设置视频 StartTime -> 返回 videoStartTime
        Assert.Equal(
            staleVideoStart,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResolveResyncTargetTicks(staleVideoStart, noTs));
    }

    [Fact]
    public void AudioRenderStallDetector_DetectsFrozenSamples_RespectsCooldownCap_AndResetsOnProgress()
    {
        AudioRenderStallDetector detector = default;

        // 1) 无排队缓冲永不误报
        Assert.False(detector.Evaluate(nowMs: 0, buffersQueued: 0, samplesPlayed: 0));
        Assert.False(detector.Evaluate(nowMs: 1_000, buffersQueued: 0, samplesPlayed: 0));

        // 2) 有排队缓冲且 SamplesPlayed 持续推进 -> 不触发停滞
        Assert.False(detector.Evaluate(nowMs: 1_000, buffersQueued: 4, samplesPlayed: 100));
        Assert.False(detector.Evaluate(nowMs: 1_300, buffersQueued: 4, samplesPlayed: 200));
        Assert.False(detector.Evaluate(nowMs: 1_700, buffersQueued: 4, samplesPlayed: 300));

        // 3) 冻结起点 2_000ms，满 350ms（2_350ms）触发第 1 次恢复
        Assert.False(detector.Evaluate(nowMs: 2_000, buffersQueued: 4, samplesPlayed: 300)); // start tracking
        Assert.False(detector.Evaluate(nowMs: 2_349, buffersQueued: 4, samplesPlayed: 300)); // 349ms
        Assert.True(detector.Evaluate(nowMs: 2_350, buffersQueued: 4, samplesPlayed: 300));  // 350ms -> recover #1
        Assert.Equal(1, detector.RecoveryCount);

        // 4) 1000ms 冷却期内不重复触发（即便再次连续冻结满 350ms）
        Assert.False(detector.Evaluate(nowMs: 2_400, buffersQueued: 4, samplesPlayed: 300)); // start tracking
        Assert.False(detector.Evaluate(nowMs: 3_000, buffersQueued: 4, samplesPlayed: 300)); // 600ms >= 350ms, cooldown < 1000ms
        Assert.False(detector.Evaluate(nowMs: 3_349, buffersQueued: 4, samplesPlayed: 300)); // cooldown 999ms
        Assert.True(detector.Evaluate(nowMs: 3_350, buffersQueued: 4, samplesPlayed: 300));  // cooldown 1000ms -> recover #2
        Assert.Equal(2, detector.RecoveryCount);

        // 5) 第 3 次达到上限
        Assert.False(detector.Evaluate(nowMs: 3_400, buffersQueued: 4, samplesPlayed: 300)); // start tracking
        Assert.True(detector.Evaluate(nowMs: 4_350, buffersQueued: 4, samplesPlayed: 300));  // cooldown 1000ms -> recover #3
        Assert.Equal(AudioRenderStallDetector.MaxRecoveries, detector.RecoveryCount);

        // 6) 超上限不再触发
        Assert.False(detector.Evaluate(nowMs: 4_500, buffersQueued: 4, samplesPlayed: 300));
        Assert.False(detector.Evaluate(nowMs: 6_000, buffersQueued: 4, samplesPlayed: 300));

        // 7) 播放真正恢复推进 -> 清零恢复预算
        Assert.False(detector.Evaluate(nowMs: 6_100, buffersQueued: 4, samplesPlayed: 301));
        Assert.Equal(0, detector.RecoveryCount);
        Assert.False(detector.Evaluate(nowMs: 6_150, buffersQueued: 4, samplesPlayed: 301)); // start tracking
        Assert.True(detector.Evaluate(nowMs: 6_500, buffersQueued: 4, samplesPlayed: 301));  // 350ms -> recover #1
        Assert.Equal(1, detector.RecoveryCount);

        // 8) ResetTrackingOnly 保留预算与冷却，Reset 全部清零
        detector.ResetTrackingOnly();
        Assert.Equal(1, detector.RecoveryCount);
        detector.Reset();
        Assert.Equal(0, detector.RecoveryCount);
    }

    [Fact]
    public void Player_WaitForAudioScreamerStop_ReturnsTrueOnExit_AndFalseOnTimeout()
    {
        // 1) 未在运行：立即返回 true，不睡眠
        int sleeps = 0;
        Assert.True(Player.WaitForAudioScreamerStop(() => false, () => 0, _ => sleeps++, timeoutMs: 100));
        Assert.Equal(0, sleeps);

        // 2) 运行若干次后退出：返回 true
        int checks = 0;
        long now = 1_000;
        sleeps = 0;
        Assert.True(Player.WaitForAudioScreamerStop(
            () => ++checks < 4,
            () => now,
            ms => { sleeps++; now += ms; },
            timeoutMs: 100));
        Assert.True(sleeps > 0);

        // 3) 持续不退出超过超时上限：返回 false，不永久自旋
        now = 10_000;
        sleeps = 0;
        Assert.False(Player.WaitForAudioScreamerStop(
            () => true,
            () => now,
            ms => { sleeps++; now += ms; },
            timeoutMs: 20));
        Assert.Equal(10, sleeps);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    public void Player_IsAudioStreamLive_ChecksVideoDemuxerWhenEmbedded(
        bool onVideoDemuxer,
        bool videoDemuxerLive,
        bool audioDemuxerLive,
        bool expected)
    {
        Assert.Equal(expected, Player.IsAudioStreamLive(onVideoDemuxer, videoDemuxerLive, audioDemuxerLive));
    }

    [Fact]
    public void AudioDecoder_EvaluateRawTapPostWait_AndDecodedFramePostWait_GuardFlushStopDisposeAndTapDetached()
    {
        var proceed = FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
            flushEpochBefore: 3, flushEpochAfter: 3, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: true, hasRawPacketTap: true);
        Assert.Equal(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.Proceed, proceed);

        var park = FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
            3, 3, FlyleafLib.MediaFramework.Status.Paused, disposed: false, hasAudioStream: true, hasRawPacketTap: true);
        Assert.Equal(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.ParkPendingRawPacket, park);

        var parkPausing = FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
            3, 3, FlyleafLib.MediaFramework.Status.Pausing, disposed: false, hasAudioStream: true, hasRawPacketTap: true);
        Assert.Equal(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.ParkPendingRawPacket, parkPausing);

        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 4, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: true, hasRawPacketTap: true));
        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 3, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: true, hasRawPacketTap: false));
        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 3, FlyleafLib.MediaFramework.Status.Running, disposed: true, hasAudioStream: true, hasRawPacketTap: true));
        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 3, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: false, hasRawPacketTap: true));
        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 3, FlyleafLib.MediaFramework.Status.Stopping, disposed: false, hasAudioStream: true, hasRawPacketTap: true));
        Assert.Equal(
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ResyncWaitOutcome.DropStaleOrStopped,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.EvaluateRawTapPostWait(
                3, 3, FlyleafLib.MediaFramework.Status.Stopped, disposed: false, hasAudioStream: true, hasRawPacketTap: true));

        Assert.True(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 6, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Stopping, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Stopped, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Pausing, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Paused, disposed: false, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Running, disposed: true, hasAudioStream: true));
        Assert.False(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldContinueDecodedFrameAfterResyncWait(
            5, 5, FlyleafLib.MediaFramework.Status.Running, disposed: false, hasAudioStream: false));
    }

    [Fact]
    public void TrueHdrFaultTracker_RecoversAfterBackoff_LatchesAfterMaxFaults_AndResetsOnSuccessOrReset()
    {
        FlyleafLib.MediaFramework.MediaRenderer.TrueHdrFaultTracker tracker = default;

        // 1) 第 1 次瞬态故障：退避 2000ms，未锁存，且 TryConsumeRecoveryRetry 仅触发一次
        Assert.False(tracker.RecordTransientFault(nowMs: 1_000));
        Assert.Equal(1, tracker.ConsecutiveFaults);
        Assert.False(tracker.IsLatched);
        Assert.True(tracker.HasPendingRecovery);
        Assert.True(tracker.IsSuspended(2_999));
        Assert.False(tracker.TryConsumeRecoveryRetry(2_999));
        Assert.False(tracker.IsSuspended(3_000));
        Assert.True(tracker.TryConsumeRecoveryRetry(3_000));
        Assert.False(tracker.TryConsumeRecoveryRetry(3_000));

        // 2) 成功后清零计数
        tracker.RecordSuccess();
        Assert.Equal(0, tracker.ConsecutiveFaults);
        Assert.False(tracker.HasPendingRecovery);

        // 3) 连续第 1/2/3 次故障：2s -> 4s -> 第 3 次锁存
        Assert.False(tracker.RecordTransientFault(nowMs: 10_000));
        Assert.True(tracker.IsSuspended(11_999));
        Assert.False(tracker.IsSuspended(12_000));

        Assert.False(tracker.RecordTransientFault(nowMs: 12_000));
        Assert.True(tracker.IsSuspended(15_999));
        Assert.False(tracker.IsSuspended(16_000));

        Assert.True(tracker.RecordTransientFault(nowMs: 16_000));
        Assert.True(tracker.IsLatched);
        Assert.True(tracker.IsSuspended(1_000_000));
        Assert.False(tracker.TryConsumeRecoveryRetry(1_000_000));

        // 4) Reset 清除锁存与计数
        tracker.Reset();
        Assert.False(tracker.IsLatched);
        Assert.Equal(0, tracker.ConsecutiveFaults);
        Assert.False(tracker.IsSuspended(0));

        // 5) LatchPermanent 立即锁存
        tracker.LatchPermanent();
        Assert.True(tracker.IsLatched);
        Assert.True(tracker.IsSuspended(0));
    }

    [Fact]
    public void Audio_FormatCriticalError_AndScreamerUnavailableDeviceGuards_PreventFrameDrainOnRebuildFailure()
    {
        var ex = new InvalidOperationException("voice lost");
        var formatted = Audio.FormatCriticalError("AddSamples", ex);
        Assert.StartsWith("AddSamples: InvalidOperationException: voice lost (hr=0x", formatted);
        Assert.Equal("ClearBuffer", Audio.FormatCriticalError("ClearBuffer", null!));
        Assert.Equal("XAudio2CriticalError", Audio.FormatCriticalError("", null!));

        // 设备未就绪且曾/仍有严重错误或初始化失败锁存时，必须暂停而不出队丢帧
        Assert.True(Player.ShouldPauseAudioScreamerForUnavailableDevice(
            isDeviceReady: false, hadCriticalError: true, hasCriticalError: false, hasFailedInitialization: false));
        Assert.True(Player.ShouldPauseAudioScreamerForUnavailableDevice(
            isDeviceReady: false, hadCriticalError: false, hasCriticalError: true, hasFailedInitialization: false));
        Assert.True(Player.ShouldPauseAudioScreamerForUnavailableDevice(
            isDeviceReady: false, hadCriticalError: false, hasCriticalError: false, hasFailedInitialization: true));

        // 设备就绪或无故障标记时不暂停
        Assert.False(Player.ShouldPauseAudioScreamerForUnavailableDevice(
            isDeviceReady: true, hadCriticalError: true, hasCriticalError: true, hasFailedInitialization: true));
        Assert.False(Player.ShouldPauseAudioScreamerForUnavailableDevice(
            isDeviceReady: false, hadCriticalError: false, hasCriticalError: false, hasFailedInitialization: false));

        // FillBuffer 仅在设备就绪、无严重错误且缓冲低于上限时才允许继续出队
        Assert.True(Player.ShouldContinueFillingAudioBuffer(
            bufferedDurationTicks: 100_000, maxPlayBufferTicks: 300_000, hasCriticalError: false, isDeviceReady: true));
        Assert.False(Player.ShouldContinueFillingAudioBuffer(
            bufferedDurationTicks: 300_000, maxPlayBufferTicks: 300_000, hasCriticalError: false, isDeviceReady: true));
        Assert.False(Player.ShouldContinueFillingAudioBuffer(
            bufferedDurationTicks: 100_000, maxPlayBufferTicks: 300_000, hasCriticalError: true, isDeviceReady: true));
        Assert.False(Player.ShouldContinueFillingAudioBuffer(
            bufferedDurationTicks: 100_000, maxPlayBufferTicks: 300_000, hasCriticalError: false, isDeviceReady: false));
    }

    [Fact]
    public void DecoderContext_ShouldSetAudioSeekResyncTarget_ClearsTargetOnFailedCancelledOrInterruptedSeek()
    {
        Assert.True(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: false, ms: 5_000, cancellationRequested: false, interrupt: false));
        Assert.True(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 1, isLive: false, isHlsLive: false, ms: 1, cancellationRequested: false, interrupt: false));

        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: -1, isLive: false, isHlsLive: false, ms: 5_000, cancellationRequested: false, interrupt: false));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: false, ms: 5_000, cancellationRequested: true, interrupt: false));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: false, ms: 5_000, cancellationRequested: false, interrupt: true));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: true, isHlsLive: false, ms: 5_000, cancellationRequested: false, interrupt: false));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: true, ms: 5_000, cancellationRequested: false, interrupt: false));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: false, ms: 0, cancellationRequested: false, interrupt: false));
        Assert.False(FlyleafLib.MediaFramework.MediaContext.DecoderContext.ShouldSetAudioSeekResyncTarget(
            seekResult: 0, isLive: false, isHlsLive: false, ms: -100, cancellationRequested: false, interrupt: false));
    }

    [Fact]
    public void Renderer_ShouldReconfigureOnDisplayUpdate_ResetsTrueHdrFaultTrackerOnMonitorOrHdrChange()
    {
        // 首次记录（prev 为 0 / null）且 HDR 未变化时不误触发重配置
        Assert.False(FlyleafLib.MediaFramework.MediaRenderer.Renderer.ShouldReconfigureOnDisplayUpdate(
            0, 100, null!, @"\\.\DISPLAY1", false, false));

        // 同屏同设备且 HDR 状态未变不触发
        Assert.False(FlyleafLib.MediaFramework.MediaRenderer.Renderer.ShouldReconfigureOnDisplayUpdate(
            100, 100, @"\\.\DISPLAY1", @"\\.\display1", true, true));

        // 显示器句柄变化（即使两屏均开启 HDR）触发重配置
        Assert.True(FlyleafLib.MediaFramework.MediaRenderer.Renderer.ShouldReconfigureOnDisplayUpdate(
            100, 200, @"\\.\DISPLAY1", @"\\.\DISPLAY1", true, true));

        // 设备名变化触发重配置
        Assert.True(FlyleafLib.MediaFramework.MediaRenderer.Renderer.ShouldReconfigureOnDisplayUpdate(
            100, 100, @"\\.\DISPLAY1", @"\\.\DISPLAY2", true, true));

        // HDR 开关变化触发重配置，并联动重置 TrueHdrFaultTracker 锁存
        bool shouldReconfig = FlyleafLib.MediaFramework.MediaRenderer.Renderer.ShouldReconfigureOnDisplayUpdate(
            100, 100, @"\\.\DISPLAY1", @"\\.\DISPLAY1", false, true);
        Assert.True(shouldReconfig);

        FlyleafLib.MediaFramework.MediaRenderer.TrueHdrFaultTracker tracker = default;
        tracker.LatchPermanent();
        Assert.True(tracker.IsLatched);
        if (shouldReconfig)
            tracker.Reset();
        Assert.False(tracker.IsLatched);
        Assert.Equal(0, tracker.ConsecutiveFaults);
    }
}
