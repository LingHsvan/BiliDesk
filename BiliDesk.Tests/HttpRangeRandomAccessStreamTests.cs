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

    [Theory]
    [InlineData(uint.MaxValue, uint.MaxValue, int.MaxValue)]
    [InlineData(0x8000_0000u, 0x9000_0000u, int.MaxValue)]
    [InlineData(4096u, 0x8000_0000u, 4096)]
    [InlineData(0u, 1024u, 0)]
    public void ComputeReadTarget_ClampsUnsignedValuesAbove2GiBToIntMaxValue(uint count, uint capacity, int expected)
    {
        Assert.Equal(expected, HttpRangeRandomAccessStream.ComputeReadTarget(count, capacity));
    }

    [Fact]
    public void CreateRequest_SafelyHandlesInvalidOrEmptyReferrer()
    {
        var uri = new Uri("https://cdn.example/dolby.m4s");

        using var badRef = HttpRangeRandomAccessStream.CreateRequest(uri, "not-a-valid-uri", "TestAgent/1.0", 0, 1023);
        Assert.Null(badRef.Headers.Referrer);

        using var emptyRef = HttpRangeRandomAccessStream.CreateRequest(uri, "   ", "TestAgent/1.0", 0, 1023);
        Assert.Null(emptyRef.Headers.Referrer);

        using var goodRef = HttpRangeRandomAccessStream.CreateRequest(uri, "https://www.bilibili.com/", "TestAgent/1.0", 0, 1023);
        Assert.Equal(new Uri("https://www.bilibili.com/"), goodRef.Headers.Referrer);
    }

    [Fact]
    public async Task FetchChunkAsync_Rejects206WithMismatchedTotalLength()
    {
        var payload = MakePayload(20_000);
        int calls = 0;
        var handler = new CustomResponseHandler((_, _) =>
        {
            calls++;
            var from = calls == 1 ? 0 : 8192;
            var total = calls == 1 ? payload.Length : payload.Length + 4096;
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload.AsSpan(from, 4096).ToArray()),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + 4095, total);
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

    [Fact]
    public async Task FetchChunkAsync_Rejects200OkAtZeroWithMismatchedContentLength()
    {
        var payload = MakePayload(20_000);
        int calls = 0;
        var handler = new CustomResponseHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[..4096]),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4095, payload.Length);
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(resp);
            }
            if (calls == 2)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload.AsSpan(8192, 4096).ToArray()),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(8192, 12287, payload.Length);
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(resp);
            }

            // 回到 0 偏移后返回 200 OK 但 Content-Length 与初始流总长不一致
            var bad = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload[..10_000]),
            };
            bad.Content.Headers.ContentLength = 10_000;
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
        var buf1 = new Windows.Storage.Streams.Buffer(256);
        await stream.ReadAsync(buf1, 256, InputStreamOptions.None).AsTask();

        stream.Seek(0);
        var buf2 = new Windows.Storage.Streams.Buffer(256);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stream.ReadAsync(buf2, 256, InputStreamOptions.None).AsTask());
    }

    private sealed class PartialFailingStream(byte[] prefix, Exception failure) : System.IO.Stream
    {
        private bool _sentPrefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                int len = Math.Min(prefix.Length, buffer.Length);
                prefix.AsSpan(0, len).CopyTo(buffer.Span);
                return ValueTask.FromResult(len);
            }
            return ValueTask.FromException<int>(failure);
        }
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PartialFailingContent(byte[] prefix, Exception failure) : HttpContent
    {
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context)
            => throw new NotSupportedException();
        protected override Task<System.IO.Stream> CreateContentReadStreamAsync()
            => Task.FromResult<System.IO.Stream>(new PartialFailingStream(prefix, failure));
        protected override bool TryComputeLength(out long length)
        {
            length = 4096;
            return true;
        }
    }

    [Fact]
    public async Task FetchChunkAsync_PartialReadFailureOrCancel_DoesNotCorruptExistingCache()
    {
        var payload = MakePayload(20_000);
        int zeroOffsetRequests = 0;
        bool failWithCancel = false;
        var handler = new CustomResponseHandler((req, _) =>
        {
            long from = req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            if (from == 0)
            {
                zeroOffsetRequests++;
                var ok = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[..4096]),
                };
                ok.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4095, payload.Length);
                ok.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(ok);
            }

            // 故意写入与原区间完全不同的字节后在中途抛 IOException / OperationCanceledException
            var dirtyPrefix = Enumerable.Repeat((byte)0xEE, 512).ToArray();
            Exception ex = failWithCancel
                ? new OperationCanceledException("simulated mid-stream cancel")
                : new System.IO.IOException("simulated mid-stream io error");
            var failing = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new PartialFailingContent(dirtyPrefix, ex),
            };
            failing.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + 4095, payload.Length);
            failing.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            return Task.FromResult(failing);
        });

        using var stream = await HttpRangeRandomAccessStream.OpenAsync(
            new Uri("https://cdn.example/dolby.m4s"),
            "https://www.bilibili.com/",
            "TestAgent/1.0",
            chunkSize: 4096,
            handler: handler);
        Assert.Equal(1, zeroOffsetRequests);

        // 1) 中途 IOException：回读旧区间 [0..1024) 必须命中完整未污染缓存，无二次回源
        stream.Seek(8192);
        var bufFail = new Windows.Storage.Streams.Buffer(1024);
        await Assert.ThrowsAsync<System.IO.IOException>(() =>
            stream.ReadAsync(bufFail, 1024, InputStreamOptions.None).AsTask());

        stream.Seek(0);
        var bufCheck1 = new Windows.Storage.Streams.Buffer(1024);
        var res1 = await stream.ReadAsync(bufCheck1, 1024, InputStreamOptions.None).AsTask();
        Assert.Equal(1024u, res1.Length);
        Assert.Equal(payload.AsSpan(0, 1024).ToArray(), res1.ToArray());
        Assert.Equal(1, zeroOffsetRequests);

        // 2) 中途取消：回读旧区间 [0..1024) 仍须完整无损，无二次回源
        failWithCancel = true;
        stream.Seek(8192);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            stream.ReadAsync(bufFail, 1024, InputStreamOptions.None).AsTask());

        stream.Seek(0);
        var bufCheck2 = new Windows.Storage.Streams.Buffer(1024);
        var res2 = await stream.ReadAsync(bufCheck2, 1024, InputStreamOptions.None).AsTask();
        Assert.Equal(1024u, res2.Length);
        Assert.Equal(payload.AsSpan(0, 1024).ToArray(), res2.ToArray());
        Assert.Equal(1, zeroOffsetRequests);
    }
}
