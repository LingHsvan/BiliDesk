using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services.Playback.Audio;
using Windows.Storage.Streams;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// HttpRangeRandomAccessStream 并发 ReadAsync / Seek / Dispose 安全回归测试。
/// </summary>
public class HttpRangeRandomAccessStreamTests
{
    private sealed class ControlledRangeHandler(
        byte[] data,
        Func<long, long, CancellationToken, Task>? beforeRespond = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? (data.Length - 1);
            to = Math.Min(to, data.Length - 1);

            if (beforeRespond != null)
                await beforeRespond(from, to, cancellationToken).ConfigureAwait(false);

            int len = (int)Math.Max(0, to - from + 1);
            var slice = new byte[len];
            Array.Copy(data, from, slice, 0, len);

            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return resp;
        }
    }

    private static byte[] MakePayload(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        return data;
    }

    [Fact]
    public async Task ConcurrentSeekBackward_DuringInFlightFetch_PreservesReadDataAndSeekPosition()
    {
        var payload = MakePayload(20_000);
        var enteredFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new ControlledRangeHandler(payload, async (from, _, ct) =>
        {
            if (from == 8192)
            {
                enteredFetch.TrySetResult();
                await releaseFetch.Task.WaitAsync(ct).ConfigureAwait(false);
            }
        });

        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        stream.Seek(8192);
        var buf = new Windows.Storage.Streams.Buffer(1024);
        var readTask = stream.ReadAsync(buf, 1024, InputStreamOptions.None).AsTask();

        await enteredFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 在 8192 回源途中并发 Seek 到更小偏移 100（修复前会导致 _position - _cacheStart 下溢/越界）
        stream.Seek(100);
        Assert.Equal(100UL, stream.Position);

        releaseFetch.SetResult();
        var readResult = await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1024u, readResult.Length);

        var actual = readResult.ToArray();
        Assert.Equal(payload.AsSpan(8192, 1024).ToArray(), actual);
        // 并发 Seek 后不得被旧读回写覆盖
        Assert.Equal(100UL, stream.Position);

        // 后续读取必须从新的 Seek 偏移 100 开始
        var buf2 = new Windows.Storage.Streams.Buffer(256);
        var readAfterSeek = await stream.ReadAsync(buf2, 256, InputStreamOptions.None).AsTask();
        Assert.Equal(payload.AsSpan(100, 256).ToArray(), readAfterSeek.ToArray());
    }

    [Fact]
    public async Task ConcurrentReadAndRandomSeek_Stress_DoesNotThrow()
    {
        var payload = MakePayload(32_768);
        var handler = new ControlledRangeHandler(payload, async (_, _, ct) =>
        {
            await Task.Delay(1, ct).ConfigureAwait(false);
        });

        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        var seeker = Task.Run(() =>
        {
            var rng = new Random(42);
            while (!cts.IsCancellationRequested)
            {
                stream.Seek((ulong)rng.Next(0, payload.Length));
                Thread.SpinWait(20);
            }
        });

        var reader = Task.Run(async () =>
        {
            var buf = new Windows.Storage.Streams.Buffer(512);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await stream.ReadAsync(buf, 512, InputStreamOptions.None).AsTask(cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }
            }
        });

        await Task.WhenAll(seeker, reader);
    }

    [Fact]
    public async Task Dispose_DuringInFlightRead_CancelsCleanlyWithoutObjectDisposedFromSemaphore()
    {
        var payload = MakePayload(20_000);
        var enteredFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new ControlledRangeHandler(payload, async (from, _, ct) =>
        {
            if (from == 8192)
            {
                enteredFetch.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
        });

        var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        stream.Seek(8192);
        var buf = new Windows.Storage.Streams.Buffer(1024);
        var readTask = stream.ReadAsync(buf, 1024, InputStreamOptions.None).AsTask();

        await enteredFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stream.Dispose();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => readTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(
            ex is OperationCanceledException or TaskCanceledException,
            $"预期取消异常，实际抛出 {ex.GetType().FullName}: {ex.Message}");
    }

    private sealed class CustomResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    [Fact]
    public async Task ParentDispose_DoesNotBreakActiveCloneStream()
    {
        var payload = MakePayload(16_384);
        var handler = new ControlledRangeHandler(payload);

        var parent = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        using var clone = parent.CloneStream();
        parent.Dispose();

        clone.Seek(8192);
        var buf = new Windows.Storage.Streams.Buffer(1024);
        var readResult = await clone.ReadAsync(buf, 1024, InputStreamOptions.None).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1024u, readResult.Length);
        Assert.Equal(payload.AsSpan(8192, 1024).ToArray(), readResult.ToArray());
    }

    [Fact]
    public async Task OpenAsync_Rejects206WithWildcardTotalLength()
    {
        var handler = new CustomResponseHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[65536]),
            };
            resp.Content.Headers.ContentLength = 65536;
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            // Content-Range: bytes 0-65535/*（无总长）
            resp.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-65535/*");
            return Task.FromResult(resp);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpRangeRandomAccessStream.OpenAsync(
                new Uri("https://cdn.example/dolby.m4s"),
                "https://www.bilibili.com/",
                "TestAgent/1.0",
                handler: handler));
    }

    [Fact]
    public async Task OpenAsync_Rejects200OkResponse()
    {
        var handler = new CustomResponseHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(MakePayload(8192)),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return Task.FromResult(resp);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpRangeRandomAccessStream.OpenAsync(
                new Uri("https://cdn.example/dolby.m4s"),
                "https://www.bilibili.com/",
                "TestAgent/1.0",
                handler: handler));
    }

    [Fact]
    public async Task FetchChunkAsync_Rejects200OkForNonZeroOffset()
    {
        var payload = MakePayload(20_000);
        int calls = 0;
        var handler = new CustomResponseHandler((req, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var slice = payload[..4096];
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4095, payload.Length);
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(resp);
            }

            // 非首段错误返回 200 OK：必须拒绝而非静默写入错误偏移
            var bad = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            bad.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return Task.FromResult(bad);
        });

        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        stream.Seek(8192);
        var buf = new Windows.Storage.Streams.Buffer(512);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stream.ReadAsync(buf, 512, InputStreamOptions.None).AsTask());
    }

    [Fact]
    public async Task FetchChunkAsync_Rejects206WithMismatchedFrom()
    {
        var payload = MakePayload(20_000);
        int calls = 0;
        var handler = new CustomResponseHandler((_, _) =>
        {
            calls++;
            var slice = payload[..4096];
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice),
            };
            // 第 2 次请求偏移 8192，但服务端错误返回 from=0
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4095, payload.Length);
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return Task.FromResult(resp);
        });

        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);

        stream.Seek(8192);
        var buf = new Windows.Storage.Streams.Buffer(512);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stream.ReadAsync(buf, 512, InputStreamOptions.None).AsTask());
    }
}
