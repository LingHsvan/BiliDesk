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
}
