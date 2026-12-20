using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 面向 WinRT MediaSource.CreateFromStream 的 HTTP Range 随机访问流。
/// 每次回源均携带 B 站 Referer 与 User-Agent，并实现 CloneStream() / GetInputStreamAt()
/// 以满足 Media Foundation fMP4（.m4s）字节流探测与 Seek 需求（替代不适用于裸 .m4s 的 AdaptiveMediaSource）。
/// </summary>
public sealed class HttpRangeRandomAccessStream : IRandomAccessStreamWithContentType
{
    private const int DefaultChunkSize = 256 * 1024;
    private const int InitialProbeBytes = 64 * 1024;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Uri _uri;
    private readonly string _referrer;
    private readonly string _userAgent;
    private readonly string _contentType;
    private readonly ulong _size;
    private readonly int _chunkSize;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly object _posGate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private byte[] _cacheBuffer = Array.Empty<byte>();
    private ulong _cacheStart;
    private int _cacheLength;
    private ulong _position;
    private long _seekEpoch;
    private int _state;
    private int _activeOps = 1;

    private HttpRangeRandomAccessStream(
        HttpClient httpClient,
        bool ownsHttpClient,
        Uri uri,
        string referrer,
        string userAgent,
        string contentType,
        ulong size,
        int chunkSize,
        ulong initialPosition,
        byte[]? initialBuffer = null,
        int initialBufferLength = 0)
    {
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _uri = uri;
        _referrer = referrer;
        _userAgent = userAgent;
        _contentType = contentType;
        _size = size;
        _chunkSize = Math.Max(4096, chunkSize);
        _position = Math.Min(initialPosition, size);
        if (initialBuffer != null && initialBufferLength > 0)
        {
            _cacheBuffer = initialBuffer;
            _cacheStart = 0;
            _cacheLength = initialBufferLength;
        }
    }

    public static async Task<HttpRangeRandomAccessStream> OpenAsync(
        Uri uri,
        string referrer,
        string userAgent,
        string contentType = "audio/mp4",
        int chunkSize = DefaultChunkSize,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);

        var effRef = string.IsNullOrWhiteSpace(referrer) ? FlyleafOptionsBuilder.DefaultReferrer : referrer.Trim();
        var effUa = string.IsNullOrWhiteSpace(userAgent) ? FlyleafOptionsBuilder.DefaultUserAgent : userAgent.Trim();
        var effType = string.IsNullOrWhiteSpace(contentType) ? "audio/mp4" : contentType.Trim();
        var effChunk = Math.Max(4096, chunkSize);

        HttpClient? httpClient = null;
        bool ownsClient = true;
        try
        {
            if (handler != null)
            {
                httpClient = new HttpClient(handler, disposeHandler: false);
            }
            else
            {
                var clientHandler = new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.None,
                    AllowAutoRedirect = true,
                };
                httpClient = new HttpClient(clientHandler, disposeHandler: true);
            }

            long initialEnd = Math.Min(effChunk - 1, InitialProbeBytes - 1);
            using var req = CreateRequest(uri, effRef, effUa, 0, initialEnd);
            using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            ulong totalSize;
            if (resp.Content.Headers.ContentRange?.Length is long crLen && crLen > 0)
                totalSize = (ulong)crLen;
            else if (resp.Content.Headers.ContentLength is long clLen && clLen > 0)
                totalSize = (ulong)clLen;
            else
                throw new InvalidOperationException("无法确定音频流总长度（服务端未返回 Content-Range 或 Content-Length）");

            var prefetch = new byte[Math.Min(effChunk, (int)Math.Min(totalSize, (ulong)effChunk))];
            int prefetched = 0;
            using (var body = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                while (prefetched < prefetch.Length)
                {
                    int n = await body.ReadAsync(prefetch.AsMemory(prefetched, prefetch.Length - prefetched), cancellationToken)
                        .ConfigureAwait(false);
                    if (n <= 0) break;
                    prefetched += n;
                }
            }

