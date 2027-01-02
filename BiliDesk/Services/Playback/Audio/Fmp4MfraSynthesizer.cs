using System;
using System.Buffers.Binary;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 从仅含顶层 <c>sidx</c>（缺少 <c>mfra</c>）的单音轨 fMP4（.m4s）头部合成标准 ISO BMFF
/// <c>mfra</c>（<c>tfra</c> v1 + <c>mfro</c>）索引块。
/// Windows Media Foundation 的 MP4 字节流源会忽略 <c>sidx</c>、只读取尾部 <c>mfra</c>：
/// 缺失时 Seek 会从文件头逐个 <c>moof</c> 线性发 Range 请求扫描（数秒超时）；
/// 在代理流尾部虚拟拼接合成的 <c>mfra</c> 后可一步直达目标分片。
/// </summary>
internal static class Fmp4MfraSynthesizer
{
    internal const int InitialProbeBytes = 64 * 1024;
    internal const int MaxProbeBytes = 512 * 1024;

    private readonly record struct TrackMeta(uint TrackId, uint MediaTimescale);

    /// <summary>
    /// 检查头部字节是否需要更长的连续前缀才能完整读取 <c>moov</c> 与 <c>sidx</c>。
    /// 仅当目标边界大于 <paramref name="head"/>.Length 且不超过 <see cref="MaxProbeBytes"/> 时返回 true。
    /// </summary>
    internal static bool TryGetRequiredHeaderBytes(
        ReadOnlySpan<byte> head,
        long originalTotal,
        out int requiredBytes)
    {
        requiredBytes = 0;
        if (originalTotal <= 0 || head.Length < 16)
            return false;

        int pos = 0;
        bool sawFtyp = false;
        bool sawMoov = false;
        bool hasSingleAudioTrack = false;
        bool hasMvex = false;

        while (pos + 8 <= head.Length)
        {
            if (!TryReadBoxHeader(head, pos, head.Length, out var type, out var headerSize, out var boxSize, out bool truncated))
            {
                if (truncated && boxSize > head.Length && boxSize <= MaxProbeBytes && boxSize <= originalTotal)
                {
                    if ((sawFtyp && (type.SequenceEqual("moov"u8) || (sawMoov && hasMvex && hasSingleAudioTrack && type.SequenceEqual("sidx"u8)))))
                    {
                        requiredBytes = (int)boxSize;
                        return true;
                    }
                }
                return false;
            }

            if (type.SequenceEqual("ftyp"u8))
            {
                sawFtyp = true;
            }
            else if (type.SequenceEqual("moov"u8))
            {
                if (!sawFtyp || !TryParseMoov(head.Slice(pos + headerSize, (int)boxSize - headerSize), out hasMvex, out var trackMeta))
                    return false;
                sawMoov = true;
                hasSingleAudioTrack = trackMeta.TrackId > 0 && trackMeta.MediaTimescale > 0;
                if (!hasMvex || !hasSingleAudioTrack)
                    return false;
            }
            else if (type.SequenceEqual("sidx"u8))
            {
                return false;
            }
            else if (type.SequenceEqual("moof"u8) || type.SequenceEqual("mdat"u8) || type.SequenceEqual("mfra"u8))
            {
                return false;
            }

            pos += (int)boxSize;
        }

        return false;
    }

    /// <summary>
    /// 若 <paramref name="head"/> 描述的是单音轨、无尾随额外字节且仅含单层 <c>sidx</c> 的 fMP4，
    /// 合成标准 <c>mfra</c>（<c>tfra</c> v1 + <c>mfro</c>）字节块；否则返回 false。
    /// </summary>
    internal static bool TryBuildFromHead(
        ReadOnlySpan<byte> head,
        long originalTotal,
        out byte[]? mfra)
    {
        mfra = null;
        if (originalTotal <= 0 || head.Length < 24)
            return false;

        int pos = 0;
        bool sawFtyp = false;
        bool sawMoov = false;
        bool hasMvex = false;
        TrackMeta trackMeta = default;

        while (pos + 8 <= head.Length)
        {
            if (!TryReadBoxHeader(head, pos, head.Length, out var type, out var headerSize, out var boxSize, out _))
                return false;

            int boxEnd = pos + (int)boxSize;
            if (type.SequenceEqual("ftyp"u8))
            {
                sawFtyp = true;
            }
            else if (type.SequenceEqual("moov"u8))
            {
                if (!sawFtyp || !TryParseMoov(head.Slice(pos + headerSize, (int)boxSize - headerSize), out hasMvex, out trackMeta))
                    return false;
                sawMoov = true;
                if (!hasMvex || trackMeta.TrackId == 0 || trackMeta.MediaTimescale == 0)
                    return false;
            }
            else if (type.SequenceEqual("sidx"u8))
            {
                if (!sawFtyp || !sawMoov || !hasMvex || trackMeta.TrackId == 0 || trackMeta.MediaTimescale == 0)
                    return false;
                return TryBuildFromSidx(head.Slice(pos + headerSize, (int)boxSize - headerSize), boxEnd, originalTotal, trackMeta, out mfra);
            }
            else if (type.SequenceEqual("moof"u8) || type.SequenceEqual("mdat"u8) || type.SequenceEqual("mfra"u8))
            {
                return false;
            }

            pos = boxEnd;
        }

        return false;
    }

