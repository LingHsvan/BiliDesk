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

            // 2) 仅 FFmpeg 目录 -> FFmpeg
            Directory.CreateDirectory(ffmpegDir);
            Assert.Equal(ffmpegDir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 3) 同时存在 FFmpeg 与 FFmpeg\win-x64 -> 必须优先命中 FFmpeg\win-x64
            Directory.CreateDirectory(winX64Dir);
            Assert.Equal(winX64Dir, FlyleafBootstrap.ResolveFFmpegPath(tempRoot, null));

            // 4) 环境变量 BILIDESK_FFMPEG_PATH 指向存在目录 -> 最高优先级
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
}
