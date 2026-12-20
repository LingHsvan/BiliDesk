using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Tests;

/// <summary>
/// 音轨菜单合并/文案格式化/路由状态展示与 playurl 精确音轨 ID 覆盖回归测试。
/// </summary>
public class AudioTrackMenuAndOverrideTests
{
    private static ApiClient.AudioCandidate Cand(
        int id,
        long bandwidth = 128_000,
        string codecs = "mp4a.40.2",
        bool fromFlac = false,
        bool fromDolby = false) => new()
    {
        Id = id,
        Bandwidth = bandwidth,
        Codecs = codecs,
        FromFlac = fromFlac,
        FromDolby = fromDolby,
        Urls = new List<string> { $"https://example.com/audio-{id}-{bandwidth}.m4s" },
    };

    [Fact]
    public void Merge_DeduplicatesIgnoresInvalidAndSortsHighToLow()
    {
        var merged = AudioTrackMenuPolicy.Merge(
            new[] { 30232, 0, -5, 30280, 30299 },
            new[] { 30250, 30280, 30251, 30216, 30305 });

        Assert.Equal(new[] { 30251, 30250, 30280, 30232, 30216, 30305, 30299 }, merged);
    }

    [Theory]
    [InlineData(30251, "Hi-Res 无损", "Hi-Res")]
    [InlineData(30250, "杜比全景声", "杜比全景声")]
    [InlineData(30280, "192K", "192K")]
    [InlineData(30232, "132K", "132K")]
    [InlineData(30216, "64K", "64K")]
    [InlineData(30299, "音轨 30299", "音轨 30299")]
    [InlineData(0, "音轨", "音轨")]
    [InlineData(-1, "音轨", "音轨")]
    public void Labels_FormatMenuAndButtonText(int audioId, string expectedMenu, string expectedButton)
    {
        Assert.Equal(expectedMenu, AudioTrackMenuPolicy.MenuLabelOf(audioId));
        Assert.Equal(expectedButton, AudioTrackMenuPolicy.ButtonLabelOf(audioId));
    }

    [Theory]
    [InlineData("Dolby Atmos (WinRT)", "Dolby Atmos (WinRT)", null, "当前路由：Dolby Atmos (WinRT)")]
    [InlineData("Dolby Passthrough (WASAPI)", "Dolby 直通 (WASAPI)", null, "当前路由：Dolby 直通 (WASAPI)")]
    [InlineData("Dolby Passthrough (WASAPI)", null, null, "当前路由：WASAPI 独占直通")]
    [InlineData("XAudio2", "XAudio2 (降级)", "xaudio2", "当前路由：XAudio2 (降级)")]
    [InlineData("XAudio2", null, "xaudio2", "当前路由：XAudio2")]
    [InlineData(null, null, "xaudio2", "当前路由：XAudio2")]
    [InlineData(null, null, null, "当前路由：待初始化")]
    public void FormatRouteStatus_FormatsExpectedDisplayText(
        string? activeRoute, string? badge, string? currentAo, string expected)
    {
        Assert.Equal(expected, AudioTrackMenuPolicy.FormatRouteStatus(activeRoute, badge, currentAo));
    }

    [Theory]
    [InlineData(false, false, 3, false, true)]
    [InlineData(false, false, 1, false, true)]
    [InlineData(false, false, 0, false, false)]
    [InlineData(true, false, 3, false, false)]
    [InlineData(false, true, 3, false, false)]
    [InlineData(false, false, 3, true, false)]
    public void ShouldShowButton_EnforcesSourceCountAndCompactRules(
        bool isLive, bool isLocal, int count, bool compact, bool expected)
    {
        Assert.Equal(expected, AudioTrackMenuPolicy.ShouldShowButton(isLive, isLocal, count, compact));
    }

    [Theory]
    [InlineData(30250)]
    [InlineData(30251)]
    [InlineData(30280)]
    [InlineData(30232)]
    [InlineData(30216)]
    public void PreferredAudioId_UpgradesDashFnvalTo4048AndBypassesDurlAndCollectsHighQualityNodes(int preferredId)
    {
        var shouldUpgrade = ApiClient.ShouldRequestHighQualityDashStreams(
            preferHighQualityAudio: false, qn: 64, audioTier: AudioTier.Auto, preferredAudioId: preferredId);
        Assert.True(shouldUpgrade);
        Assert.Equal("4048", ApiClient.BuildDashFnval(shouldUpgrade));
        Assert.True(ApiClient.ShouldBypassMuxedDurl(qn: 64, forceDash: false, preferredAudioId: preferredId));
        Assert.True(ApiClient.ShouldCollectHighQualityAudioNodes(
            preferHighQualityAudio: false, audioTier: AudioTier.Auto, preferredAudioId: preferredId));
    }