    private static bool TryReadBoxHeader(
        ReadOnlySpan<byte> data,
        int offset,
        int limit,
        out ReadOnlySpan<byte> type,
        out int headerSize,
        out long boxSize,
        out bool truncated)
    {
        type = default;
        headerSize = 0;
        boxSize = 0;
        truncated = false;

        if (offset < 0 || offset + 8 > limit)
            return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        type = data.Slice(offset + 4, 4);
        headerSize = 8;

        if (size32 == 1)
        {
            if (offset + 16 > limit)
                return false;
            ulong large = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
            if (large < 16 || large > long.MaxValue)
                return false;
            boxSize = (long)large;
            headerSize = 16;
        }
        else if (size32 == 0)
        {
            boxSize = limit - offset;
        }
        else
        {
            if (size32 < 8)
                return false;
            boxSize = size32;
        }

        if (boxSize > limit - offset)
        {
            // 返回截至文件起始的逻辑结束偏移，便于调用方按需续读头部
            boxSize = offset <= long.MaxValue - boxSize ? offset + boxSize : long.MaxValue;
            truncated = true;
            return false;
        }

        return true;
    }

    private static bool TryParseMoov(ReadOnlySpan<byte> moovBody, out bool hasMvex, out TrackMeta trackMeta)
    {
        hasMvex = false;
        trackMeta = default;

        int totalTracks = 0;
        int audioTracks = 0;
        int pos = 0;
        while (pos + 8 <= moovBody.Length)
        {
            if (!TryReadBoxHeader(moovBody, pos, moovBody.Length, out var type, out var headerSize, out var boxSize, out _))
                return false;

            var child = moovBody.Slice(pos + headerSize, (int)boxSize - headerSize);
            if (type.SequenceEqual("mvex"u8))
            {
                hasMvex = true;
            }
            else if (type.SequenceEqual("trak"u8))
            {
                totalTracks++;
                if (totalTracks > 1)
                    return false;
                if (TryParseTrak(child, out bool isAudio, out var meta) && isAudio)
                {
                    audioTracks++;
                    trackMeta = meta;
                }
            }

            pos += (int)boxSize;
        }

        return totalTracks == 1 && audioTracks == 1 && trackMeta.TrackId > 0 && trackMeta.MediaTimescale > 0;
    }

    private static bool TryParseTrak(ReadOnlySpan<byte> trakBody, out bool isAudio, out TrackMeta meta)
    {
        isAudio = false;
        meta = default;
        uint trackId = 0;
        uint timescale = 0;

        int pos = 0;
        while (pos + 8 <= trakBody.Length)
        {
            if (!TryReadBoxHeader(trakBody, pos, trakBody.Length, out var type, out var headerSize, out var boxSize, out _))
                return false;

            var child = trakBody.Slice(pos + headerSize, (int)boxSize - headerSize);
            if (type.SequenceEqual("tkhd"u8))
            {
                if (!TryReadTkhdTrackId(child, out trackId))
                    return false;
            }
            else if (type.SequenceEqual("mdia"u8))
            {
                if (!TryParseMdia(child, out isAudio, out timescale))
                    return false;
            }

            pos += (int)boxSize;
        }

        if (!isAudio || trackId == 0 || timescale == 0)
            return false;

        meta = new TrackMeta(trackId, timescale);
        return true;
    }

    private static bool TryReadTkhdTrackId(ReadOnlySpan<byte> tkhdBody, out uint trackId)
    {
        trackId = 0;
        if (tkhdBody.Length < 4)
            return false;
        byte version = tkhdBody[0];
        int offset = version == 0 ? 12 : version == 1 ? 20 : -1;
        if (offset < 0 || offset + 4 > tkhdBody.Length)
            return false;
        trackId = BinaryPrimitives.ReadUInt32BigEndian(tkhdBody.Slice(offset, 4));
        return trackId > 0;
    }

    private static bool TryParseMdia(ReadOnlySpan<byte> mdiaBody, out bool isAudio, out uint timescale)
    {
        isAudio = false;
        timescale = 0;

        int pos = 0;
        while (pos + 8 <= mdiaBody.Length)
        {
            if (!TryReadBoxHeader(mdiaBody, pos, mdiaBody.Length, out var type, out var headerSize, out var boxSize, out _))
                return false;

            var child = mdiaBody.Slice(pos + headerSize, (int)boxSize - headerSize);
            if (type.SequenceEqual("mdhd"u8))
            {
                if (child.Length < 4)
                    return false;
                byte version = child[0];
                int offset = version == 0 ? 12 : version == 1 ? 20 : -1;
                if (offset < 0 || offset + 4 > child.Length)
                    return false;
                timescale = BinaryPrimitives.ReadUInt32BigEndian(child.Slice(offset, 4));
            }
            else if (type.SequenceEqual("hdlr"u8))
            {
                if (child.Length < 12)
                    return false;
                isAudio = child.Slice(8, 4).SequenceEqual("soun"u8);
            }

            pos += (int)boxSize;
        }

        return isAudio && timescale > 0;
    }

