using System;
using System.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services.Playback;
using Flyleaf.FFmpeg;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaRenderer;
using FlyleafLib.MediaPlayer;
using Xunit;

namespace BiliDesk.Tests;

public sealed class VideoQualityHotSwitchTests
{
    [Fact]
    public void QualityMenuPolicy_ResolveSelectionAction_HandlesSameAndDifferentTargets()
    {
        Assert.Equal(
            QualityMenuPolicy.QualitySelectionAction.NoOp,
            QualityMenuPolicy.ResolveSelectionAction(selectedQn: 80, currentQn: 80, switchingQuality: false));
        Assert.Equal(
            QualityMenuPolicy.QualitySelectionAction.CancelPendingSwitch,
            QualityMenuPolicy.ResolveSelectionAction(selectedQn: 80, currentQn: 80, switchingQuality: true));
        Assert.Equal(
            QualityMenuPolicy.QualitySelectionAction.StartNewSwitch,
            QualityMenuPolicy.ResolveSelectionAction(selectedQn: 120, currentQn: 80, switchingQuality: false));
        Assert.Equal(
            QualityMenuPolicy.QualitySelectionAction.StartNewSwitch,
            QualityMenuPolicy.ResolveSelectionAction(selectedQn: 64, currentQn: 80, switchingQuality: true));
    }

    [Fact]
    public void QualityMenuPolicy_EvaluateHotSwitchCompletion_CoversAllOutcomesAndPreemption()
    {
        // 正常提交成功
        var ok = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Succeeded,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 1,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: false);
        Assert.True(ok.ShouldSyncCommittedQuality);
        Assert.True(ok.ShouldRefreshUiNow);
        Assert.True(ok.ShouldShowSwitchedToast);
        Assert.False(ok.ShouldShowFailedToast);
        Assert.True(ok.ShouldReturnImmediately);