    [Fact]
    public void WithoutPreferredAudioId_PreservesExistingFnvalAndDurlBehavior()
    {
        var shouldUpgrade = ApiClient.ShouldRequestHighQualityDashStreams(
            preferHighQualityAudio: false, qn: 64, audioTier: AudioTier.Auto, preferredAudioId: null);
        Assert.False(shouldUpgrade);
        Assert.Equal("592", ApiClient.BuildDashFnval(shouldUpgrade));
        Assert.False(ApiClient.ShouldBypassMuxedDurl(qn: 64, forceDash: false, preferredAudioId: null));
        Assert.False(ApiClient.ShouldCollectHighQualityAudioNodes(
            preferHighQualityAudio: false, audioTier: AudioTier.Auto, preferredAudioId: null));
    }

    [Theory]
    [InlineData(30251)]
    [InlineData(30250)]
    [InlineData(30280)]
    [InlineData(30232)]
    [InlineData(30216)]
    public void SelectAudioCandidate_HitsExactPreferredAudioId(int preferredId)
    {
        var candidates = new[]
        {
            Cand(30216, bandwidth: 64_000),
            Cand(30232, bandwidth: 132_000),
            Cand(30280, bandwidth: 192_000),
            Cand(30250, bandwidth: 384_000, codecs: "ec-3", fromDolby: true),
            Cand(30251, bandwidth: 1_200_000, codecs: "fLaC", fromFlac: true),
        };

        var picked = ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, preferredAudioId: preferredId);
        Assert.NotNull(picked);
        Assert.Equal(preferredId, picked!.Id);
    }

    [Fact]
    public void SelectAudioCandidate_ExactIdDistinguishesUnknownIdsAndSameTierTracks()
    {
        var candidates = new[]
        {
            Cand(30251, bandwidth: 1_200_000, codecs: "fLaC", fromFlac: true),
            Cand(30299, bandwidth: 96_000, codecs: "mp4a.40.2"),
            Cand(30305, bandwidth: 256_000, codecs: "mp4a.40.2"),
        };

        var picked = ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, preferredAudioId: 30299);
        Assert.NotNull(picked);
        Assert.Equal(30299, picked!.Id);
    }

    [Fact]
    public void SelectAudioCandidate_FallsBackGracefullyWhenPreferredIdUnavailable()
    {
        var candidates = new[]
        {
            Cand(30216, bandwidth: 64_000),
            Cand(30280, bandwidth: 192_000),
            Cand(30251, bandwidth: 1_200_000, codecs: "fLaC", fromFlac: true),
        };

        // 杜比 30250 缺失时，应按杜比档位降级到不高于它的最高可用档 30280，而非直接跳升到 30251
        var picked = ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, preferredAudioId: 30250);
        Assert.NotNull(picked);
        Assert.Equal(30280, picked!.Id);
    }

    [Fact]
    public void SelectAudioCandidate_UsesLegacyFromDolbyFlagWhenDolbyIdDiffers()
    {
        var candidates = new[]
        {
            Cand(30280, bandwidth: 192_000),
            Cand(0, bandwidth: 384_000, codecs: "ec-3", fromDolby: true),
            Cand(30251, bandwidth: 1_200_000, codecs: "fLaC", fromFlac: true),
        };

        var picked = ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, preferredAudioId: 30250);
        Assert.NotNull(picked);
        Assert.True(picked!.FromDolby);
    }

    [Fact]
    public void SelectAudioCandidate_PrefersHigherBandwidthWithinSameExactId()
    {
        var candidates = new[]
        {
            Cand(30250, bandwidth: 256_000, codecs: "ec-3", fromDolby: true),
            Cand(30250, bandwidth: 448_000, codecs: "ec-3", fromDolby: true),
        };

        var picked = ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, preferredAudioId: 30250);
        Assert.NotNull(picked);
        Assert.Equal(448_000, picked!.Bandwidth);
    }

    [Fact]
    public void SelectAudioCandidate_NullPreferredIdPreservesAudioTierBehavior()
    {
        var candidates = new[]
        {
            Cand(30216, bandwidth: 64_000),
            Cand(30232, bandwidth: 132_000),
            Cand(30280, bandwidth: 192_000),
            Cand(30250, bandwidth: 384_000, codecs: "ec-3", fromDolby: true),
            Cand(30251, bandwidth: 1_200_000, codecs: "fLaC", fromFlac: true),
        };

        Assert.Equal(30251, ApiClient.SelectAudioCandidate(candidates, AudioTier.Auto, null)!.Id);
        Assert.Equal(30232, ApiClient.SelectAudioCandidate(candidates, AudioTier.Aac132, null)!.Id);
        Assert.Equal(30250, ApiClient.SelectAudioCandidate(candidates, AudioTier.Dolby, null)!.Id);
    }
}
