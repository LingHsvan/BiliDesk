using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services;
using BiliDesk.Services.Playback.Audio;
using Xunit;

namespace BiliDesk.Tests;

public class Fmp4MfraSynthesizerTests
{
    private static byte[] MakeBox(ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        type.CopyTo(box.AsSpan(4, 4));
        body.CopyTo(box.AsSpan(8));
        return box;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int len = 0;
        foreach (var p in parts) len += p.Length;
        var buf = new byte[len];
        int off = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, off, p.Length);
            off += p.Length;
        }
        return buf;
    }

    private static byte[] BuildTkhd(byte version, uint trackId)
    {
        int len = version == 0 ? 16 : 24;
        var body = new byte[len];
        body[0] = version;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(version == 0 ? 12 : 20, 4), trackId);
        return MakeBox("tkhd"u8, body);
    }

    private static byte[] BuildMdhd(byte version, uint timescale)
    {
        int len = version == 0 ? 16 : 24;
        var body = new byte[len];
        body[0] = version;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(version == 0 ? 12 : 20, 4), timescale);
        return MakeBox("mdhd"u8, body);
    }

    private static byte[] BuildHdlr(ReadOnlySpan<byte> handlerType)
    {
        var body = new byte[12];
        handlerType.CopyTo(body.AsSpan(8, 4));
        return MakeBox("hdlr"u8, body);
    }

    private static byte[] BuildSidx(
        byte version,
        uint referenceId,
        uint timescale,
        ulong earliestPts,
        ulong firstOffset,
        (uint RefWord, uint Duration)[] entries)
    {
        int len = 12 + (version == 0 ? 8 : 16) + 4 + entries.Length * 12;
        var body = new byte[len];
        int p = 0;
        body[p] = version;
        p += 4;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p, 4), referenceId);
        p += 4;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p, 4), timescale);
        p += 4;
        if (version == 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p, 4), (uint)earliestPts);
            p += 4;
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p, 4), (uint)firstOffset);
            p += 4;
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(p, 8), earliestPts);
            p += 8;
            BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(p, 8), firstOffset);
            p += 8;
        }
        p += 2; // reserved
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(p, 2), (ushort)entries.Length);
        p += 2;
        foreach (var (refWord, duration) in entries)
        {
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p, 4), refWord);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p + 4, 4), duration);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(p + 8, 4), 0x9000_0000u);
            p += 12;
        }
        return MakeBox("sidx"u8, body);
    }

    private static (byte[] Init, long OrigTotal) BuildSyntheticAudioFmp4(
        byte sidxVersion = 0,
        byte tkhdVersion = 0,
        byte mdhdVersion = 0,
        uint trackId = 1,
        uint sidxRefId = 1,
        uint mdhdTimescale = 48_000,
        uint sidxTimescale = 48_000,
        ReadOnlySpan<byte> handler = default,
        bool includeMvex = true,
        bool secondTrack = false,
        ulong earliestPts = 0,
        ulong firstOffset = 0,
        (uint RefWord, uint Duration)[]? refs = null,
        long trailingExtraBytes = 0)
    {
        var effHandler = handler.Length == 4 ? handler : "soun"u8;
        var ftyp = MakeBox("ftyp"u8, "dash\0\0\0\0"u8);
        var mdia = MakeBox("mdia"u8, Concat(BuildMdhd(mdhdVersion, mdhdTimescale), BuildHdlr(effHandler)));
        var trak = MakeBox("trak"u8, Concat(BuildTkhd(tkhdVersion, trackId), mdia));
        var mvex = includeMvex ? MakeBox("mvex"u8, Array.Empty<byte>()) : Array.Empty<byte>();
        var trak2 = secondTrack ? MakeBox("trak"u8, Concat(BuildTkhd(0, 2), MakeBox("mdia"u8, Concat(BuildMdhd(0, 48_000), BuildHdlr("soun"u8))))) : Array.Empty<byte>();
        var moov = MakeBox("moov"u8, Concat(trak, trak2, mvex));
        var effRefs = refs ?? new[] { (1_000u, 240_000u), (2_000u, 240_000u), (1_500u, 120_000u) };
        var sidx = BuildSidx(sidxVersion, sidxRefId, sidxTimescale, earliestPts, firstOffset, effRefs);
        var init = Concat(ftyp, moov, sidx);

        long bodySum = 0;
        foreach (var (refWord, _) in effRefs)
            bodySum += refWord & 0x7FFF_FFFFu;
        long origTotal = init.Length + (long)firstOffset + bodySum + trailingExtraBytes;
        return (init, origTotal);
    }

    [Theory]
    [InlineData(0, 0, 0, 48_000u, 48_000u, 0UL, 0UL)]
    [InlineData(1, 1, 1, 48_000u, 24_000u, 100UL, 16UL)]
    public void TryBuildFromHead_SynthesizesValidMfraAndMfro(
        byte sidxVersion,
        byte tkhdVersion,
        byte mdhdVersion,
        uint mdhdTimescale,
        uint sidxTimescale,
        ulong earliestPts,
        ulong firstOffset)
    {
        var refs = new[] { (10_000u, 24_000u), (12_000u, 48_000u), (8_000u, 24_000u) };
        var (init, origTotal) = BuildSyntheticAudioFmp4(
            sidxVersion: sidxVersion,
            tkhdVersion: tkhdVersion,
            mdhdVersion: mdhdVersion,
            trackId: 7,
            sidxRefId: 7,
            mdhdTimescale: mdhdTimescale,
            sidxTimescale: sidxTimescale,
            earliestPts: earliestPts,
            firstOffset: firstOffset,
            refs: refs);

        Assert.True(Fmp4MfraSynthesizer.TryBuildFromHead(init, origTotal, out var mfra));
        Assert.NotNull(mfra);

        int expectedSize = 8 + (24 + refs.Length * 19) + 16;
        Assert.Equal(expectedSize, mfra!.Length);
        Assert.Equal((uint)expectedSize, BinaryPrimitives.ReadUInt32BigEndian(mfra.AsSpan(0, 4)));
        Assert.Equal("mfra", Encoding.ASCII.GetString(mfra, 4, 4));
        Assert.Equal("tfra", Encoding.ASCII.GetString(mfra, 12, 4));
        Assert.Equal(1, mfra[16]); // tfra version 1
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32BigEndian(mfra.AsSpan(20, 4)));
        Assert.Equal((uint)refs.Length, BinaryPrimitives.ReadUInt32BigEndian(mfra.AsSpan(28, 4)));

        ulong expectedBaseOff = (ulong)init.Length + firstOffset;
        ulong scale = mdhdTimescale / sidxTimescale;

        // 条目 0
        Assert.Equal(earliestPts * scale, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(32, 8)));
        Assert.Equal(expectedBaseOff, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(40, 8)));
        Assert.Equal(1, mfra[48]);
        Assert.Equal(1, mfra[49]);
        Assert.Equal(1, mfra[50]);

        // 条目 1
        Assert.Equal((earliestPts + 24_000UL) * scale, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(51, 8)));
        Assert.Equal(expectedBaseOff + 10_000UL, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(59, 8)));

        // 条目 2
        Assert.Equal((earliestPts + 72_000UL) * scale, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(70, 8)));
        Assert.Equal(expectedBaseOff + 22_000UL, BinaryPrimitives.ReadUInt64BigEndian(mfra.AsSpan(78, 8)));

        // 尾部 mfro
        int mfroPos = mfra.Length - 16;
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32BigEndian(mfra.AsSpan(mfroPos, 4)));
        Assert.Equal("mfro", Encoding.ASCII.GetString(mfra, mfroPos + 4, 4));
        Assert.Equal((uint)expectedSize, BinaryPrimitives.ReadUInt32BigEndian(mfra.AsSpan(mfroPos + 12, 4)));
    }

    [Fact]
    public void TryBuildFromHead_RejectsUnsupportedOrExistingMfraLayouts()
    {
        // 视频轨拒绝
        var (vidInit, vidTotal) = BuildSyntheticAudioFmp4(handler: "vide"u8);
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(vidInit, vidTotal, out _));

        // 无 mvex（非 fMP4）拒绝
        var (noMvex, noMvexTotal) = BuildSyntheticAudioFmp4(includeMvex: false);
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(noMvex, noMvexTotal, out _));

        // 多轨拒绝
        var (twoTrak, twoTrakTotal) = BuildSyntheticAudioFmp4(secondTrack: true);
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(twoTrak, twoTrakTotal, out _));

        // reference_ID 与 track_id 不一致拒绝
        var (mismatch, mismatchTotal) = BuildSyntheticAudioFmp4(trackId: 1, sidxRefId: 2);
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(mismatch, mismatchTotal, out _));

        // 文件尾部有额外字节（如已有 mfra）拒绝
        var (trailing, trailingTotal) = BuildSyntheticAudioFmp4(trailingExtraBytes: 64);
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(trailing, trailingTotal, out _));

        // 级联子 sidx (reference_type = 1) 拒绝
        var (chained, chainedTotal) = BuildSyntheticAudioFmp4(refs: new[] { (0x8000_0400u, 240_000u) });
        Assert.False(Fmp4MfraSynthesizer.TryBuildFromHead(chained, chainedTotal, out _));
    }

    [Fact]
    public void TryGetRequiredHeaderBytes_ReportsTruncatedSidxWithinLimit()
    {
        var entries = new (uint RefWord, uint Duration)[6000]; // sidx ~72KB > InitialProbeBytes(64KB)
        for (int i = 0; i < entries.Length; i++) entries[i] = (100u, 1_000u);
        var (init, origTotal) = BuildSyntheticAudioFmp4(refs: entries);

        Assert.True(init.Length > Fmp4MfraSynthesizer.InitialProbeBytes);
        Assert.True(Fmp4MfraSynthesizer.TryGetRequiredHeaderBytes(
            init.AsSpan(0, Fmp4MfraSynthesizer.InitialProbeBytes), origTotal, out var needed));
        Assert.Equal(init.Length, needed);
        Assert.True(Fmp4MfraSynthesizer.TryBuildFromHead(init, origTotal, out var mfra));
        Assert.NotNull(mfra);
    }

    [Fact]
    public async Task PlaybackCacheProxy_RegisterAudio_ServesVirtualMfraTailWithoutCorruptingRangeSemantics()
    {
        var refs = new[] { (1_000u, 240_000u), (2_000u, 240_000u) };
        var (init, origTotal) = BuildSyntheticAudioFmp4(refs: refs);
        var payload = new byte[origTotal];
        Buffer.BlockCopy(init, 0, payload, 0, init.Length);
        for (int i = init.Length; i < payload.Length; i++)
            payload[i] = (byte)(i * 17 + 3);

        Assert.True(Fmp4MfraSynthesizer.TryBuildFromHead(init, origTotal, out var expectedMfra));
        long expectedVirtualTotal = origTotal + expectedMfra!.Length;

        using var origin = new RangeOrigin(payload);
        Assert.True(PlaybackCacheService.Instance.EnsureStarted());
        using var session = PlaybackCacheService.Instance.CreateSession()!;
        var audioProxyUrl = session.RegisterAudio(origin.Url)!;
        var plainProxyUrl = session.Register(origin.Url + "?plain=1")!;

        using var http = new HttpClient();

        // 1) HEAD 返回含虚拟 mfra 的总长度
        using (var headReq = new HttpRequestMessage(HttpMethod.Head, audioProxyUrl))
        using (var headResp = await http.SendAsync(headReq))
        {
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(expectedVirtualTotal, headResp.Content.Headers.ContentLength);
        }

        // 2) 头部探针已顺带写缓存：读前 64 字节不额外回源
        var reqsAfterHead = Volatile.Read(ref origin.Requests);
        var (headStatus, headBytes) = await GetRangeAsync(http, audioProxyUrl, 0, 63);
        Assert.Equal(HttpStatusCode.PartialContent, headStatus);
        Assert.Equal(payload.AsSpan(0, 64).ToArray(), headBytes);
        Assert.Equal(reqsAfterHead, Volatile.Read(ref origin.Requests));

        // 3) 跨边界读取真实尾字节 + 虚拟 mfra（模拟 Media Foundation 读取 mfro/mfra）
        long spanStart = origTotal - 32;
        var (spanStatus, spanBytes) = await GetRangeAsync(http, audioProxyUrl, spanStart, expectedVirtualTotal - 1);
        Assert.Equal(HttpStatusCode.PartialContent, spanStatus);
        Assert.Equal(32 + expectedMfra.Length, spanBytes.Length);
        Assert.Equal(payload.AsSpan((int)spanStart, 32).ToArray(), spanBytes.AsSpan(0, 32).ToArray());
        Assert.Equal(expectedMfra, spanBytes.AsSpan(32).ToArray());

        // 4) 纯虚拟 mfra 区间直出内存，不触发回源
        var reqsBeforeVirtual = Volatile.Read(ref origin.Requests);
        var (virtStatus, virtBytes) = await GetRangeAsync(http, audioProxyUrl, origTotal, expectedVirtualTotal - 1);
        Assert.Equal(HttpStatusCode.PartialContent, virtStatus);
        Assert.Equal(expectedMfra, virtBytes);
        Assert.Equal(reqsBeforeVirtual, Volatile.Read(ref origin.Requests));

        // 5) 越界 Range 返回 416，且 Content-Range 总长为 virtualTotal
        using (var oobReq = new HttpRequestMessage(HttpMethod.Get, audioProxyUrl))
        {
            oobReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(expectedVirtualTotal, null);
            using var oobResp = await http.SendAsync(oobReq);
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, oobResp.StatusCode);
            Assert.Equal(expectedVirtualTotal, oobResp.Content.Headers.ContentRange?.Length);
        }

        // 6) 普通 Register 不合成 mfra，保持原始总长
        using (var plainHead = new HttpRequestMessage(HttpMethod.Head, plainProxyUrl))
        using (var plainResp = await http.SendAsync(plainHead))
        {
            Assert.Equal(HttpStatusCode.OK, plainResp.StatusCode);
            Assert.Equal(origTotal, plainResp.Content.Headers.ContentLength);
        }
    }

    private static async Task<(HttpStatusCode Status, byte[] Data)> GetRangeAsync(
        HttpClient http, string url, long start, long end)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
        using var resp = await http.SendAsync(req);
        var data = await resp.Content.ReadAsByteArrayAsync();
        return (resp.StatusCode, data);
    }

    private sealed class RangeOrigin : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _data;
        private readonly Task _loop;
        public string Url { get; }
        public int Requests;

        public RangeOrigin(byte[] data)
        {
            _data = data;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/audio.m4s";
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => Handle(client));
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var ns = client.GetStream();
                    var sb = new StringBuilder();
                    var buf = new byte[4096];
                    while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = ns.Read(buf, 0, buf.Length);
                        if (n <= 0) return;
                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                    }
                    Interlocked.Increment(ref Requests);

                    long start = 0, end = _data.Length - 1;
                    var hasRange = false;
                    foreach (var line in sb.ToString().Split("\r\n"))
                    {
                        if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                        var spec = line.Substring("Range:".Length).Trim();
                        if (spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            spec = spec.Substring("bytes=".Length);
                        var dash = spec.IndexOf('-');
                        if (dash < 0) continue;
                        hasRange = true;
                        long.TryParse(spec.AsSpan(0, dash), out start);
                        var right = spec.Substring(dash + 1);
                        end = right.Length > 0 && long.TryParse(right, out var e)
                            ? Math.Min(e, _data.Length - 1)
                            : _data.Length - 1;
                    }

                    if (start > end || start >= _data.Length)
                    {
                        var oob = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{_data.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        ns.Write(oob, 0, oob.Length);
                        return;
                    }

                    var len = (int)(end - start + 1);
                    var head = new StringBuilder();
                    head.Append(hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    if (hasRange) head.Append($"Content-Range: bytes {start}-{end}/{_data.Length}\r\n");
                    head.Append("Content-Type: audio/mp4\r\n");
                    head.Append($"Content-Length: {len}\r\nConnection: close\r\n\r\n");
                    var headBytes = Encoding.ASCII.GetBytes(head.ToString());
                    ns.Write(headBytes, 0, headBytes.Length);
                    ns.Write(_data, (int)start, len);
                    ns.Flush();
                }
                catch { }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(1000); } catch { }
        }
    }
}
