using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖 Route A 内部音轨热切换（30251 &lt;-&gt; 30280）预热与抢占不中断旧音轨契约，
/// 以及 <see cref="RouteAAudioPrewarmer"/> 的 sidx 解析、回退区间与 HTTP 双段预拉逻辑。
/// </summary>
public class RouteAAudioSwitchPrewarmTests
{
    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public List<RangeHeaderValue?> Ranges { get; } = new();

        public RecordingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Ranges)
                Ranges.Add(request.Headers.Range);
            return _responder(request, cancellationToken);
        }
    }

    private static byte[] BuildSyntheticInitWithSidx(byte version, uint timescale, ulong earliestPts, ulong firstOffset, (uint size, uint duration)[] refs)
    {
        byte[] ftyp = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(0, 4), (uint)ftyp.Length);
        "ftyp"u8.CopyTo(ftyp.AsSpan(4, 4));

        int sidxBodyLen = 12 + (version == 0 ? 8 : 16) + 4 + refs.Length * 12;
        byte[] sidx = new byte[8 + sidxBodyLen];
        BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(0, 4), (uint)sidx.Length);
        "sidx"u8.CopyTo(sidx.AsSpan(4, 4));

        int p = 8;
        sidx[p] = version;
        p += 4; // version + flags
        BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p, 4), 1); // reference_ID
        p += 4;
        BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p, 4), timescale);
        p += 4;

        if (version == 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p, 4), (uint)earliestPts);
            p += 4;
            BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p, 4), (uint)firstOffset);
            p += 4;
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(sidx.AsSpan(p, 8), earliestPts);
            p += 8;
            BinaryPrimitives.WriteUInt64BigEndian(sidx.AsSpan(p, 8), firstOffset);
            p += 8;
        }

        p += 2; // reserved
        BinaryPrimitives.WriteUInt16BigEndian(sidx.AsSpan(p, 2), (ushort)refs.Length);
        p += 2;

        foreach (var (size, duration) in refs)
        {
            BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p, 4), size & 0x7FFF_FFFFu);
            BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p + 4, 4), duration);
            BinaryPrimitives.WriteUInt32BigEndian(sidx.AsSpan(p + 8, 4), 0x9000_0000u);
            p += 12;
        }

        byte[] combined = new byte[ftyp.Length + sidx.Length];
        ftyp.CopyTo(combined, 0);
        sidx.CopyTo(combined, ftyp.Length);
        return combined;
    }

    [Fact]
    public async Task ExecuteRouteAToRouteASwitch_PreemptedDuringPrewarm_DoesNotInterruptOldTrack()
    {
        var coordinator = new FlyleafPlayerEngine.AudioHotSwitchCoordinator();
        var oldTicket = coordinator.BeginSwitch();
        int oldCommits = 0;
        int newCommits = 0;
        using var enteredPrewarm = new ManualResetEventSlim(false);
        using var allowOldPrewarmExit = new ManualResetEventSlim(false);

        var oldTask = Task.Run(() => FlyleafPlayerEngine.ExecuteRouteAToRouteASwitch(
            isStillValid: () => coordinator.IsCurrent(oldTicket.Version, oldTicket.Token),
            prewarm: _ =>
            {
                enteredPrewarm.Set();
                allowOldPrewarmExit.Wait(TimeSpan.FromSeconds(5));
            },
            ct: oldTicket.Token,
            acquireLocksAndCommit: () =>
            {
                Interlocked.Increment(ref oldCommits);
                return true;
            }));

        Assert.True(enteredPrewarm.Wait(TimeSpan.FromSeconds(5)));

        // 在旧切换预热期间发起更新的切换请求抢占旧票据
        var newTicket = coordinator.BeginSwitch();
        allowOldPrewarmExit.Set();

        Assert.False(await oldTask);
        Assert.Equal(0, oldCommits);

        var newResult = FlyleafPlayerEngine.ExecuteRouteAToRouteASwitch(
            isStillValid: () => coordinator.IsCurrent(newTicket.Version, newTicket.Token),
            prewarm: _ => { },
            ct: newTicket.Token,
            acquireLocksAndCommit: () =>
            {
                Interlocked.Increment(ref newCommits);
                return true;
            });

        Assert.True(newResult);
        Assert.Equal(1, newCommits);
        coordinator.Complete(oldTicket);
        coordinator.Complete(newTicket);
    }

    [Fact]
    public void ExecuteRouteAToRouteASwitch_ExternalCancelDuringPrewarm_NeverCommits()
    {
        using var cts = new CancellationTokenSource();
        int commitCalls = 0;

        bool result = FlyleafPlayerEngine.ExecuteRouteAToRouteASwitch(
            isStillValid: () => !cts.IsCancellationRequested,
            prewarm: token =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
            },
            ct: cts.Token,
            acquireLocksAndCommit: () =>
            {
                commitCalls++;
                return true;
            });

        Assert.False(result);
        Assert.Equal(0, commitCalls);
    }

    [Fact]
    public void ExecuteRouteAToRouteASwitch_PrewarmTimeoutOrFailure_StillCommitsValidSwitch()
    {
        int commitCalls = 0;
        bool result = FlyleafPlayerEngine.ExecuteRouteAToRouteASwitch(
            isStillValid: () => true,
            prewarm: _ => throw new TimeoutException("simulated prewarm timeout"),
            ct: CancellationToken.None,
            acquireLocksAndCommit: () =>
            {
                commitCalls++;
                return true;
            });

        Assert.True(result);
        Assert.Equal(1, commitCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TryFindSidxByteRange_LocatesTargetSegmentForV0AndV1(byte version)
    {
        // 每个分片 5s @ 48000Hz = 240000 tick，大小 100KB / 200KB / 600KB（验证上限 512KB 夹取）
        var init = BuildSyntheticInitWithSidx(
            version,
            timescale: 48_000,
            earliestPts: 0,
            firstOffset: 0,
            refs: [(100_000, 240_000), (200_000, 240_000), (600_000, 240_000)]);

        long sidxEnd = init.Length;

        Assert.True(RouteAAudioPrewarmer.TryFindSidxByteRange(init, 2.5, out var s0, out var e0));
        Assert.Equal(sidxEnd, s0);
        Assert.Equal(sidxEnd + 100_000 - 1, e0);

        Assert.True(RouteAAudioPrewarmer.TryFindSidxByteRange(init, 7.2, out var s1, out var e1));
        Assert.Equal(sidxEnd + 100_000, s1);
        Assert.Equal(sidxEnd + 100_000 + 200_000 - 1, e1);

        Assert.True(RouteAAudioPrewarmer.TryFindSidxByteRange(init, 12.0, out var s2, out var e2));
        Assert.Equal(sidxEnd + 300_000, s2);
        Assert.Equal(sidxEnd + 300_000 + RouteAAudioPrewarmer.MaxTargetWindowBytes - 1, e2);
    }

    [Fact]
    public void ComputeFallbackTargetRange_ClampsWithinFileBounds()
    {
        Assert.Null(RouteAAudioPrewarmer.ComputeFallbackTargetRange(100_000, 10, 60, 128_000 - 1));
        Assert.Null(RouteAAudioPrewarmer.ComputeFallbackTargetRange(10_000_000, 0.2, 60, 128_000 - 1));

        var range = RouteAAudioPrewarmer.ComputeFallbackTargetRange(10_000_000, 30, 60, 128_000 - 1);
        Assert.NotNull(range);
        Assert.Equal(5_000_000 - RouteAAudioPrewarmer.MinTargetWindowBytes, range!.Value.Start);
        Assert.Equal(range.Value.Start + RouteAAudioPrewarmer.DefaultTargetWindowBytes - 1, range.Value.EndInclusive);
    }

    [Fact]
    public async Task PrewarmAsync_LoopbackFetchesInitAndTargetSidxRange_AndHonorsCancellation()
    {
        var init = BuildSyntheticInitWithSidx(
            version: 0,
            timescale: 48_000,
            earliestPts: 0,
            firstOffset: 200_000,
            refs: [(100_000, 240_000), (150_000, 240_000), (180_000, 240_000)]);

        const long totalBytes = 2_000_000;
        var handler = new RecordingHttpHandler((req, _) =>
        {
            var r = req.Headers.Range!;
            long from = r.Ranges.First().From ?? 0;
            long to = r.Ranges.First().To ?? (totalBytes - 1);
            byte[] payload = from == 0 ? init : new byte[Math.Min(16_384, (int)(to - from + 1))];
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + payload.Length - 1, totalBytes);
            return Task.FromResult(resp);
        });

        using var client = new HttpClient(handler);
        bool ok = await RouteAAudioPrewarmer.PrewarmAsync(
            "http://127.0.0.1:54321/s/audio",
            "https://www.bilibili.com/",
            "BiliDesk-Test/1.0",
            curSeconds: 7.0,
            durationSeconds: 15.0,
            timeout: TimeSpan.FromSeconds(2),
            ct: CancellationToken.None,
            httpClient: client);

        Assert.True(ok);
        Assert.Equal(2, handler.Ranges.Count);
        Assert.Equal(0, handler.Ranges[0]!.Ranges.First().From);
        Assert.Equal(RouteAAudioPrewarmer.InitSegmentBytes - 1, handler.Ranges[0]!.Ranges.First().To);
        Assert.Equal(init.Length + 200_000 + 100_000, handler.Ranges[1]!.Ranges.First().From);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        bool cancelledOk = await RouteAAudioPrewarmer.PrewarmAsync(
            "http://127.0.0.1:54321/s/audio",
            "https://www.bilibili.com/",
            "BiliDesk-Test/1.0",
            curSeconds: 7.0,
            durationSeconds: 15.0,
            timeout: TimeSpan.FromSeconds(2),
            ct: cancelledCts.Token,
            httpClient: client);
        Assert.False(cancelledOk);
        Assert.Equal(2, handler.Ranges.Count);
    }

    [Fact]
    public void EvaluateRouteAPrewarmWaitStep_KicksAndResyncsStoppedPipelineWhilePlaying()
    {
        // 已解码有帧且设备就绪 -> Ready
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.Ready,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: false, isDeviceReady: true, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: true, audioDecoderRunning: true, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 0));

        // 播放态且管线未运行、首次满 250ms -> KickDemuxerAndDecoder
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.KickDemuxerAndDecoder,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 250));

        // 冷却未满 250ms -> ContinueWait
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.ContinueWait,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 1, resyncTried: false, elapsedSinceLastKickMs: 249));

        // 第 2 次且尚未重同步 -> 升级为 ResyncAudioAndStart
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.ResyncAudioAndStart,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 1, resyncTried: false, elapsedSinceLastKickMs: 250));

        // 解复用或解码处于 Ended -> 直接触发 ResyncAudioAndStart
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.ResyncAudioAndStart,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: true,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 250));

        // 达上限 3 次 -> 继续等待直至超时
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.ContinueWait,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 3, resyncTried: true, elapsedSinceLastKickMs: 500));

        // 暂停态且解码器未运行 -> StopWaiting
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.StopWaiting,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: false, wasPlaying: false,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 0));
    }

    [Theory]
    [InlineData(false, false, FlyleafLib.MediaPlayer.Status.Playing, false, true)]
    [InlineData(true, true, FlyleafLib.MediaPlayer.Status.Playing, false, true)]
    [InlineData(true, false, FlyleafLib.MediaPlayer.Status.Playing, false, false)]
    [InlineData(false, true, FlyleafLib.MediaPlayer.Status.Playing, true, false)]
    [InlineData(false, true, FlyleafLib.MediaPlayer.Status.Paused, false, false)]
    public void ShouldRecoverNativeAudioAfterCommit_TriggersWhenDeviceNotReadyOrFramesEmpty(
        bool isDeviceReady,
        bool framesEmpty,
        FlyleafLib.MediaPlayer.Status playerStatus,
        bool userPaused,
        bool expected)
    {
        Assert.Equal(
            expected,
            FlyleafPlayerEngine.ShouldRecoverNativeAudioAfterCommit(
                isDeviceReady, framesEmpty, playerStatus, userPaused));
    }

    [Fact]
    public void EvaluateRouteAPrewarmWaitStep_StopsEarlyWhenFramesReadyButAudioInitLatchedFailed()
    {
        // 已有解码帧但 XAudio2 初始化锁存失败 -> 立即结束等待，避免空转 3s 阻塞切回提交
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.StopWaiting,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: false, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: true, audioDecoderRunning: true, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 0,
                audioInitFailed: true));

        // 尚无帧且设备未就绪（即使初始化已锁存失败）-> 仍需继续等待/拉起解码以凑齐帧
        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.ContinueWait,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: true, audioDecoderRunning: true, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 0,
                audioInitFailed: true));

        Assert.Equal(
            FlyleafPlayerEngine.RouteAPrewarmWaitAction.KickDemuxerAndDecoder,
            FlyleafPlayerEngine.EvaluateRouteAPrewarmWaitStep(
                framesEmpty: true, isDeviceReady: false, playerPlaying: true, wasPlaying: true,
                audioDemuxerRunning: false, audioDecoderRunning: false, demuxerOrDecoderEnded: false,
                kickCount: 0, resyncTried: false, elapsedSinceLastKickMs: 250,
                audioInitFailed: true));
    }
}
