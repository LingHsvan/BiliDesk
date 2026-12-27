using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace BiliDesk.Services.Playback;

/// <summary>
/// Route A 音轨切换前的轻量非阻塞 HTTP 预热器：
/// 在仍持有旧音轨出声期间提前拉取初始化段（ftyp/moov/sidx）以及目标播放点附近分片，
/// 让本地 PlaybackCacheService 或远端连接池提前就绪，压缩停声切轨空窗。
/// </summary>
internal static class RouteAAudioPrewarmer
{
    internal const int InitSegmentBytes = 128 * 1024;
    internal const int RemoteWarmBytes = 64 * 1024;
    internal const int MinTargetWindowBytes = 64 * 1024;
    internal const int MaxTargetWindowBytes = 512 * 1024;
    internal const int DefaultTargetWindowBytes = 384 * 1024;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1200);

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// 从 fMP4 初始化字节中解析顶层 <c>sidx</c> box（支持 v0/v1），定位 <paramref name="targetSeconds"/>
    /// 对应分片的字节区间（窗口大小夹取在 64KB..512KB）。
    /// </summary>
    internal static bool TryFindSidxByteRange(
        ReadOnlySpan<byte> initBytes,
        double targetSeconds,
        out long rangeStart,
        out long rangeEndInclusive)
    {
        rangeStart = 0;
        rangeEndInclusive = 0;
        if (initBytes.Length < 24 || !double.IsFinite(targetSeconds))
            return false;

        int pos = 0;
        while (pos + 8 <= initBytes.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = initBytes.Slice(pos + 4, 4);
            long headerSize = 8;
            long boxSize = size32;

            if (size32 == 1)
            {
                if (pos + 16 > initBytes.Length)
                    break;
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(initBytes.Slice(pos + 8, 8));
                if (large > long.MaxValue)
                    break;
                boxSize = (long)large;
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                boxSize = initBytes.Length - pos;
            }

            if (boxSize < headerSize || boxSize > initBytes.Length - pos)
                break;

            if (type.SequenceEqual("sidx"u8))
            {
                int p = pos + (int)headerSize;
                int boxEnd = pos + (int)boxSize;
                long sidxEnd = boxEnd;
                if (p + 12 > boxEnd)
                    return false;

                byte version = initBytes[p];
                p += 8; // version(1) + flags(3) + reference_ID(4)
                uint timescale = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(p, 4));
                p += 4;
                if (timescale == 0)
                    return false;

                ulong earliestPts;
                ulong firstOffset;
                if (version == 0)
                {
                    if (p + 8 > boxEnd)
                        return false;
                    earliestPts = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(p, 4));
                    p += 4;
                    firstOffset = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(p, 4));
                    p += 4;
                }
                else if (version == 1)
                {
                    if (p + 16 > boxEnd)
                        return false;
                    earliestPts = BinaryPrimitives.ReadUInt64BigEndian(initBytes.Slice(p, 8));
                    p += 8;
                    firstOffset = BinaryPrimitives.ReadUInt64BigEndian(initBytes.Slice(p, 8));
                    p += 8;
                }
                else
                {
                    return false;
                }

                if (p + 4 > boxEnd)
                    return false;
                p += 2; // reserved
                ushort refCount = BinaryPrimitives.ReadUInt16BigEndian(initBytes.Slice(p, 2));
                p += 2;
                if (refCount == 0)
                    return false;

                if (firstOffset > long.MaxValue - (ulong)sidxEnd)
                    return false;

                double targetPts = earliestPts + Math.Max(0, targetSeconds) * timescale;
                long segOffset = sidxEnd + (long)firstOffset;
                double curPts = earliestPts;

                for (int i = 0; i < refCount; i++)
                {
                    if (p + 12 > boxEnd)
                        return false;

                    uint refWord = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(p, 4));
                    uint subsegDuration = BinaryPrimitives.ReadUInt32BigEndian(initBytes.Slice(p + 4, 4));
                    p += 12; // ref(4) + duration(4) + SAP(4)

                    bool isSubSidx = (refWord & 0x8000_0000u) != 0;
                    uint refSize = refWord & 0x7FFF_FFFFu;
                    if (!isSubSidx)
                    {
                        double nextPts = curPts + subsegDuration;
                        if (targetPts < nextPts || i == refCount - 1)
                        {
                            long window = refSize > 0
                                ? Math.Clamp((long)refSize, MinTargetWindowBytes, MaxTargetWindowBytes)
                                : DefaultTargetWindowBytes;
                            rangeStart = segOffset;
                            rangeEndInclusive = segOffset + window - 1;
                            return true;
                        }
                        curPts = nextPts;
                    }

                    segOffset += refSize;
                }

                return false;
            }

            pos += (int)boxSize;
        }

        return false;
    }

    /// <summary>当初始化段不含 sidx 时，按总字节数与时间比例估算目标播放点附近的预热字节区间。</summary>
    internal static (long Start, long EndInclusive)? ComputeFallbackTargetRange(
        long totalBytes,
        double curSeconds,
        double durationSeconds,
        long initEndInclusive)
    {
        if (totalBytes <= initEndInclusive + 1
            || !double.IsFinite(curSeconds)
            || !double.IsFinite(durationSeconds)
            || curSeconds <= 0.5
            || durationSeconds <= 1.0)
        {
            return null;
        }

        double ratio = Math.Clamp(curSeconds / durationSeconds, 0.0, 0.98);
        long estimated = (long)(totalBytes * ratio);
        long start = Math.Max(initEndInclusive + 1, estimated - MinTargetWindowBytes);
        if (start >= totalBytes)
            return null;

        long end = Math.Min(totalBytes - 1, start + DefaultTargetWindowBytes - 1);
        return (start, end);
    }

    /// <summary>
    /// 轻量预拉初始化段；若为本地回环代理且 <paramref name="curSeconds"/> &gt; 0.2s，进一步预拉当前时间点附近分片。
    /// 任何超时或网络错误均被吞掉并返回 false，不抛出异常打断播放。
    /// </summary>
    internal static async Task<bool> PrewarmAsync(
        string url,
        string referrer,
        string userAgent,
        double curSeconds,
        double durationSeconds,
        TimeSpan timeout,
        CancellationToken ct,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(url) || ct.IsCancellationRequested)
            return false;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var client = httpClient ?? SharedHttp;
        bool isLoopback = uri.IsLoopback;
        int initLen = isLoopback ? InitSegmentBytes : RemoteWarmBytes;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        try
        {
            var (initBytes, totalBytes) = await FetchRangeBytesAsync(
                client,
                url,
                referrer,
                userAgent,
                0,
                initLen - 1,
                linkedCts.Token).ConfigureAwait(false);
            if (initBytes.Length == 0 || linkedCts.IsCancellationRequested)
                return false;

            if (isLoopback && curSeconds > 0.2)
            {
                long targetStart = -1;
                long targetEnd = -1;
                if (TryFindSidxByteRange(initBytes, curSeconds, out var sidxStart, out var sidxEnd))
                {
                    targetStart = sidxStart;
                    targetEnd = sidxEnd;
                }
                else if (ComputeFallbackTargetRange(totalBytes, curSeconds, durationSeconds, initBytes.Length - 1) is { } fallback)
                {
                    targetStart = fallback.Start;
                    targetEnd = fallback.EndInclusive;
                }

                if (totalBytes > 0 && targetEnd >= totalBytes)
                    targetEnd = totalBytes - 1;

                if (targetStart > initBytes.Length - 1 && targetStart <= targetEnd && !linkedCts.IsCancellationRequested)
                {
                    _ = await FetchRangeBytesAsync(
                        client,
                        url,
                        referrer,
                        userAgent,
                        targetStart,
                        targetEnd,
                        linkedCts.Token).ConfigureAwait(false);
                }
            }

            return !ct.IsCancellationRequested;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(byte[] Bytes, long TotalBytes)> FetchRangeBytesAsync(
        HttpClient client,
        string url,
        string referrer,
        string userAgent,
        long start,
        long endInclusive,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(referrer))
            req.Headers.TryAddWithoutValidation("Referer", referrer);
        if (!string.IsNullOrWhiteSpace(userAgent))
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        req.Headers.Range = new RangeHeaderValue(start, endInclusive);

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return (Array.Empty<byte>(), 0);

        long totalBytes = 0;
        if (resp.Content.Headers.ContentRange is { HasLength: true, Length: { } crLen })
            totalBytes = crLen;
        else if (resp.StatusCode == HttpStatusCode.OK && resp.Content.Headers.ContentLength is { } cl)
            totalBytes = cl;

        long maxRead = Math.Max(0, endInclusive - start + 1);
        using var ms = new MemoryStream(maxRead > 0 && maxRead <= MaxTargetWindowBytes ? (int)maxRead : RemoteWarmBytes);
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[16 * 1024];
        long remaining = maxRead;
        while (remaining > 0 && !ct.IsCancellationRequested)
        {
            int toRead = (int)Math.Min(buf.Length, remaining);
            int n = await src.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            ms.Write(buf, 0, n);
            remaining -= n;
        }

        return (ms.ToArray(), totalBytes);
    }
}
