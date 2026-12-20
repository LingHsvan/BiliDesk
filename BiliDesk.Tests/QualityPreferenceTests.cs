using System.Linq;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「默认画质」档位表 + 杜比视界/HDR 解锁判据。
/// Flyleaf FP16 线性 scRGB 管线已解除对 HDR(125) 与杜比视界(126) 的硬屏蔽，仅保留 8K(127) 屏蔽。
/// </summary>
public class QualityPreferenceTests
{
    [Fact]
    public void IsUnsupportedTier_OnlyTrueFor8K()
    {
        Assert.True(QualityPreference.IsUnsupportedTier(127));
    }

    [Theory]
    [InlineData(126)]   // 杜比视界（已解锁）
    [InlineData(125)]   // HDR（已解锁）
    [InlineData(120)]   // 4K
    [InlineData(116)]   // 1080P 60帧
    [InlineData(112)]   // 1080P 高码率
    [InlineData(80)]    // 1080P
    [InlineData(74)]    // 720P 60帧
    [InlineData(64)]    // 720P
    [InlineData(32)]    // 480P
    [InlineData(16)]    // 360P
    public void IsUnsupportedTier_FalseForPlayableTiers(int qn) =>
        Assert.False(QualityPreference.IsUnsupportedTier(qn));

    [Fact]
    public void All_NeverOffersAnUnrenderableTier() =>
        Assert.DoesNotContain(QualityPreference.All, c => QualityPreference.IsUnsupportedTier(c.Qn));

    [Fact]
    public void All_OffersDolbyVisionAndHdr_HighestIs126()
    {
        Assert.Contains(QualityPreference.All, c => c.Qn == 126);
        Assert.Contains(QualityPreference.All, c => c.Qn == 125);
        Assert.Equal(126, QualityPreference.All
            .Where(c => c.Qn != QualityPreference.AutoQn)
            .Max(c => c.Qn));
    }

    [Fact]
    public void HighestQn_IsItselfPlayable() =>
        Assert.False(QualityPreference.IsUnsupportedTier(QualityPreference.HighestQn));

    [Fact]
    public void RequestQn_AutoMapsToDolbyVisionCeiling() =>
        Assert.Equal(126, QualityPreference.RequestQn(QualityPreference.AutoQn));

    [Fact]
    public void Normalize_PreservesDvAndHdr_FallsBackFor8K()
    {
        Assert.Equal(126, QualityPreference.Normalize(126));
        Assert.Equal(126, QualityPreference.RequestQn(126));
        Assert.Equal(125, QualityPreference.Normalize(125));
        Assert.Equal(125, QualityPreference.RequestQn(125));
        Assert.Equal(QualityPreference.DefaultQn, QualityPreference.Normalize(127));
        Assert.Equal(QualityPreference.DefaultQn, QualityPreference.RequestQn(127));
    }

    [Fact]
    public void LabelOf_AutoHasShortLabelForControlBar() =>
        Assert.Equal("自动", QualityPreference.ShortLabelOf(QualityPreference.AutoQn));

    [Fact]
    public void BuildDashFnval_AlwaysIncludesHdrAndDolbyVisionBits()
    {
        // 未开启高音质且 qn < 125 时仍必须包含 DASH(16) | HDR(64) | 杜比视界(512) = 592
        int baseFnval = int.Parse(ApiClient.BuildDashFnval(wantHighQualityStreams: false));
        Assert.Equal(592, baseFnval);
        Assert.True((baseFnval & 16) != 0);
        Assert.True((baseFnval & 64) != 0);
        Assert.True((baseFnval & 512) != 0);

        // 高音质/目录探测升级为 4048
        int fullFnval = int.Parse(ApiClient.BuildDashFnval(wantHighQualityStreams: true));
        Assert.Equal(4048, fullFnval);
        Assert.True((fullFnval & 64) != 0);
        Assert.True((fullFnval & 512) != 0);
        Assert.True((fullFnval & 256) != 0);
    }
}
