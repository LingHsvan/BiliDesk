using System;
using System.IO;
using BiliDesk.Services;
using BiliDesk.Services.Playback;
using BiliDesk.Services.Playback.Audio;
using FlyleafLib.MediaPlayer;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖审查报告中的播放器契约、路径探测、徽章重置与外部时钟追帧策略回归测试。
/// </summary>
public class FlyleafPlaybackContractTests
{
    [Fact]
    public void ResolveFFmpegPath_PrefersWinX64Subdir_BeforeParentDir_AndRespectsEnvVar()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "bilidesk-ffmpeg-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var envDir = Path.Combine(tempRoot, "custom-ffmpeg");
            var ffmpegDir = Path.Combine(tempRoot, "FFmpeg");
            var winX64Dir = Path.Combine(ffmpegDir, "win-x64");

            // 1) 无任何目录 -> ":FFmpeg"
            Assert.Equal(":FFmpeg", FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 2) 空 FFmpeg / 空 FFmpeg\win-x64 均不应命中，仍返回 ":FFmpeg"
            Directory.CreateDirectory(ffmpegDir);
            Directory.CreateDirectory(winX64Dir);
            Assert.Equal(":FFmpeg", FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 3) 仅 FFmpeg 含非空 DLL（且 FFmpeg\win-x64 为空目录）-> 必须回退命中 FFmpeg
            File.WriteAllBytes(Path.Combine(ffmpegDir, "avcodec-63.dll"), [1]);
            Assert.Equal(ffmpegDir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 4) FFmpeg\win-x64 仅含 0 字节文件 -> 仍回退命中 FFmpeg
            var emptyWinX64Dll = Path.Combine(winX64Dir, "avcodec-63.dll");
            File.WriteAllBytes(emptyWinX64Dll, []);
            Assert.Equal(ffmpegDir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 5) FFmpeg\win-x64 含非空 DLL -> 优先命中 FFmpeg\win-x64
            File.WriteAllBytes(emptyWinX64Dll, [1]);
            Assert.Equal(winX64Dir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 6) 环境变量 BILIDESK_FFMPEG_PATH 指向存在目录 -> 最高优先级
            Directory.CreateDirectory(envDir);
            Assert.Equal(envDir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, envDir));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ExternalAudioSnapshotTracks_PreventAudioOutagePolicyFalseRebuild()
    {
        var (trackIds, audioTrackId) = FlyleafPlayerEngine.ResolveSnapshotAudioTracks(
            externalActive: true,
            flyleafTrackIds: Array.Empty<int>(),
            flyleafAudioEnabled: false,
            flyleafStreamIndex: -1);

        Assert.NotEmpty(trackIds);
        Assert.Equal([0], trackIds);
        Assert.Equal("0", audioTrackId);

        // 按 PlayerWindow.Engine.cs 口径：trackCount = count > 0 ? count + 1 : 0
        int engineTrackCount = trackIds.Length > 0 ? trackIds.Length + 1 : 0;
        int engineAudioTrack = int.Parse(audioTrackId);

        var policy = new AudioOutagePolicy();
        policy.NoteAoutReady();
        for (long sec = 0; sec <= 30; sec++)
        {
            var action = policy.Tick(sec * 1_000, eligible: true, engineTrackCount, engineAudioTrack, nativeVolume: 80);
            Assert.Equal(AudioOutageAction.None, action);
        }
        Assert.Equal(0, policy.Rebuilds);

        // 对照组：若 AudioTrackIds 为空（旧缺陷），3 秒后必然误触发 Rebuild
        var buggyPolicy = new AudioOutagePolicy();
        buggyPolicy.NoteAoutReady();
        AudioOutageAction triggered = AudioOutageAction.None;
        for (long sec = 0; sec <= 5; sec++)
        {
            triggered = buggyPolicy.Tick(sec * 1_000, eligible: true, trackCount: 0, audioTrack: -1, nativeVolume: 80);
            if (triggered != AudioOutageAction.None) break;
        }
        Assert.Equal(AudioOutageAction.Rebuild, triggered);
    }

    [Fact]
    public void ResolveFallbackAudioRouteBadge_NeverLeaksExternalRouteBadgeOntoRouteA()
    {
        Assert.Null(FlyleafPlayerEngine.ResolveFallbackAudioRouteBadge(
            new AudioRouteDecision(AudioRouteKind.WinRtDolbyAtmos, "Dolby Atmos (WinRT)")));
        Assert.Null(FlyleafPlayerEngine.ResolveFallbackAudioRouteBadge(
            new AudioRouteDecision(AudioRouteKind.WasapiExclusivePassthrough, "Dolby 直通 (WASAPI)")));
        Assert.Null(FlyleafPlayerEngine.ResolveFallbackAudioRouteBadge(
            new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2")));
        Assert.Equal("XAudio2 (降级)", FlyleafPlayerEngine.ResolveFallbackAudioRouteBadge(
            new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)")));
    }

    [Fact]
    public void SeekDefaultExactParameter_IsFalse_OnInterfaceAndEngine()
    {
        var ifaceSeek = typeof(IPlayerEngine).GetMethod(nameof(IPlayerEngine.Seek));
        var engineSeek = typeof(FlyleafPlayerEngine).GetMethod(nameof(FlyleafPlayerEngine.Seek));
        Assert.NotNull(ifaceSeek);
        Assert.NotNull(engineSeek);

        var ifaceExact = ifaceSeek!.GetParameters()[1];
        var engineExact = engineSeek!.GetParameters()[1];
        Assert.Equal("exact", ifaceExact.Name);
        Assert.Equal("exact", engineExact.Name);
        Assert.True(ifaceExact.HasDefaultValue);
        Assert.True(engineExact.HasDefaultValue);
        Assert.Equal(false, ifaceExact.DefaultValue);
        Assert.Equal(false, engineExact.DefaultValue);
    }

    [Theory]
    [InlineData(Status.Opening, false, false)]
    [InlineData(Status.Opening, true, false)]
    [InlineData(Status.Stopped, false, false)]
    [InlineData(Status.Stopped, true, false)]
    [InlineData(Status.Failed, true, false)]
    [InlineData(Status.Playing, false, false)]
    [InlineData(Status.Paused, false, false)]
    [InlineData(Status.Playing, true, true)]
    [InlineData(Status.Paused, true, true)]
    [InlineData(Status.Ended, true, true)]
    public void IsSeekablePlayerState_RejectsOpeningStoppedFailedAndNotCanPlay(
        Status status,
        bool canPlay,
        bool expected)
    {
        Assert.Equal(expected, FlyleafPlayerEngine.IsSeekablePlayerState(status, canPlay));
    }

    [Fact]
    public void SeekCoordinator_DoesNotSwallowBufferingCompleted_WhenSeekRejectedInNonSeekableState()
    {
        var coord = new FlyleafPlayerEngine.ExternalSeekBufferingCoordinator();
        coord.OnOpenStartSeek(hasExternalBackend: true, startMs: 0);

        // 模拟 Opening / Stopped 态触发 Seek：IsSeekablePlayerState 返回 false，不得向 coord 登记未启动的 pendingSeek
        if (FlyleafPlayerEngine.IsSeekablePlayerState(Status.Opening, canPlay: false))
            coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: false, trackPendingSeek: true, targetMs: 12_000);
        if (FlyleafPlayerEngine.IsSeekablePlayerState(Status.Stopped, canPlay: true))
            coord.OnSeekRequested(hasExternalBackend: true, isPlayerPlaying: false, trackPendingSeek: true, targetMs: 15_000);

        Assert.False(coord.HasPendingSeekStart);
        var (shouldResume, isStale) = coord.OnBufferingCompleted(success: true, isPlayerPlaying: true);
        Assert.False(isStale);
        Assert.True(shouldResume);
    }

    [Fact]
    public void CanHotSwitchExternalAudio_EnforcesVodDashVideoOpenedAndPlayableState()
    {
        var dash = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/s/v",
            "http://127.0.0.1:8888/s/a1",
            "https://cdn.example/v.m4s",
            "https://cdn.example/a1.m4s",
            30280,
            "mp4a.40.2");
        var progressive = PlaybackMediaSource.Progressive("https://cdn.example/muxed.mp4");
        var live = PlaybackMediaSource.Live("https://cdn.example/live.flv", 6);
        var local = PlaybackMediaSource.LocalFile(@"C:\cache\v.mp4", @"C:\cache\a.m4s");

        Assert.True(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.True(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Paused, true, "http://127.0.0.1:8888/s/a2"));

        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(true, true, dash, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, false, dash, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, null, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, progressive, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, live, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, local, Status.Playing, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Playing, false, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Stopped, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Opening, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Failed, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Ended, true, "http://127.0.0.1:8888/s/a2"));
        Assert.False(FlyleafPlayerEngine.CanHotSwitchExternalAudio(false, true, dash, Status.Playing, true, "   "));
    }

    [Fact]
    public void WithSwitchedAudio_PreservesVideoSourceAndReplacesAudioMetadata()
    {
        var current = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/s/v",
            "http://127.0.0.1:8888/s/a1",
            "https://cdn.example/v.m4s",
            "https://cdn.example/a1.m4s",
            30280,
            "mp4a.40.2",
            44_100);

        var switched = FlyleafPlayerEngine.WithSwitchedAudio(
            current,
            "http://127.0.0.1:8888/s/a2",
            "https://cdn.example/a2.m4s",
            30250,
            "ec-3",
            48_000);

        Assert.Equal(current.VideoUrl, switched.VideoUrl);
        Assert.Equal(current.OriginalVideoUrl, switched.OriginalVideoUrl);
        Assert.Equal("http://127.0.0.1:8888/s/a2", switched.AudioUrl);
        Assert.Equal("https://cdn.example/a2.m4s", switched.OriginalAudioUrl);
        Assert.Equal(30250, switched.AudioTrackId);
        Assert.Equal("ec-3", switched.AudioCodecs);
        Assert.Equal(48_000, switched.AudioSampleRate);

        var fallbackOriginal = FlyleafPlayerEngine.WithSwitchedAudio(
            current,
            "http://127.0.0.1:8888/s/a3",
            null,
            30251,
            "fLaC",
            0);
        Assert.Equal("http://127.0.0.1:8888/s/a3", fallbackOriginal.OriginalAudioUrl);
        Assert.Equal(0, fallbackOriginal.AudioSampleRate);
    }

    [Fact]
    public void ResolveAudioRouteState_UpdatesRouteAndBadgeAcrossRoutesAndFallback()
    {
        var c = FlyleafPlayerEngine.ResolveAudioRouteState(
            AudioRouteKind.WasapiExclusivePassthrough,
            new AudioRouteDecision(AudioRouteKind.WasapiExclusivePassthrough, "Dolby 直通 (WASAPI)"));
        Assert.Equal(("Dolby Passthrough (WASAPI)", "Dolby 直通 (WASAPI)"), c);

        var b = FlyleafPlayerEngine.ResolveAudioRouteState(
            AudioRouteKind.WinRtDolbyAtmos,
            new AudioRouteDecision(AudioRouteKind.WinRtDolbyAtmos, "Dolby Atmos (WinRT)"));
        Assert.Equal(("Dolby Atmos (WinRT)", "Dolby Atmos (WinRT)"), b);

        var aNormal = FlyleafPlayerEngine.ResolveAudioRouteState(
            AudioRouteKind.NativeXAudio2,
            new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2"));
        Assert.Equal(("XAudio2", (string?)null), aNormal);

        var aFallback = FlyleafPlayerEngine.ResolveAudioRouteState(
            AudioRouteKind.NativeXAudio2,
            new AudioRouteDecision(AudioRouteKind.NativeXAudio2, "XAudio2 (降级)", "WinRT 启动失败"));
        Assert.Equal(("XAudio2", "XAudio2 (降级)"), aFallback);

        var aLeakGuard = FlyleafPlayerEngine.ResolveAudioRouteState(
            AudioRouteKind.NativeXAudio2,
            new AudioRouteDecision(AudioRouteKind.WinRtDolbyAtmos, "Dolby Atmos (WinRT)"));
        Assert.Equal(("XAudio2", (string?)null), aLeakGuard);
    }

    [Theory]
    [InlineData(-51, true, false)]
    [InlineData(-2000, true, false)]
    [InlineData(-15000, true, false)]
    [InlineData(-51, false, true)]
    [InlineData(-2000, false, true)]
    [InlineData(-50, false, false)]
    [InlineData(-10, true, false)]
    public void ScreamerVASD_ShouldRebufferOnLateVideo_DisablesRebufferLoopForExternalClock(
        int vDistanceMs,
        bool isExternalClockActive,
        bool expectedRebuffer)
    {
        Assert.Equal(expectedRebuffer, Player.ShouldRebufferOnLateVideo(vDistanceMs, isExternalClockActive));
    }

    [Theory]
    [InlineData(Status.Playing, false, false, true, true, true, true)]
    [InlineData(Status.Playing, false, true, true, true, true, false)]
    [InlineData(Status.Playing, true, false, true, true, true, false)]
    [InlineData(Status.Paused, false, false, true, true, true, false)]
    [InlineData(Status.Playing, false, false, false, true, true, false)]
    [InlineData(Status.Playing, false, false, true, false, true, false)]
    [InlineData(Status.Playing, false, false, true, true, false, false)]
    public void Player_ShouldStartAudioScreamerAfterOpen_MatchesRouteARecoveryContract(
        Status status,
        bool requiresBuffering,
        bool externalAudioActive,
        bool audioOpened,
        bool audioEnabled,
        bool videoOpened,
        bool expected)
    {
        Assert.Equal(
            expected,
            Player.ShouldStartAudioScreamerAfterOpen(
                status,
                requiresBuffering,
                externalAudioActive,
                audioOpened,
                audioEnabled,
                videoOpened));
    }

    [Fact]
    public void ScreamerVASD_AudioGapRebufferGuard_CapsResyncAttemptsAndSuppressesLoops()
    {
        Player.AudioGapRebufferGuard guard = default;
        long t = 0;

        Assert.Equal(Player.AudioGapAction.RebufferWithResync, guard.EvaluateLargeGap(t));
        Assert.Equal(1, guard.Attempts);

        // 冷却期内禁止重复触发 requiresBuffering（杜绝 50ms 无声快放循环）
        Assert.Equal(Player.AudioGapAction.SuppressAudio, guard.EvaluateLargeGap(t + 50L * 10_000));
        Assert.Equal(1, guard.Attempts);

        // 冷却结束后允许第 2 次 resync，随后永久抑制直至 Reset
        t += Player.AudioGapRebufferGuard.CooldownTicks;
        Assert.Equal(Player.AudioGapAction.RebufferWithResync, guard.EvaluateLargeGap(t));
        Assert.Equal(2, guard.Attempts);

        t += Player.AudioGapRebufferGuard.CooldownTicks;
        Assert.Equal(Player.AudioGapAction.SuppressAudio, guard.EvaluateLargeGap(t));
        Assert.Equal(2, guard.Attempts);

        guard.Reset();
        Assert.Equal(0, guard.Attempts);
        Assert.Equal(Player.AudioGapAction.RebufferWithResync, guard.EvaluateLargeGap(t));
    }

    [Theory]
    [InlineData(-80, false, 50, false)]
    [InlineData(-500, false, 499, false)]
    [InlineData(-2000, false, 50, true)]
    [InlineData(-80, false, 500, true)]
    [InlineData(-80, true, 1000, false)]
    [InlineData(-50, false, 1000, false)]
    public void ScreamerVASD_ShouldRebufferOnLateVideoAfterBuffer_PreventsRapidRebufferLoop(
        int vDistanceMs,
        bool isExternalClockActive,
        long msSinceLastBuffer,
        bool expected)
    {
        Assert.Equal(
            expected,
            Player.ShouldRebufferOnLateVideoAfterBuffer(vDistanceMs, isExternalClockActive, msSinceLastBuffer));
    }

    [Fact]
    public void ScreamerVASD_ShouldRebufferOnClockTransition_TransitionsInPlaceWhenVideoFrameExists()
    {
        Assert.False(Player.ShouldRebufferOnClockTransition(hasVideoFrame: true));
        Assert.True(Player.ShouldRebufferOnClockTransition(hasVideoFrame: false));
    }

    [Fact]
    public void ExternalAudioSnapshotTracks_DisabledTrackReportsNo()
    {
        var (trackIds, audioTrackId) = FlyleafPlayerEngine.ResolveSnapshotAudioTracks(
            externalActive: true,
            flyleafTrackIds: Array.Empty<int>(),
            flyleafAudioEnabled: false,
            flyleafStreamIndex: -1,
            externalTrackDisabled: true);

        Assert.Equal([0], trackIds);
        Assert.Equal("no", audioTrackId);
    }

    [Fact]
    public void RouteGateLifecycle_StopTimeout_DefersCleanupUntilHolderReleases()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        Assert.True(lifecycle.WaitForGate(0));

        int stopCalls = 0;
        int drainCalls = 0;
        bool entered = lifecycle.StopWithGate(
            stopVersion: 3,
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => false,
            readCurrentLoadVersion: () => 3,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => { },
            drainRetiredCts: () => drainCalls++,
            log: _ => { });

        Assert.False(entered);
        Assert.Equal(0, stopCalls);
        Assert.Equal(0, drainCalls);

        lifecycle.ReleaseGateAndFinalize(
            isDisposed: () => false,
            readCurrentLoadVersion: () => 3,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => { },
            drainRetiredCts: () => drainCalls++);

        Assert.Equal(1, stopCalls);
        Assert.Equal(1, drainCalls);
    }

    [Fact]
    public void RouteGateLifecycle_StopTimeout_DoesNotStopNewerLoadVersion()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        Assert.True(lifecycle.WaitForGate(0));

        int stopCalls = 0;
        bool entered = lifecycle.StopWithGate(
            stopVersion: 3,
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => false,
            readCurrentLoadVersion: () => 4,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => { },
            drainRetiredCts: () => { },
            log: _ => { });
        Assert.False(entered);

        // 模拟 Stop 超时后又发起了新的 Load（version 升为 4）
        lifecycle.ReleaseGateAndFinalize(
            isDisposed: () => false,
            readCurrentLoadVersion: () => 4,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => { },
            drainRetiredCts: () => { });

        Assert.Equal(0, stopCalls);
    }

    [Fact]
    public void RouteGateLifecycle_DisposeTimeout_DefersFinalCleanupAndRunsExactlyOnce()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        Assert.True(lifecycle.WaitForGate(0));
        Assert.True(lifecycle.TryRequestDispose());
        Assert.False(lifecycle.TryRequestDispose());

        int disposeCalls = 0;
        int drainCalls = 0;
        bool entered = lifecycle.DisposeWithGate(
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => true,
            readCurrentLoadVersion: () => 5,
            stopCleanup: () => { },
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { });

        Assert.False(entered);
        Assert.True(lifecycle.IsDisposePending);
        Assert.False(lifecycle.IsFinalCleanupCompleted);
        Assert.Equal(0, disposeCalls);
        Assert.Equal(0, drainCalls);

        lifecycle.ReleaseGateAndFinalize(
            isDisposed: () => true,
            readCurrentLoadVersion: () => 5,
            stopCleanup: () => { },
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++);

        Assert.False(lifecycle.IsDisposePending);
        Assert.True(lifecycle.IsFinalCleanupCompleted);
        Assert.Equal(1, disposeCalls);
        Assert.Equal(1, drainCalls);

        // 再次进入 DisposeWithGate 必须严格幂等
        Assert.True(lifecycle.DisposeWithGate(
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => true,
            readCurrentLoadVersion: () => 5,
            stopCleanup: () => { },
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { }));
        Assert.Equal(1, disposeCalls);
        Assert.Equal(1, drainCalls);
    }

    [Fact]
    public void RouteGateLifecycle_DisposeWinsOverPendingStop()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        Assert.True(lifecycle.WaitForGate(0));

        int stopCalls = 0;
        int disposeCalls = 0;
        int drainCalls = 0;

        Assert.False(lifecycle.StopWithGate(
            stopVersion: 2,
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => false,
            readCurrentLoadVersion: () => 3,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { }));

        Assert.False(lifecycle.DisposeWithGate(
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => true,
            readCurrentLoadVersion: () => 3,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { }));

        lifecycle.ReleaseGateAndFinalize(
            isDisposed: () => true,
            readCurrentLoadVersion: () => 3,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++);

        Assert.Equal(0, stopCalls);
        Assert.Equal(1, disposeCalls);
        Assert.Equal(1, drainCalls);
    }

    [Fact]
    public void RouteGateLifecycle_StopWithGate_RunsRealDisposeCleanupWhenDisposeTimesOutDuringStop()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        int disposed = 0;
        int stopCalls = 0;
        int disposeCalls = 0;
        int drainCalls = 0;

        Assert.True(lifecycle.StopWithGate(
            stopVersion: 7,
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => Volatile.Read(ref disposed) != 0,
            readCurrentLoadVersion: () => 8,
            stopCleanup: () =>
            {
                stopCalls++;
                // 模拟 Stop 持锁期间并发触发 Dispose 并因等锁超时置位 _disposePending
                Volatile.Write(ref disposed, 1);
                Assert.True(lifecycle.TryRequestDispose());
                bool disposeEntered = lifecycle.DisposeWithGate(
                    timeout: TimeSpan.FromMilliseconds(20),
                    isDisposed: () => true,
                    readCurrentLoadVersion: () => 8,
                    stopCleanup: () => stopCalls++,
                    disposeCleanup: () => disposeCalls++,
                    drainRetiredCts: () => drainCalls++,
                    log: _ => { });
                Assert.False(disposeEntered);
                Assert.True(lifecycle.IsDisposePending);
            },
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { }));

        Assert.Equal(1, stopCalls);
        Assert.Equal(1, disposeCalls);
        Assert.Equal(1, drainCalls);
        Assert.False(lifecycle.IsDisposePending);
        Assert.True(lifecycle.IsFinalCleanupCompleted);

        // 再次调用 DisposeWithGate 必须严格幂等，不再重复执行 disposeCleanup
        Assert.True(lifecycle.DisposeWithGate(
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => true,
            readCurrentLoadVersion: () => 8,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => disposeCalls++,
            drainRetiredCts: () => drainCalls++,
            log: _ => { }));
        Assert.Equal(1, disposeCalls);
        Assert.Equal(1, drainCalls);
    }

    [Fact]
    public void RouteGateLifecycle_StopWithGate_TimeoutDekkerRecheck_CompletesStopImmediatelyWhenGateReleased()
    {
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        Assert.True(lifecycle.WaitForGate(0));

        int stopCalls = 0;
        int drainCalls = 0;
        bool completed = lifecycle.StopWithGate(
            stopVersion: 9,
            timeout: TimeSpan.FromMilliseconds(20),
            isDisposed: () => false,
            readCurrentLoadVersion: () => 9,
            stopCleanup: () => stopCalls++,
            disposeCleanup: () => { },
            drainRetiredCts: () => drainCalls++,
            log: _ => { },
            afterPendingStopMarked: () =>
            {
                // 模拟持锁方恰好在超时返回与写入 _stopPendingVersion 之间完成退出释放锁
                lifecycle.ReleaseGateAndFinalize(
                    isDisposed: () => false,
                    readCurrentLoadVersion: () => 8,
                    stopCleanup: () => stopCalls++,
                    disposeCleanup: () => { },
                    drainRetiredCts: () => { });
            });

        Assert.True(completed);
        Assert.Equal(1, stopCalls);
        Assert.Equal(1, drainCalls);
    }

    [Theory]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, true, -1, nameof(FlyleafPlayerEngine.SetAudioTrackAction.MuteExternal))]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, true, 0, nameof(FlyleafPlayerEngine.SetAudioTrackAction.UnmuteExternal))]
    [InlineData(AudioRouteKind.WinRtDolbyAtmos, true, 1, nameof(FlyleafPlayerEngine.SetAudioTrackAction.Reject))]
    [InlineData(AudioRouteKind.WasapiExclusivePassthrough, true, -1, nameof(FlyleafPlayerEngine.SetAudioTrackAction.TeardownPassthroughAndDisableAudio))]
    [InlineData(AudioRouteKind.WasapiExclusivePassthrough, true, 0, nameof(FlyleafPlayerEngine.SetAudioTrackAction.Reject))]
    [InlineData(AudioRouteKind.NativeXAudio2, false, -1, nameof(FlyleafPlayerEngine.SetAudioTrackAction.NativeSelect))]
    [InlineData(AudioRouteKind.NativeXAudio2, false, 0, nameof(FlyleafPlayerEngine.SetAudioTrackAction.NativeSelect))]
    [InlineData(AudioRouteKind.NativeXAudio2, false, 2, nameof(FlyleafPlayerEngine.SetAudioTrackAction.NativeSelect))]
    public void ResolveSetAudioTrackAction_MatchesRouteABCContracts(
        AudioRouteKind routeKind,
        bool externalActive,
        int trackId,
        string expectedAction)
    {
        Assert.Equal(expectedAction, FlyleafPlayerEngine.ResolveSetAudioTrackAction(routeKind, externalActive, trackId).ToString());
    }

    [Fact]
    public void FormatEngineInitFailureMessage_ReturnsActionableFFmpegMessage_ForFFmpegErrors()
    {
        var direct = new Exception("Loading FFmpeg libraries ':FFmpeg' failed");
        Assert.Equal(
            FlyleafBootstrap.FFmpegMissingErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(direct, null));

        var wrapped = new InvalidOperationException(
            "Flyleaf 引擎初始化失败：初始化中断",
            new FileNotFoundException("Loading FFmpeg libraries 'C:\\app\\FFmpeg\\win-x64' failed: missing avcodec*.dll"));
        Assert.Equal(
            FlyleafBootstrap.FFmpegMissingErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(wrapped, null));

        Assert.Equal(
            FlyleafBootstrap.FFmpegMissingErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(null, direct));

        var aggregate = new AggregateException(
            new InvalidOperationException("其它错误"),
            new Exception("loading ffmpeg libraries 'FFmpeg' failed"));
        Assert.Equal(
            FlyleafBootstrap.FFmpegMissingErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(aggregate, null));
    }

    [Fact]
    public void FormatEngineInitFailureMessage_ReturnsConciseReason_ForGeneralException()
    {
        var plain = new InvalidOperationException("DirectX 设备创建失败");
        Assert.Equal(
            "播放器初始化失败：DirectX 设备创建失败",
            FlyleafBootstrap.FormatEngineInitFailureMessage(plain, null));

        var prefixed = new InvalidOperationException("Flyleaf 引擎初始化失败：SwapChain 初始化失败");
        Assert.Equal(
            "播放器初始化失败：SwapChain 初始化失败",
            FlyleafBootstrap.FormatEngineInitFailureMessage(prefixed, null));

        var multiline = new InvalidOperationException("  第一行原因  \r\n第二行堆栈信息");
        Assert.Equal(
            "播放器初始化失败：第一行原因",
            FlyleafBootstrap.FormatEngineInitFailureMessage(multiline, null));

        var blankOuter = new InvalidOperationException("   ", new Exception("内层根因"));
        Assert.Equal(
            "播放器初始化失败：内层根因",
            FlyleafBootstrap.FormatEngineInitFailureMessage(blankOuter, null));

        var overlyLong = new InvalidOperationException(new string('A', 240));
        var formattedLong = FlyleafBootstrap.FormatEngineInitFailureMessage(overlyLong, null);
        Assert.Equal($"播放器初始化失败：{new string('A', 200)}…", formattedLong);
    }

    [Fact]
    public void FormatEngineInitFailureMessage_ReturnsDefaultMessage_ForNullException()
    {
        Assert.Equal(
            FlyleafBootstrap.DefaultEngineInitErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(null, null));
        Assert.Equal(
            FlyleafBootstrap.DefaultEngineInitErrorMessage,
            FlyleafBootstrap.FormatEngineInitFailureMessage(null));
    }

    [Fact]
    public void ProbeFFmpegRuntime_ReportsMissingDirectoryAndCoreLibraries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "bilidesk-ffmpeg-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var nestedBase = Path.Combine(tempRoot, "bin", "Release");
            Directory.CreateDirectory(nestedBase);

            // 1) 无任何 FFmpeg 目录
            var (missingDir, allMissing) = FlyleafBootstrap.ProbeFFmpegRuntime(":FFmpeg", nestedBase);
            Assert.Null(missingDir);
            Assert.Equal(
                ["avcodec*.dll", "avformat*.dll", "avutil*.dll", "swresample*.dll", "swscale*.dll", "avdevice*.dll", "avfilter*.dll"],
                allMissing);

            // 2) 上级存在空 FFmpeg 目录 -> 命中目录但缺失全部 7 个核心库
            var parentFfmpeg = Path.Combine(tempRoot, "FFmpeg");
            Directory.CreateDirectory(parentFfmpeg);
            var (emptyDir, emptyMissing) = FlyleafBootstrap.ProbeFFmpegRuntime(":FFmpeg", nestedBase);
            Assert.Equal(parentFfmpeg, emptyDir);
            Assert.Equal(7, emptyMissing.Length);

            // 3) 仅放非空 avcodec -> 报告剩余 6 个缺失项（0 字节文件同样视为缺失）
            File.WriteAllBytes(Path.Combine(parentFfmpeg, "avcodec-63.dll"), [1]);
            File.WriteAllBytes(Path.Combine(parentFfmpeg, "avdevice-63.dll"), []);
            var (partialDir, partialMissing) = FlyleafBootstrap.ProbeFFmpegRuntime(parentFfmpeg, nestedBase);
            Assert.Equal(parentFfmpeg, partialDir);
            Assert.Equal(
                ["avformat*.dll", "avutil*.dll", "swresample*.dll", "swscale*.dll", "avdevice*.dll", "avfilter*.dll"],
                partialMissing);

            // 4) 补齐全部 7 个非空核心 DLL -> 探测通过
            foreach (var name in new[] { "avformat-63.dll", "avutil-61.dll", "swresample-7.dll", "swscale-10.dll", "avdevice-63.dll", "avfilter-12.dll" })
                File.WriteAllBytes(Path.Combine(parentFfmpeg, name), [1]);

            var (okDir, okMissing) = FlyleafBootstrap.ProbeFFmpegRuntime(":FFmpeg", nestedBase);
            Assert.Equal(parentFfmpeg, okDir);
            Assert.Empty(okMissing);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln"))
                || Directory.Exists(Path.Combine(dir.FullName, "docs")))
            {
                if (File.Exists(Path.Combine(dir.FullName, "docs", "third-party-notices.md")))
                    return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("无法定位 BiliDesk 仓库根目录");
    }

    [Fact]
    public void ThirdPartyNoticesAndDocs_HaveNoLibmpvReferences_AndDeclareFlyleafAndFfmpeg()
    {
        var root = FindRepoRoot();
        foreach (var rel in new[] { "docs/third-party-notices.md", "README.md", "发布.ps1", "Publish/installer.iss" })
        {
            var text = File.ReadAllText(Path.Combine(root, rel));
            Assert.DoesNotContain("libmpv", text, StringComparison.OrdinalIgnoreCase);
        }

        var notices = File.ReadAllText(Path.Combine(root, "docs", "third-party-notices.md"));
        Assert.Contains("Flyleaf", notices);
        Assert.Contains("LingHsvan/Flyleaf", notices);
        Assert.Contains("LGPL-3.0", notices);
        Assert.Contains("SuRGeoNix/FFmpeg", notices);
        Assert.Contains("flyleaf-20261122", notices);
        Assert.Contains("53b08558ea", notices);
        Assert.Contains("1AE79CBE67C969CB0BC8547DE2DF22DE023BC7727A67A176BA1D65B851CDE826", notices);
    }

    [Fact]
    public void SingleFileBuildAndPackaging_PreserveFlyleafAndFfmpegLicensesAndVerifyAllSevenDlls()
    {
        var root = FindRepoRoot();

        // 1) 子模块根许可文件存在且非空
        var flyleafLicense = Path.Combine(root, "third_party", "Flyleaf", "LICENSE.txt");
        Assert.True(File.Exists(flyleafLicense) && new FileInfo(flyleafLicense).Length > 0);

        // 2) csproj 必须为 Licenses\Flyleaf-LGPL-3.0.txt 声明 ExcludeFromSingleFile=true
        var csprojDoc = System.Xml.Linq.XDocument.Load(Path.Combine(root, "BiliDesk", "BiliDesk.csproj"));
        var flyleafLicNode = csprojDoc.Descendants("None")
            .FirstOrDefault(e => string.Equals((string?)e.Element("Link"), @"Licenses\Flyleaf-LGPL-3.0.txt", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(flyleafLicNode);
        Assert.Equal("true", ((string?)flyleafLicNode!.Element("ExcludeFromSingleFile"))?.Trim().ToLowerInvariant());

        // 3) 发布脚本校验源许可与三套产物中的 Licenses\Flyleaf-LGPL-3.0.txt
        var publishScript = File.ReadAllText(Path.Combine(root, "发布.ps1"));
        Assert.Contains(@"third_party\Flyleaf\LICENSE.txt", publishScript);
        Assert.Contains(@"Licenses\Flyleaf-LGPL-3.0.txt", publishScript);

        // 4) 安装包脚本校验全部 7 个 FFmpeg 核心库与全部必需 LGPL 许可文件，且仅检测 x64 运行时
        var iss = File.ReadAllText(Path.Combine(root, "Publish", "installer.iss"));
        Assert.DoesNotContain("{pf32}", iss, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"{pf}\dotnet\shared\Microsoft.WindowsDesktop.App", iss, StringComparison.OrdinalIgnoreCase);
        foreach (var pat in new[] { "avcodec*.dll", "avformat*.dll", "avutil*.dll", "swresample*.dll", "swscale*.dll", "avdevice*.dll", "avfilter*.dll" })
            Assert.Contains(pat, iss);
        Assert.Contains("LICENSE.txt", iss);
        Assert.Contains(@"Licenses\FFmpeg-LGPL-3.0.txt", iss);
        Assert.Contains(@"Licenses\Flyleaf-LGPL-3.0.txt", iss);
        Assert.Contains("#pragma error \"载荷目录缺少必需的非空 FFmpeg 核心库: \" + _ffPattern + \" (\" + FfmpegPayloadDir + \")\"", iss);
        Assert.Contains("#expr _ffFoundNonEmpty = 0", iss);
        Assert.Contains("#expr _ffFoundNonEmpty = 1", iss);
        Assert.DoesNotContain("#define _ffFoundNonEmpty 1", iss);
        var issLines = iss.Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Equal(7, issLines.Count(l => l.TrimStart().StartsWith("#expr _ffPattern = \"", StringComparison.Ordinal)));
        Assert.Equal(1, issLines.Count(l => l.Trim() == "#define _ffPattern \"\""));
        Assert.DoesNotContain(issLines, l => l.TrimStart().StartsWith("#define _ffPattern \"", StringComparison.Ordinal) && l.Trim() != "#define _ffPattern \"\"");
        Assert.Equal(7, issLines.Count(l => l.Trim() == "#expr _CheckFfmpegPattern"));
        Assert.DoesNotContain(issLines, l => l.Trim() == "_CheckFfmpegPattern");
        var downloadScript = File.ReadAllText(Path.Combine(root, "scripts", "Download-FFmpeg.ps1"));
        Assert.DoesNotContain("exit 0", downloadScript, StringComparison.Ordinal);

        // 5) 解决方案包含测试工程
        var sln = File.ReadAllText(Path.Combine(root, "BiliDesk.sln"));
        Assert.Contains(@"BiliDesk.Tests\BiliDesk.Tests.csproj", sln);
    }

    [Fact]
    public void DownloadFFmpegScript_VerifiesSha256_AndReplacesAtomically()
    {
        var root = FindRepoRoot();
        var scriptPath = Path.Combine(root, "scripts", "Download-FFmpeg.ps1");
        var tempRoot = Path.Combine(Path.GetTempPath(), "bilidesk-dl-ffmpeg-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcDir = Path.Combine(tempRoot, "src");
            var destDir = Path.Combine(tempRoot, "dest", "win-x64");
            var zipPath = Path.Combine(tempRoot, "ffmpeg-test.zip");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(destDir);

            // 既有目录放置哨兵 DLL，验证校验失败时不被删除、成功时被原子替换清理
            var sentinelPath = Path.Combine(destDir, "old-sentinel.dll");
            File.WriteAllText(sentinelPath, "old");

            foreach (var name in new[] { "avcodec-63.dll", "avformat-63.dll", "avutil-61.dll", "swresample-7.dll", "swscale-10.dll", "avdevice-63.dll", "avfilter-12.dll" })
                File.WriteAllText(Path.Combine(srcDir, name), "dummy-" + name);
            File.WriteAllText(Path.Combine(srcDir, "LICENSE.txt"), "top-level-lgpl-3.0");
            var subLicDir = Path.Combine(srcDir, "sub");
            Directory.CreateDirectory(subLicDir);
            File.WriteAllText(Path.Combine(subLicDir, "LICENSE.txt"), "subdir-license");
            System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);

            var validHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zipPath)));
            var wrongHash = new string('0', 64);

            // 1) 错误 SHA-256 必须失败并保留既有目录
            var badResult = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Force -LocalArchivePath \"{zipPath}\" -DestDir \"{destDir}\" -ExpectedSha256 {wrongHash}");
            Assert.NotEqual(0, badResult.ExitCode);
            Assert.True(File.Exists(sentinelPath));

            // 2) 正确 SHA-256 应通过 staging 原子替换目录并移除旧哨兵 DLL
            var okResult = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Force -LocalArchivePath \"{zipPath}\" -DestDir \"{destDir}\" -ExpectedSha256 {validHash}");
            Assert.True(okResult.ExitCode == 0, okResult.Stderr);
            Assert.False(File.Exists(sentinelPath));
            Assert.True(File.Exists(Path.Combine(destDir, "avcodec-63.dll")));
            Assert.True(File.Exists(Path.Combine(destDir, "avdevice-63.dll")));
            Assert.True(File.Exists(Path.Combine(destDir, "avfilter-12.dll")));
            Assert.Equal("top-level-lgpl-3.0", File.ReadAllText(Path.Combine(destDir, "LICENSE.txt")));
            Assert.Equal("subdir-license", File.ReadAllText(Path.Combine(destDir, "sub-LICENSE.txt")));
            // 确认同级未残留 staging / backup 临时目录
            Assert.Single(Directory.GetDirectories(Path.Combine(tempRoot, "dest")));

            // 3) 缺失/空 LICENSE.txt 必须失败并保留既有目录
            var noLicSrc = Path.Combine(tempRoot, "src-no-lic");
            var noLicZip = Path.Combine(tempRoot, "ffmpeg-no-lic.zip");
            Directory.CreateDirectory(noLicSrc);
            foreach (var name in new[] { "avcodec-63.dll", "avformat-63.dll", "avutil-61.dll", "swresample-7.dll", "swscale-10.dll", "avdevice-63.dll", "avfilter-12.dll" })
                File.WriteAllText(Path.Combine(noLicSrc, name), "dummy-" + name);
            File.WriteAllText(Path.Combine(noLicSrc, "LICENSE.txt"), "");
            System.IO.Compression.ZipFile.CreateFromDirectory(noLicSrc, noLicZip);
            var noLicHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(noLicZip)));
            var noLicResult = RunPowerShell(
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Force -LocalArchivePath \"{noLicZip}\" -DestDir \"{destDir}\" -ExpectedSha256 {noLicHash}");
            Assert.NotEqual(0, noLicResult.ExitCode);
            Assert.Equal("top-level-lgpl-3.0", File.ReadAllText(Path.Combine(destDir, "LICENSE.txt")));

            // 4) 作为子脚本被 & 调用时（已存在早退路径与 -Force 完整部署路径）不得通过 exit 0 提前终止父脚本
            foreach (var extraArgs in new[] { "", "-Force " })
            {
                var callerResult = RunPowerShell(
                    $"-NoProfile -Command \"& '{scriptPath.Replace("'", "''")}' {extraArgs}-LocalArchivePath '{zipPath.Replace("'", "''")}' -DestDir '{destDir.Replace("'", "''")}' -ExpectedSha256 '{validHash}'; Write-Output 'AFTER_DOWNLOAD_SCRIPT'\"");
                Assert.True(callerResult.ExitCode == 0, callerResult.Stderr);
                Assert.Contains("AFTER_DOWNLOAD_SCRIPT", callerResult.Stdout, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RouteCToRouteA_PrewarmsThenTearsDownPassthroughBeforeOpen_AndHandlesFailureAndPreemption()
    {
        // 1) 预热阶段被抢占：绝不触碰旧 Route C
        var preemptSteps = new System.Collections.Generic.List<string>();
        bool valid = true;
        bool preempted = FlyleafPlayerEngine.ExecuteRouteCToRouteASwitch(
            isStillValid: () => valid,
            prewarm: _ =>
            {
                preemptSteps.Add("prewarm");
                valid = false;
            },
            ct: System.Threading.CancellationToken.None,
            acquireLocksAndCommit: () =>
            {
                preemptSteps.Add("commit");
                return true;
            });
        Assert.False(preempted);
        Assert.Equal(["prewarm"], preemptSteps);

        // 2) 正常切换：严格先 teardown WASAPI/RawPacketTap/Faulted 再 Open Route A
        var okSteps = new System.Collections.Generic.List<string>();
        bool ok = FlyleafPlayerEngine.CommitRouteCToRouteASwitch(
            isStillValid: () => true,
            teardownPassthroughBeforeOpen: () => okSteps.Add("teardown-wasapi"),
            openRouteA: () =>
            {
                okSteps.Add("open-route-a");
                return true;
            },
            onOpenSuccess: () => okSteps.Add("commit-success"),
            onOpenFailed: () => okSteps.Add("rollback-fallback"));
        Assert.True(ok);
        Assert.Equal(["teardown-wasapi", "open-route-a", "commit-success"], okSteps);

        // 3) Open Route A 失败：触发回退清理并返回 false
        var failSteps = new System.Collections.Generic.List<string>();
        bool failed = FlyleafPlayerEngine.CommitRouteCToRouteASwitch(
            isStillValid: () => true,
            teardownPassthroughBeforeOpen: () => failSteps.Add("teardown-wasapi"),
            openRouteA: () =>
            {
                failSteps.Add("open-route-a-fail");
                return false;
            },
            onOpenSuccess: () => failSteps.Add("commit-success"),
            onOpenFailed: () => failSteps.Add("rollback-fallback"));
        Assert.False(failed);
        Assert.Equal(["teardown-wasapi", "open-route-a-fail", "rollback-fallback"], failSteps);
    }

    [Fact]
    public void StopOrDisableOldAudioForWinRtCommit_HandlesRouteCToB_AndPreventsNativeSpin()
    {
        // Route C -> Route B：在 bindNewClockAndBackend 前必须先清 RawPacketTap、解绑/停旧 WASAPI、并禁用原生音频
        var cToB = new System.Collections.Generic.List<string>();
        Assert.True(FlyleafPlayerEngine.CommitPrewarmedExternalBackend(
            isStillValid: () => true,
            stopOrDisableOldAudio: () => FlyleafPlayerEngine.StopOrDisableOldAudioForWinRtCommit(
                AudioRouteKind.WasapiExclusivePassthrough,
                clearRawPacketTap: () => cToB.Add("clear-raw-tap"),
                detachAndStopOldBackend: () => cToB.Add("detach-stop-wasapi"),
                disableNativeAudio: () => cToB.Add("disable-native-audio")),
            bindNewClockAndBackend: () => cToB.Add("bind-winrt"),
            unmuteAndRestoreVolume: () => cToB.Add("unmute-winrt"),
            disposeNewBackend: () => cToB.Add("dispose-new"),
            disposeOldBackend: () => cToB.Add("dispose-old-wasapi"),
            stopOldBeforeBind: true));
        Assert.Equal(
            ["clear-raw-tap", "detach-stop-wasapi", "disable-native-audio", "bind-winrt", "dispose-old-wasapi", "unmute-winrt"],
            cToB);

        // Route A -> Route B：仅禁用原生音频
        var aToB = new System.Collections.Generic.List<string>();
        FlyleafPlayerEngine.StopOrDisableOldAudioForWinRtCommit(
            AudioRouteKind.NativeXAudio2,
            () => aToB.Add("clear-raw-tap"),
            () => aToB.Add("detach-stop-old"),
            () => aToB.Add("disable-native-audio"));
        Assert.Equal(["disable-native-audio"], aToB);

        // Route B -> Route B：清理 tap 与停旧 WinRT，不额外禁用原生
        var bToB = new System.Collections.Generic.List<string>();
        FlyleafPlayerEngine.StopOrDisableOldAudioForWinRtCommit(
            AudioRouteKind.WinRtDolbyAtmos,
            () => bToB.Add("clear-raw-tap"),
            () => bToB.Add("detach-stop-old"),
            () => bToB.Add("disable-native-audio"));
        Assert.Equal(["clear-raw-tap", "detach-stop-old"], bToB);
    }

    [Fact]
    public void SwitchProbePauseTracker_PreservesPlayingIntentAcrossPreemption_AndRespectsUserPauseAndVersion()
    {
        var tracker = new FlyleafPlayerEngine.SwitchProbePauseTracker();

        // 1) 直通探测 Phase A 暂停后，新切换接手读到 Status.Paused 仍应视作 wasPlaying=true
        tracker.MarkPausedForProbe(loadVersion: 1);
        Assert.True(tracker.IsActiveFor(1));
        Assert.False(tracker.IsActiveFor(2));
        Assert.True(tracker.ResolveEffectiveWasPlaying(loadVersion: 1, Status.Paused, userPaused: false));
        Assert.False(tracker.ResolveEffectiveWasPlaying(loadVersion: 1, Status.Paused, userPaused: true));
        Assert.False(tracker.ResolveEffectiveWasPlaying(loadVersion: 2, Status.Paused, userPaused: false));

        // 2) TryConsumeForResume 仅消费一次
        Assert.True(tracker.TryConsumeForResume(loadVersion: 1, userPaused: false, Status.Paused));
        Assert.False(tracker.IsActiveFor(1));
        Assert.False(tracker.TryConsumeForResume(loadVersion: 1, userPaused: false, Status.Paused));

        // 3) 用户主动暂停或 loadVersion 不匹配时绝不恢复播放
        tracker.MarkPausedForProbe(loadVersion: 3);
        Assert.False(tracker.TryConsumeForResume(loadVersion: 2, userPaused: false, Status.Paused));
        Assert.True(tracker.IsActiveFor(3));
        Assert.False(tracker.TryConsumeForResume(loadVersion: 3, userPaused: true, Status.Paused));
        Assert.False(tracker.IsActiveFor(3));

        // 4) Clear 清零状态
        tracker.MarkPausedForProbe(loadVersion: 4);
        tracker.Clear();
        Assert.False(tracker.IsActiveFor(4));
    }

    [Fact]
    public void TryExecuteWithNonBlockingRouteLocks_FailsFastOnBusyOrHeldLocks_AndReleasesSafely()
    {
        using var prepGate = new System.Threading.SemaphoreSlim(1, 1);
        var lifecycle = new FlyleafPlayerEngine.RouteGateLifecycle();
        int bodyCalls = 0;

        // 1) busy 快速返回 false，不触碰锁
        Assert.False(FlyleafPlayerEngine.TryExecuteWithNonBlockingRouteLocks(
            isDisposedOrBusy: () => true,
            prepGate,
            lifecycle,
            timeoutMs: 10,
            releaseRouteGate: () => lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { }),
            body: () => { bodyCalls++; return true; }));
        Assert.Equal(0, bodyCalls);
        Assert.Equal(1, prepGate.CurrentCount);

        // 2) prepGate 被占用时快速返回 false
        Assert.True(prepGate.Wait(0));
        Assert.False(FlyleafPlayerEngine.TryExecuteWithNonBlockingRouteLocks(
            isDisposedOrBusy: () => false,
            prepGate,
            lifecycle,
            timeoutMs: 5,
            releaseRouteGate: () => lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { }),
            body: () => { bodyCalls++; return true; }));
        Assert.Equal(0, bodyCalls);
        prepGate.Release();

        // 3) routeLifecycle 被占用时快速返回 false，且必须释放已获取的 prepGate
        Assert.True(lifecycle.WaitForGate(0));
        Assert.False(FlyleafPlayerEngine.TryExecuteWithNonBlockingRouteLocks(
            isDisposedOrBusy: () => false,
            prepGate,
            lifecycle,
            timeoutMs: 5,
            releaseRouteGate: () => lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { }),
            body: () => { bodyCalls++; return true; }));
        Assert.Equal(0, bodyCalls);
        Assert.Equal(1, prepGate.CurrentCount);
        lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { });

        // 4) 无冲突时执行 body 并归还双锁
        Assert.True(FlyleafPlayerEngine.TryExecuteWithNonBlockingRouteLocks(
            isDisposedOrBusy: () => false,
            prepGate,
            lifecycle,
            timeoutMs: 10,
            releaseRouteGate: () => lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { }),
            body: () => { bodyCalls++; return true; }));
        Assert.Equal(1, bodyCalls);
        Assert.Equal(1, prepGate.CurrentCount);
        Assert.True(lifecycle.WaitForGate(0));
        lifecycle.ReleaseGateAndFinalize(() => false, () => 0, () => { }, () => { }, () => { });
    }

    [Fact]
    public void FlyleafBootstrap_EnsureStartedCore_RemainsRetryableOnMissingFFmpeg_ButLocksAfterEngineStartAttempt()
    {
        bool started = false;
        Exception? lastError = null;
        bool engineLoaded = false;
        bool dllsPresent = false;
        int startAttempts = 0;

        // 1) 预检缺失 FFmpeg DLL -> 返回 false，但不得锁死 started
        Assert.False(FlyleafBootstrap.EnsureStartedCore(
            ref started,
            ref lastError,
            isEngineLoaded: () => engineLoaded,
            resolvePath: () => @"C:\fake\FFmpeg\win-x64",
            probeRuntime: _ => dllsPresent ? (@"C:\fake\FFmpeg\win-x64", []) : (null, ["avcodec*.dll"]),
            startEngine: _ =>
            {
                startAttempts++;
                engineLoaded = true;
            }));
        Assert.False(started);
        Assert.NotNull(lastError);
        Assert.Equal(0, startAttempts);

        // 2) 补齐 DLL 后重试 -> 应成功调用 Engine.Start 并返回 true
        dllsPresent = true;
        Assert.True(FlyleafBootstrap.EnsureStartedCore(
            ref started,
            ref lastError,
            isEngineLoaded: () => engineLoaded,
            resolvePath: () => @"C:\fake\FFmpeg\win-x64",
            probeRuntime: _ => (@"C:\fake\FFmpeg\win-x64", []),
            startEngine: _ =>
            {
                startAttempts++;
                engineLoaded = true;
            }));
        Assert.True(started);
        Assert.Null(lastError);
        Assert.Equal(1, startAttempts);

        // 3) 若预检通过后 Engine.Start 自身抛异常 -> 锁死 started，避免二次进入一次性 Engine.Start
        bool failStarted = false;
        Exception? failLastError = null;
        int failAttempts = 0;
        for (int i = 0; i < 2; i++)
        {
            Assert.False(FlyleafBootstrap.EnsureStartedCore(
                ref failStarted,
                ref failLastError,
                isEngineLoaded: () => false,
                resolvePath: () => @"C:\fake\FFmpeg\win-x64",
                probeRuntime: _ => (@"C:\fake\FFmpeg\win-x64", []),
                startEngine: _ =>
                {
                    failAttempts++;
                    throw new InvalidOperationException("engine start boom");
                }));
        }
        Assert.True(failStarted);
        Assert.NotNull(failLastError);
        Assert.Equal(1, failAttempts);
    }

    [Fact]
    public void FlyleafBootstrap_EnsureStartedCore_RejectsMissingAvdeviceAndAvfilterWithoutLockingStarted()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "bilidesk-ffmpeg-7dll-" + Guid.NewGuid().ToString("N"));
        try
        {
            var winX64 = Path.Combine(tempRoot, "FFmpeg", "win-x64");
            Directory.CreateDirectory(winX64);
            foreach (var name in new[] { "avcodec-63.dll", "avformat-63.dll", "avutil-61.dll", "swresample-7.dll", "swscale-10.dll" })
                File.WriteAllBytes(Path.Combine(winX64, name), [1]);

            bool started = false;
            Exception? lastError = null;
            bool engineLoaded = false;
            int startAttempts = 0;

            Assert.False(FlyleafBootstrap.EnsureStartedCore(
                ref started,
                ref lastError,
                isEngineLoaded: () => engineLoaded,
                resolvePath: () => FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null),
                probeRuntime: path => FlyleafBootstrap.ProbeFFmpegRuntime(path, tempRoot),
                startEngine: _ =>
                {
                    startAttempts++;
                    engineLoaded = true;
                }));
            Assert.False(started);
            Assert.Equal(0, startAttempts);
            Assert.NotNull(lastError);
            Assert.Contains("avdevice*.dll", lastError!.Message);
            Assert.Contains("avfilter*.dll", lastError.Message);

            // 补齐 avdevice 与 avfilter 后允许重新启动并成功
            File.WriteAllBytes(Path.Combine(winX64, "avdevice-63.dll"), [1]);
            File.WriteAllBytes(Path.Combine(winX64, "avfilter-12.dll"), [1]);
            Assert.True(FlyleafBootstrap.EnsureStartedCore(
                ref started,
                ref lastError,
                isEngineLoaded: () => engineLoaded,
                resolvePath: () => FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null),
                probeRuntime: path => FlyleafBootstrap.ProbeFFmpegRuntime(path, tempRoot),
                startEngine: _ =>
                {
                    startAttempts++;
                    engineLoaded = true;
                }));
            Assert.True(started);
            Assert.Null(lastError);
            Assert.Equal(1, startAttempts);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FinalizeProbeFallbackWinRtCommit_PausesWinRtBeforeUnmuteAndPlayerPlay()
    {
        var resumeSteps = new System.Collections.Generic.List<string>();
        FlyleafPlayerEngine.FinalizeProbeFallbackWinRtCommit(
            shouldResumePlayback: true,
            pauseWinRt: () => resumeSteps.Add("pause-winrt"),
            applyAudioSettings: () => resumeSteps.Add("apply-settings"),
            clearProbePauseTracker: () => resumeSteps.Add("clear-probe-tracker"),
            enableResumeExternalOnBufferingComplete: () => resumeSteps.Add("set-resume-on-buffering"),
            playPlayer: () => resumeSteps.Add("player-play"));
        Assert.Equal(
            ["pause-winrt", "apply-settings", "clear-probe-tracker", "set-resume-on-buffering", "player-play"],
            resumeSteps);

        var pausedSteps = new System.Collections.Generic.List<string>();
        FlyleafPlayerEngine.FinalizeProbeFallbackWinRtCommit(
            shouldResumePlayback: false,
            pauseWinRt: () => pausedSteps.Add("pause-winrt"),
            applyAudioSettings: () => pausedSteps.Add("apply-settings"),
            clearProbePauseTracker: () => pausedSteps.Add("clear-probe-tracker"),
            enableResumeExternalOnBufferingComplete: () => pausedSteps.Add("set-resume-on-buffering"),
            playPlayer: () => pausedSteps.Add("player-play"));
        Assert.Equal(["pause-winrt", "apply-settings"], pausedSteps);
    }

    [Theory]
    [InlineData(FlyleafLib.MediaFramework.Status.Ended, true, true)]
    [InlineData(FlyleafLib.MediaFramework.Status.Ended, false, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Stopped, true, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Stopping, true, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Paused, true, false)]
    [InlineData(FlyleafLib.MediaFramework.Status.Running, true, false)]
    public void AudioDecoder_ShouldRaiseRawPacketEndOfStream_OnlyWhenEndedWithTap(
        FlyleafLib.MediaFramework.Status status,
        bool hasRawPacketTap,
        bool expected)
    {
        Assert.Equal(
            expected,
            FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder.ShouldRaiseRawPacketEndOfStream(status, hasRawPacketTap));
    }

    [Fact]
    public void ApplyLoadOptions_CapsOpenTimeoutToReasonableUpperBound()
    {
        var source = PlaybackMediaSource.VodDash(
            "http://127.0.0.1:8888/v",
            "http://127.0.0.1:8888/a",
            "https://cdn.example/v.m4s",
            "https://cdn.example/a.m4s");
        var options = new PlaybackLoadOptions();

        static FlyleafLib.Config CreateHeadlessConfig() => (FlyleafLib.Config)Activator.CreateInstance(
            typeof(FlyleafLib.Config),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            [true],
            null)!;

        // 默认 5 分钟必须钳位至 MaxOpenTimeoutTicks (15s)
        var defaultConfig = CreateHeadlessConfig();
        Assert.True(defaultConfig.Demuxer.OpenTimeout > FlyleafOptionsBuilder.MaxOpenTimeoutTicks);
        FlyleafOptionsBuilder.ApplyLoadOptions(defaultConfig, source, options);
        Assert.Equal(FlyleafOptionsBuilder.MaxOpenTimeoutTicks, defaultConfig.Demuxer.OpenTimeout);

        // 0 或负值也修正为上限
        var zeroConfig = CreateHeadlessConfig();
        zeroConfig.Demuxer.OpenTimeout = 0;
        FlyleafOptionsBuilder.ApplyLoadOptions(zeroConfig, source, options);
        Assert.Equal(FlyleafOptionsBuilder.MaxOpenTimeoutTicks, zeroConfig.Demuxer.OpenTimeout);

        // 小于上限的显式值保留
        var customTimeout = TimeSpan.FromSeconds(8).Ticks;
        var smallConfig = CreateHeadlessConfig();
        smallConfig.Demuxer.OpenTimeout = customTimeout;
        FlyleafOptionsBuilder.ApplyLoadOptions(smallConfig, source, options);
        Assert.Equal(customTimeout, smallConfig.Demuxer.OpenTimeout);
    }

    [Fact]
    public void StopLockWaitBudget_StaysWellBelowPlayerStopGuardTimeout()
    {
        var totalBudget = FlyleafPlayerEngine.StopNativeAudioPrepDrainTimeout + FlyleafPlayerEngine.StopRouteGateWaitTimeout;
        Assert.Equal(TimeSpan.FromMilliseconds(500), FlyleafPlayerEngine.StopNativeAudioPrepDrainTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(2_000), FlyleafPlayerEngine.StopRouteGateWaitTimeout);
        Assert.True(totalBudget < TimeSpan.FromMilliseconds(PlayerStopGuard.DefaultTimeoutMs));
    }

    [Theory]
    [InlineData(false, true, false, true, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.EmitError))]
    [InlineData(false, false, false, true, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.EmitError))]
    [InlineData(false, true, false, false, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.KeepPaused))]
    [InlineData(true, true, false, true, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.ResumePlayback))]
    [InlineData(true, false, false, true, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.KeepPaused))]
    [InlineData(true, true, true, true, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.KeepPaused))]
    [InlineData(true, true, false, false, nameof(FlyleafPlayerEngine.ProbePhaseCRestoreOutcome.KeepPaused))]
    public void ResolveProbePhaseCRestoreOutcome_EmitsErrorInsteadOfSilentPlayWhenRestoreFailed(
        bool openedRestore,
        bool wasPlaying,
        bool userPaused,
        bool canRollbackStillValid,
        string expected)
    {
        Assert.Equal(
            expected,
            FlyleafPlayerEngine.ResolveProbePhaseCRestoreOutcome(
                openedRestore,
                wasPlaying,
                userPaused,
                canRollbackStillValid).ToString());
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public void ShouldCommitRouteBHotDowngrade_RejectsFailedOrTimedOutColdPrime(
        bool startSucceeded,
        bool needsColdPrime,
        bool primeSucceeded,
        bool expected)
    {
        Assert.Equal(
            expected,
            FlyleafPlayerEngine.ShouldCommitRouteBHotDowngrade(startSucceeded, needsColdPrime, primeSucceeded));
    }

    [Fact]
    public void FormatEngineInitFailureMessage_DistinguishesRetryablePrecheckFromLockedEngineStartFailure()
    {
        var ffmpegEx = new FileNotFoundException("Loading FFmpeg libraries 'C:\\app\\FFmpeg\\win-x64' failed: missing avcodec*.dll");
        var retryableFfmpeg = FlyleafBootstrap.FormatEngineInitFailureMessage(ffmpegEx, null, isStartLocked: false);
        Assert.Contains("后重试", retryableFfmpeg);
        Assert.DoesNotContain("重启应用", retryableFfmpeg);

        var lockedFfmpeg = FlyleafBootstrap.FormatEngineInitFailureMessage(ffmpegEx, null, isStartLocked: true);
        Assert.Equal(FlyleafBootstrap.FFmpegLoadLockedErrorMessage, lockedFfmpeg);
        Assert.Contains("请修复后重启应用", lockedFfmpeg);
        Assert.DoesNotContain("后重试", lockedFfmpeg);

        var lockedGeneric = FlyleafBootstrap.FormatEngineInitFailureMessage(new InvalidOperationException("engine boom"), null, isStartLocked: true);
        Assert.Contains("engine boom", lockedGeneric);
        Assert.Contains("请修复后重启应用", lockedGeneric);
        Assert.DoesNotContain("后重试", lockedGeneric);

        var lockedNull = FlyleafBootstrap.FormatEngineInitFailureMessage(null, null, isStartLocked: true);
        Assert.Contains("请修复后重启应用", lockedNull);
        Assert.DoesNotContain("后重试", lockedNull);
    }

    private static string ResolvePowerShellExecutable()
    {
        foreach (var candidate in new[] { "pwsh", "powershell" })
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = candidate,
                    Arguments = "-NoProfile -Command \"$PSVersionTable.PSVersion.ToString()\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null)
                    continue;
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (proc.WaitForExit(5_000))
                {
                    stdoutTask.GetAwaiter().GetResult();
                    stderrTask.GetAwaiter().GetResult();
                    if (proc.ExitCode == 0)
                        return candidate;
                }
                else
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }
        return "powershell";
    }

    private static (int ExitCode, string Stdout, string Stderr) RunPowerShell(string arguments, int timeoutMs = 30_000)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ResolvePowerShellExecutable(),
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        bool exited = proc.WaitForExit(timeoutMs);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            var partialErr = stderrTask.Wait(2_000) ? stderrTask.Result : string.Empty;
            Assert.Fail($"PowerShell 进程执行超时 ({timeoutMs}ms): {partialErr}");
        }
        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, stdout, stderr);
    }

    [Fact]
    public void PlayerWindow_HasNoSynchronousUiThreadEngineStopCalls()
    {
        var root = FindRepoRoot();
        var windowsDir = Path.Combine(root, "BiliDesk", "Views", "Windows");
        var hits = new System.Collections.Generic.List<string>();
        var legacyStopHits = new System.Collections.Generic.List<string>();
        foreach (var file in Directory.EnumerateFiles(windowsDir, "PlayerWindow*.cs", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(file);
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                    continue;
                int commentIdx = trimmed.IndexOf("//", StringComparison.Ordinal);
                var code = commentIdx >= 0 ? trimmed[..commentIdx] : trimmed;
                if (code.Contains("EngineStop(", StringComparison.Ordinal))
                    hits.Add($"{fileName}:{i + 1}");
                if (code.Contains("StopPlayerAsync(", StringComparison.Ordinal))
                    legacyStopHits.Add($"{fileName}:{i + 1}");
            }
        }

        // EngineStop( 只允许出现在方法定义处 (PlayerWindow.Engine.cs)；旧 StopPlayerAsync( 已全面迁移至 StopPlayerGuardedAsync
        Assert.Single(hits);
        Assert.Contains(hits, h => h.StartsWith("PlayerWindow.Engine.cs:", StringComparison.Ordinal));
        Assert.Empty(legacyStopHits);
    }

    [Fact]
    public void FlyleafBootstrap_EnsureStartedCore_RetainsExplicitErrorWhenStartDoesNotThrowButEngineNotLoaded()
    {
        bool started = false;
        Exception? lastError = null;
        int startCalls = 0;

        bool firstOk = FlyleafBootstrap.EnsureStartedCore(
            ref started,
            ref lastError,
            isEngineLoaded: () => false,
            resolvePath: () => @"C:\fake\ffmpeg",
            probeRuntime: path => (path, Array.Empty<string>()),
            startEngine: _ => startCalls++);

        Assert.False(firstOk);
        Assert.True(started);
        Assert.Equal(1, startCalls);
        var ex = Assert.IsType<InvalidOperationException>(lastError);
        Assert.Contains("未抛异常", ex.Message);

        // 二次调用因 started=true 且 lastError!=null 直接短路，不再重复调用 startEngine
        bool secondOk = FlyleafBootstrap.EnsureStartedCore(
            ref started,
            ref lastError,
            isEngineLoaded: () => false,
            resolvePath: () => @"C:\fake\ffmpeg",
            probeRuntime: path => (path, Array.Empty<string>()),
            startEngine: _ => startCalls++);

        Assert.False(secondOk);
        Assert.Equal(1, startCalls);
        Assert.Same(ex, lastError);
    }

    [Fact]
    public void ApiClient_RememberAudioCodec_EvictsOldestFifoWithoutClearingAll()
    {
        var prefix = $"https://fifo-test.invalid/{Guid.NewGuid():N}/";
        for (int i = 0; i < 70; i++)
            BiliDesk.Services.ApiClient.RememberAudioCodec($"{prefix}{i}", $"ec-3-{i}");

        // 最旧 6 条 (0..5) 应被 FIFO 淘汰
        for (int i = 0; i < 6; i++)
            Assert.Null(BiliDesk.Services.ApiClient.GetCachedAudioCodec($"{prefix}{i}"));

        // 最新 64 条 (6..69) 应完整保留
        for (int i = 6; i < 70; i++)
            Assert.Equal($"ec-3-{i}", BiliDesk.Services.ApiClient.GetCachedAudioCodec($"{prefix}{i}"));
    }
}