    private static bool TryBuildFromSidx(
        ReadOnlySpan<byte> sidxBody,
        long sidxEndOffset,
        long originalTotal,
        TrackMeta trackMeta,
        out byte[]? mfra)
    {
        mfra = null;
        if (sidxBody.Length < 12)
            return false;

        int p = 0;
        byte version = sidxBody[p];
        p += 4; // version(1) + flags(3)
        uint referenceId = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p, 4));
        p += 4;
        uint sidxTimescale = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p, 4));
        p += 4;
        if (referenceId != trackMeta.TrackId || sidxTimescale == 0)
            return false;

        ulong earliestPts;
        ulong firstOffset;
        if (version == 0)
        {
            if (p + 8 > sidxBody.Length)
                return false;
            earliestPts = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p, 4));
            p += 4;
            firstOffset = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p, 4));
            p += 4;
        }
        else if (version == 1)
        {
            if (p + 16 > sidxBody.Length)
                return false;
            earliestPts = BinaryPrimitives.ReadUInt64BigEndian(sidxBody.Slice(p, 8));
            p += 8;
            firstOffset = BinaryPrimitives.ReadUInt64BigEndian(sidxBody.Slice(p, 8));
            p += 8;
        }
        else
        {
            return false;
        }

        if (p + 4 > sidxBody.Length)
            return false;
        p += 2; // reserved
        ushort refCount = BinaryPrimitives.ReadUInt16BigEndian(sidxBody.Slice(p, 2));
        p += 2;
        if (refCount == 0)
            return false;
        if (p + refCount * 12 > sidxBody.Length)
            return false;

        ulong totalU = (ulong)originalTotal;
        ulong sidxEndU = (ulong)sidxEndOffset;
        if (firstOffset > totalU - sidxEndU)
            return false;

        // 预先校验 sidx 覆盖区间严格贴合文件末尾：既确保无跳变，也确保尾部不存在原有 mfra 或其它 box
        ulong verifyOffset = sidxEndU + firstOffset;
        int scan = p;
        for (int i = 0; i < refCount; i++)
        {
            uint refWord = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(scan, 4));
            scan += 12;
            if ((refWord & 0x8000_0000u) != 0)
                return false; // 拒绝级联子 sidx
            uint refSize = refWord & 0x7FFF_FFFFu;
            if (refSize == 0 || refSize > totalU - verifyOffset)
                return false;
            verifyOffset += refSize;
        }
        if (verifyOffset != totalU)
            return false;

        // 构建标准 mfra(8) + tfra v1(24 + refCount * 19) + mfro v0(16)
        int tfraSize = checked(24 + refCount * 19);
        int mfraSize = checked(8 + tfraSize + 16);
        var buf = new byte[mfraSize];
        var span = buf.AsSpan();

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), (uint)mfraSize);
        "mfra"u8.CopyTo(span.Slice(4, 4));

        int w = 8;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w, 4), (uint)tfraSize);
        "tfra"u8.CopyTo(span.Slice(w + 4, 4));
        w += 8;
        span[w] = 1; // version = 1 (64-bit time & moof_offset)
        w += 4;      // version(1) + flags(3)
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w, 4), trackMeta.TrackId);
        w += 4;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w, 4), 0); // length_size_* 全为 0（各 1 字节）
        w += 4;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w, 4), refCount);
        w += 4;

        bool sameTimescale = sidxTimescale == trackMeta.MediaTimescale;
        ulong curTime = earliestPts;
        ulong curOffset = sidxEndU + firstOffset;
        for (int i = 0; i < refCount; i++)
        {
            uint refWord = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p, 4));
            uint subsegDuration = BinaryPrimitives.ReadUInt32BigEndian(sidxBody.Slice(p + 4, 4));
            p += 12;

            ulong tfraTime = sameTimescale
                ? curTime
                : (ulong)(((Int128)curTime * trackMeta.MediaTimescale) / sidxTimescale);

            BinaryPrimitives.WriteUInt64BigEndian(span.Slice(w, 8), tfraTime);
            BinaryPrimitives.WriteUInt64BigEndian(span.Slice(w + 8, 8), curOffset);
            span[w + 16] = 1; // traf_number (1-based)
            span[w + 17] = 1; // trun_number (1-based)
            span[w + 18] = 1; // sample_number (1-based)
            w += 19;

            curTime += subsegDuration;
            curOffset += refWord & 0x7FFF_FFFFu;
        }

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w, 4), 16);
        "mfro"u8.CopyTo(span.Slice(w + 4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w + 8, 4), 0); // version(1) + flags(3)
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(w + 12, 4), (uint)mfraSize);

        mfra = buf;
        return true;
    }
}