            var result = new HttpRangeRandomAccessStream(
                httpClient,
                ownsClient,
                uri,
                effRef,
                effUa,
                effType,
                totalSize,
                effChunk,
                initialPosition: 0,
                initialBuffer: prefetch,
                initialBufferLength: prefetched);
            httpClient = null;
            return result;
        }
        finally
        {
            httpClient?.Dispose();
        }
    }

    public string ContentType => _contentType;
    public bool CanRead => Volatile.Read(ref _state) == 0;
    public bool CanWrite => false;

    public ulong Position
    {
        get
        {
            lock (_posGate) return _position;
        }
    }

    public ulong Size
    {
        get => _size;
        set => throw new NotSupportedException("HttpRangeRandomAccessStream 为只读流。");
    }

    public void Seek(ulong position)
    {
        ThrowIfDisposed();
        lock (_posGate)
        {
            _position = position <= _size ? position : _size;
            _seekEpoch++;
        }
    }

    public IRandomAccessStream CloneStream()
    {
        ThrowIfDisposed();
        return new HttpRangeRandomAccessStream(
            _httpClient,
            ownsHttpClient: false,
            _uri,
            _referrer,
            _userAgent,
            _contentType,
            _size,
            _chunkSize,
            initialPosition: 0);
    }

    public IInputStream GetInputStreamAt(ulong position)
    {
        ThrowIfDisposed();
        var clone = new HttpRangeRandomAccessStream(
            _httpClient,
            ownsHttpClient: false,
            _uri,
            _referrer,
            _userAgent,
            _contentType,
            _size,
            _chunkSize,
            initialPosition: Math.Min(position, _size));
        return clone;
    }

    public IOutputStream GetOutputStreamAt(ulong position)
        => throw new NotSupportedException("HttpRangeRandomAccessStream 为只读流。");

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
        => AsyncInfo.Run<IBuffer, uint>((ct, progress) => ReadCoreAsync(buffer, count, options, progress, ct));

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer)
        => throw new NotSupportedException("HttpRangeRandomAccessStream 为只读流。");

    public IAsyncOperation<bool> FlushAsync()
        => AsyncInfo.Run<bool>(_ => Task.FromResult(true));

    private async Task<IBuffer> ReadCoreAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options,
        IProgress<uint> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (!TryBeginOperation())
            throw new ObjectDisposedException(nameof(HttpRangeRandomAccessStream));

        try
        {
            int target = (int)Math.Min(count, buffer.Capacity);
            if (target <= 0)
            {
                buffer.Length = 0;
                return buffer;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            var ct = linkedCts.Token;

            await _ioGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();

                ulong readPos;
                long startEpoch;
                lock (_posGate)
                {
                    readPos = _position;
                    startEpoch = _seekEpoch;
                }

                if (readPos >= _size)
                {
                    buffer.Length = 0;
                    return buffer;
                }

                int maxAvailable = (int)Math.Min((ulong)target, _size - readPos);
                var temp = new byte[maxAvailable];
                int totalRead = 0;
                bool allowPartial = options.HasFlag(InputStreamOptions.Partial);

                while (totalRead < maxAvailable && readPos < _size)
                {
                    if (!HasCachedByte(readPos))
                    {
                        await FetchChunkAsync(readPos, ct).ConfigureAwait(false);
                        if (_cacheLength == 0 || !HasCachedByte(readPos))
                            break;
                    }

                    int cacheOffset = checked((int)(readPos - _cacheStart));
                    int copyLen = Math.Min(maxAvailable - totalRead, _cacheLength - cacheOffset);
                    if (copyLen <= 0)
                        break;

                    System.Buffer.BlockCopy(_cacheBuffer, cacheOffset, temp, totalRead, copyLen);
                    readPos += (ulong)copyLen;
                    totalRead += copyLen;

                    if (allowPartial && totalRead > 0)
                        break;
                }

                lock (_posGate)
                {
                    if (_seekEpoch == startEpoch)
                        _position = readPos;
                }

                if (totalRead > 0)
                {
                    WindowsRuntimeBufferExtensions.CopyTo(temp, 0, buffer, 0, totalRead);
                    buffer.Length = (uint)totalRead;
                    progress.Report((uint)totalRead);
                }
                else
                {
                    buffer.Length = 0;
                }

                return buffer;
            }
            finally
            {
                _ioGate.Release();
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private bool HasCachedByte(ulong position)
        => _cacheLength > 0 && position >= _cacheStart && position < _cacheStart + (ulong)_cacheLength;

    private async Task FetchChunkAsync(ulong start, CancellationToken cancellationToken)
    {
        if (start >= _size)
        {
            _cacheLength = 0;
            return;
        }

        long from = checked((long)start);
        long to = checked((long)Math.Min(_size - 1, start + (ulong)_chunkSize - 1));
        using var req = CreateRequest(_uri, _referrer, _userAgent, from, to);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        int expected = checked((int)(to - from + 1));
        if (_cacheBuffer.Length < expected)
            _cacheBuffer = new byte[expected];

        int readTotal = 0;
        using var body = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        while (readTotal < expected)
        {
            int n = await body.ReadAsync(_cacheBuffer.AsMemory(readTotal, expected - readTotal), cancellationToken)
                .ConfigureAwait(false);
            if (n <= 0) break;
            readTotal += n;
        }

        _cacheStart = start;
        _cacheLength = readTotal;
    }

    private static HttpRequestMessage CreateRequest(Uri uri, string referrer, string userAgent, long from, long to)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Referrer = new Uri(referrer);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.Range = new RangeHeaderValue(from, to);
        return req;
    }

    private bool TryBeginOperation()
    {
        if (Volatile.Read(ref _state) != 0)
            return false;

        while (true)
        {
            int cur = Volatile.Read(ref _activeOps);
            if (cur <= 0)
                return false;

            if (Interlocked.CompareExchange(ref _activeOps, cur + 1, cur) == cur)
            {
                if (Volatile.Read(ref _state) == 0)
                    return true;
                EndOperation();
                return false;
            }
        }
    }

    private void EndOperation()
    {
        if (Interlocked.Decrement(ref _activeOps) == 0)
        {
            try { _disposeCts.Dispose(); } catch { }
            try { _ioGate.Dispose(); } catch { }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) != 0, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, 1) != 0) return;
        try { _disposeCts.Cancel(); } catch { }
        if (_ownsHttpClient)
        {
            try { _httpClient.Dispose(); } catch { }
        }
        EndOperation();
    }
}