        // 抢占刚发生但底层已提交成功: 仍同步已提交清晰度，避免 UI 与实际画质永久失配
        var committedWhilePreempted = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Succeeded,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 3,
            lastCommittedSeq: 1,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: true);
        Assert.True(committedWhilePreempted.ShouldSyncCommittedQuality);
        Assert.False(committedWhilePreempted.ShouldRefreshUiNow);
        Assert.False(committedWhilePreempted.ShouldShowSwitchedToast);
        Assert.True(committedWhilePreempted.ShouldReturnImmediately);

        // 已被更新提交超越的旧序号丢弃
        var staleSucceeded = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Succeeded,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: 3,
            lastCommittedSeq: 2,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: false);
        Assert.False(staleSucceeded.ShouldSyncCommittedQuality);
        Assert.False(staleSucceeded.ShouldRefreshUiNow);
        Assert.True(staleSucceeded.ShouldReturnImmediately);

        // 跨上下文直接丢弃
        var diffCtx = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Succeeded,
            isSamePlaybackContext: false,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 0,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: false);
        Assert.False(diffCtx.ShouldSyncCommittedQuality);
        Assert.True(diffCtx.ShouldReturnImmediately);

        // 取消静默退出
        var cancelled = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Cancelled,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 1,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: false);
        Assert.False(cancelled.ShouldSyncCommittedQuality);
        Assert.False(cancelled.ShouldShowSwitchedToast);
        Assert.False(cancelled.ShouldShowFailedToast);
        Assert.True(cancelled.ShouldReturnImmediately);

        // 网络失败保持原流不回退重建，提示失败并恢复菜单
        var failed = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Failed,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 1,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: false);
        Assert.False(failed.ShouldSyncCommittedQuality);
        Assert.True(failed.ShouldRefreshUiNow);
        Assert.False(failed.ShouldShowSwitchedToast);
        Assert.True(failed.ShouldShowFailedToast);
        Assert.True(failed.ShouldReturnImmediately);

        // 失败但已被新切换抢占时静默
        var failedPreempted = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Failed,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 3,
            lastCommittedSeq: 1,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: true);
        Assert.False(failedPreempted.ShouldRefreshUiNow);
        Assert.False(failedPreempted.ShouldShowFailedToast);
        Assert.True(failedPreempted.ShouldReturnImmediately);

        // Ineligible 且未被抢占: 交由调用方回退停流重建
        var ineligible = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Ineligible,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 1,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: false);
        Assert.False(ineligible.ShouldSyncCommittedQuality);
        Assert.False(ineligible.ShouldReturnImmediately);

        // Ineligible 但已被抢占: 直接退出不触发陈旧重建
        var ineligiblePreempted = QualityMenuPolicy.EvaluateHotSwitchCompletion(
            VideoHotSwitchOutcome.Ineligible,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 3,
            lastCommittedSeq: 1,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: true);
        Assert.True(ineligiblePreempted.ShouldReturnImmediately);
    }

    [Fact]
    public void QualityMenuPolicy_ShouldFallbackToFullRebuild_OnlyForIneligible()
    {
        Assert.True(QualityMenuPolicy.ShouldFallbackToFullRebuild(VideoHotSwitchOutcome.Ineligible));
        Assert.False(QualityMenuPolicy.ShouldFallbackToFullRebuild(VideoHotSwitchOutcome.Succeeded));
        Assert.False(QualityMenuPolicy.ShouldFallbackToFullRebuild(VideoHotSwitchOutcome.Cancelled));
        Assert.False(QualityMenuPolicy.ShouldFallbackToFullRebuild(VideoHotSwitchOutcome.Failed));
    }

    [Fact]
    public void QualityMenuPolicy_FormatToasts_ReturnExpectedMessages()
    {
        Assert.Equal("正在为您切换至 1080P 高清…", QualityMenuPolicy.FormatSwitchingToast(" 1080P 高清 "));
        Assert.Equal("正在切换清晰度…", QualityMenuPolicy.FormatSwitchingToast("  "));

        Assert.Equal("已为您切换至 4K 超清", QualityMenuPolicy.FormatSwitchedToast(" 4K 超清 "));
        Assert.Equal("已切换清晰度", QualityMenuPolicy.FormatSwitchedToast(""));

        Assert.Equal("大会员专属清晰度", QualityMenuPolicy.FormatSwitchFailedToast("4K 超清", " 大会员专属清晰度 "));
        Assert.Equal("切换至 4K 超清 失败，请检查网络后重试", QualityMenuPolicy.FormatSwitchFailedToast("4K 超清", null));
        Assert.Equal("清晰度切换失败，请检查网络后重试", QualityMenuPolicy.FormatSwitchFailedToast("  ", ""));
    }

    [Fact]
    public void CanHotSwitchVideoStream_EnforcesVodDashVideoOpenedAndPlayableState()
    {
        var dash = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/s/v1",
            "http://127.0.0.1:8888/s/a1",
            "https://cdn.example/v1.m4s",
            "https://cdn.example/a1.m4s",
            30250,
            "ec-3");
        var progressive = PlaybackMediaSource.Progressive("https://cdn.example/muxed.mp4");
        var live = PlaybackMediaSource.Live("https://cdn.example/live.flv", 6);
        var local = PlaybackMediaSource.LocalFile(@"C:\cache\v.mp4", @"C:\cache\a.m4s");

        Assert.True(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.True(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Paused, true, "http://127.0.0.1:8888/s/v2"));

        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(true, true, dash, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, false, dash, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, null, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, progressive, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, live, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, local, Status.Playing, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Playing, false, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Stopped, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Opening, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Failed, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Ended, true, "http://127.0.0.1:8888/s/v2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchVideoStream(false, true, dash, Status.Playing, true, "   "));
    }

    [Fact]
    public void WithSwitchedVideo_PreservesAudioSourceAndMetadata()
    {
        var current = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/s/v1",
            "http://127.0.0.1:8888/s/a1",
            "https://cdn.example/v1.m4s",
            "https://cdn.example/a1.m4s",
            30250,
            "ec-3",
            48_000);

        var switched = FlyleafPlayerEngine.WithSwitchedVideo(
            current,
            "http://127.0.0.1:8888/s/v2",
            "https://cdn.example/v2.m4s");

        Assert.Equal("http://127.0.0.1:8888/s/v2", switched.VideoUrl);
        Assert.Equal("https://cdn.example/v2.m4s", switched.OriginalVideoUrl);
        Assert.Equal(current.AudioUrl, switched.AudioUrl);
        Assert.Equal(current.OriginalAudioUrl, switched.OriginalAudioUrl);
        Assert.Equal(current.AudioTrackId, switched.AudioTrackId);
        Assert.Equal(current.AudioCodecs, switched.AudioCodecs);
        Assert.Equal(current.AudioSampleRate, switched.AudioSampleRate);

        var fallbackOriginal = FlyleafPlayerEngine.WithSwitchedVideo(
            current,
            "http://127.0.0.1:8888/s/v3",
            null);
        Assert.Equal("http://127.0.0.1:8888/s/v3", fallbackOriginal.OriginalVideoUrl);
    }

    [Fact]
    public void VideoHotSwitchCoordinator_PreemptsOlderTicketAndPropagatesCancellation()
    {
        var coord = new FlyleafPlayerEngine.VideoHotSwitchCoordinator();
        var t1 = coord.BeginSwitch();
        Assert.True(coord.IsCurrent(t1.Version, t1.Token));

        var t2 = coord.BeginSwitch();
        Assert.True(t1.Token.IsCancellationRequested);
        Assert.False(coord.IsCurrent(t1.Version, t1.Token));
        Assert.True(coord.IsCurrent(t2.Version, t2.Token));
        Assert.Equal(t2.Version, coord.ActiveVersion);

        coord.Complete(t1);
        Assert.True(coord.IsCurrent(t2.Version, t2.Token));

        coord.CancelActive();
        Assert.True(t2.Token.IsCancellationRequested);
        Assert.False(coord.IsCurrent(t2.Version, t2.Token));
        coord.Complete(t2);

        using var callerCts = new CancellationTokenSource();
        var t3 = coord.BeginSwitch(callerCts.Token);
        Assert.True(coord.IsCurrent(t3.Version, t3.Token));
        callerCts.Cancel();
        Assert.True(t3.Token.IsCancellationRequested);
        Assert.False(coord.IsCurrent(t3.Version, t3.Token));
        coord.Complete(t3);
    }

    [Fact]
    public void Demuxer_ComputeStagingLeadTicks_ScalesAndClampsBySpeed()
    {
        Assert.Equal(800L * 10_000, Demuxer.ComputeStagingLeadTicks(1.0));
        Assert.Equal(1_600L * 10_000, Demuxer.ComputeStagingLeadTicks(2.0));
        Assert.Equal(2_000L * 10_000, Demuxer.ComputeStagingLeadTicks(3.0));
        Assert.Equal(600L * 10_000, Demuxer.ComputeStagingLeadTicks(0.5));
        Assert.Equal(800L * 10_000, Demuxer.ComputeStagingLeadTicks(0));
        Assert.Equal(800L * 10_000, Demuxer.ComputeStagingLeadTicks(-2));
        Assert.Equal(800L * 10_000, Demuxer.ComputeStagingLeadTicks(double.NaN));
    }

    [Fact]
    public void Demuxer_ShouldWaitForForwardKeyframe_EnforcesWindowAndSpeed()
    {
        long now = 10_000L * 10_000;

        // 切点已落后或等于当前时间: 不可等待，回退后向关键帧
        Assert.False(Demuxer.ShouldWaitForForwardKeyframe(now, now, 1.0));
        Assert.False(Demuxer.ShouldWaitForForwardKeyframe(now - 500L * 10_000, now, 1.0));

        // 1x 倍速: 前方 2s 可等，前方 5.5s 边界可等，前方 6s 过远不可等
        Assert.True(Demuxer.ShouldWaitForForwardKeyframe(now + 2_000L * 10_000, now, 1.0));
        Assert.True(Demuxer.ShouldWaitForForwardKeyframe(now + 5_500L * 10_000, now, 1.0));
        Assert.False(Demuxer.ShouldWaitForForwardKeyframe(now + 6_000L * 10_000, now, 1.0));

        // 2x 倍速: 前方 8s 媒体时间仅需等待 4s 墙钟时间 -> 可等
        Assert.True(Demuxer.ShouldWaitForForwardKeyframe(now + 8_000L * 10_000, now, 2.0));
        // 0.5x 倍速: 前方 3s 媒体时间需等待 6s 墙钟时间 -> 过远不可等
        Assert.False(Demuxer.ShouldWaitForForwardKeyframe(now + 3_000L * 10_000, now, 0.5));
    }

    [Fact]
    public void Renderer_RequiresHWFramesReallocForSwPixFmt_DetectsBitDepthChanges()
    {
        Assert.True(Renderer.RequiresHWFramesReallocForSwPixFmt(null, AVPixelFormat.YUV420P));

        var info = new Renderer.FFFramesInfo
        {
            CodecId = AVCodecID.Hevc,
            CodedWidth = 3840,
            CodedHeight = 2160,
            SwPixFmt = AVPixelFormat.YUV420P,
        };

        Assert.False(Renderer.RequiresHWFramesReallocForSwPixFmt(info, AVPixelFormat.YUV420P));
        // 同分辨率 8-bit SDR <-> 10-bit HDR/杜比视界 必须触发帧池重分配
        Assert.True(Renderer.RequiresHWFramesReallocForSwPixFmt(info, AVPixelFormat.YUV420P10LE));

        info.SwPixFmt = AVPixelFormat.NV12;
        Assert.False(Renderer.RequiresHWFramesReallocForSwPixFmt(info, AVPixelFormat.NV12));
        Assert.True(Renderer.RequiresHWFramesReallocForSwPixFmt(info, AVPixelFormat.P010le));

        info.SwPixFmt = AVPixelFormat.None;
        Assert.True(Renderer.RequiresHWFramesReallocForSwPixFmt(info, AVPixelFormat.YUV420P));
    }

    [Fact]
    public void Interrupter_RedirectTo_ForwardsInterruptAndPreventsCycles()
    {
        var config = new FlyleafLib.Config.DemuxerConfig();
        var host = new Demuxer(config, FlyleafLib.MediaType.Video, uniqueId: 1, useAVSPackets: true, synchronizeCollections: false)
        {
            allowReadInterrupts = true,
        };
        var staging1 = new Demuxer(config, FlyleafLib.MediaType.Video, uniqueId: 2, useAVSPackets: true, synchronizeCollections: false);
        var staging2 = new Demuxer(config, FlyleafLib.MediaType.Video, uniqueId: 3, useAVSPackets: true, synchronizeCollections: false);

        staging1.Interrupter.RedirectTo(host.Interrupter);
        staging2.Interrupter.RedirectTo(staging1.Interrupter);
        // 尝试反向成环以及自引用都应被忽略
        host.Interrupter.RedirectTo(staging2.Interrupter);
        host.Interrupter.RedirectTo(host.Interrupter);

        Assert.Same(host.Interrupter, staging1.Interrupter.RedirectTarget);
        Assert.Same(host.Interrupter, staging2.Interrupter.RedirectTarget);
        Assert.Null(host.Interrupter.RedirectTarget);

        // 重定向后转发至 host 的取消与中断状态（不依赖 Flyleaf Engine/Logger 静态初始化）
        using var hostCts = new CancellationTokenSource();
        host.Interrupter.OperationCancellation = hostCts.Token;
        host.Interrupter.ReadRequest();
        Assert.Equal(0, staging2.Interrupter.InvokeShouldInterrupt());

        hostCts.Cancel();
        Assert.Equal(1, staging2.Interrupter.InvokeShouldInterrupt());
        Assert.Equal(1, staging1.Interrupter.InvokeShouldInterrupt());

        // host 重置请求并清空取消令牌后应立即恢复非中断态
        host.Interrupter.OperationCancellation = default;
        host.Interrupter.ReadRequest();
        Assert.Equal(0, staging1.Interrupter.InvokeShouldInterrupt());
    }

    private sealed class StubExternalAudioClock(bool isActive, long positionTicks) : IExternalAudioClock
    {
        public bool IsActive { get; set; } = isActive;
        public bool IsDiscontinuous { get; set; }
        public double PlaybackRate { get; set; } = 1.0;
        public long GetPositionTicks() => positionTicks;
    }

    [Fact]
    public void Player_ResolveHotSwitchLiveClockTicks_PrefersActiveNonNegativeExternalClock()
    {
        long curTime = 12_340L * 10_000;

        // 外置时钟为空 / 非活跃 / 返回负值时均回退 curTime（负 curTime 钳制为 0）
        Assert.Equal(curTime, Player.ResolveHotSwitchLiveClockTicks(null, curTime));
        Assert.Equal(0, Player.ResolveHotSwitchLiveClockTicks(null, -500));
        Assert.Equal(curTime, Player.ResolveHotSwitchLiveClockTicks(new StubExternalAudioClock(false, 99_000L * 10_000), curTime));
        Assert.Equal(curTime, Player.ResolveHotSwitchLiveClockTicks(new StubExternalAudioClock(true, -1), curTime));
        Assert.Equal(0, Player.ResolveHotSwitchLiveClockTicks(new StubExternalAudioClock(true, -100), -500));

        // 活跃外置时钟返回 0 或正值时优先采用外置时钟位置
        Assert.Equal(0, Player.ResolveHotSwitchLiveClockTicks(new StubExternalAudioClock(true, 0), curTime));
        long extPos = 15_678L * 10_000;
        Assert.Equal(extPos, Player.ResolveHotSwitchLiveClockTicks(new StubExternalAudioClock(true, extPos), curTime));
    }
}
