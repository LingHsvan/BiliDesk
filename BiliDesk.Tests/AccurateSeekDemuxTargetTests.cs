using FlyleafLib.MediaPlayer;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 覆盖 Flyleaf 精确跳转解复用器起始定位策略：精确索引封装直跳目标点，其余容器保留 3000ms 回退保护。
/// </summary>
public class AccurateSeekDemuxTargetTests
{
    [Theory]
    [InlineData(288218, "mov,mp4,m4a,3gp,3g2,mj2", 288218)]
    [InlineData(8000, "mov,mp4,m4a,3gp,3g2,mj2", 8000)]
    [InlineData(1500, "mov,mp4,m4a,3gp,3g2,mj2", 1500)]
    [InlineData(0, "mov,mp4,m4a,3gp,3g2,mj2", 0)]
    [InlineData(-500, "mov,mp4,m4a,3gp,3g2,mj2", 0)]
    [InlineData(8000, "MOV,MP4", 8000)]
    [InlineData(10000, "matroska,webm", 10000)]
    [InlineData(2500, "matroska,webm", 2500)]
    [InlineData(10000, "Matroska,WebM", 10000)]
    [InlineData(10000, "mpegts", 7000)]
    [InlineData(3000, "mpegts", 0)]
    [InlineData(2999, "mpegts", 0)]
    [InlineData(0, "mpegts", 0)]
    [InlineData(-1, "mpegts", 0)]
    [InlineData(10000, "flv", 7000)]
    [InlineData(1500, "flv", 0)]
    [InlineData(10000, null, 7000)]
    [InlineData(2000, null, 0)]
    [InlineData(10000, "", 7000)]
    [InlineData(2000, "", 0)]
    [InlineData(10000, "   ", 7000)]
    public void ResolveAccurateSeekDemuxTargetMs_MatchesContainerIndexStrategy(
        int targetMs,
        string? demuxerName,
        int expectedMs)
    {
        Assert.Equal(expectedMs, Player.ResolveAccurateSeekDemuxTargetMs(targetMs, demuxerName!));
    }
}
