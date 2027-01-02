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

    [Fact]
    public void HotSwitchCompletion_CancelledWhileWorkerCommittedB_SyncsBAndAllowsSwitchingBackToA()
    {
        const int trackA = 30280;
        const int trackB = 30250;
        int currentAudioId = trackA;
        int menuAudioId = trackA;
        int requestSeq = 1;
        int committedSeq = 0;
        bool switching = true;

        // 用户在 B (seq=1) 尚未回到 UI 线程前点回当前菜单显示的 A -> 触发取消
        Assert.Equal(
            AudioTrackMenuPolicy.AudioTrackSelectionAction.CancelPendingSwitch,
            AudioTrackMenuPolicy.ResolveTrackSelectionAction(trackA, currentAudioId, switching));
        requestSeq++; // CancelPendingAudioTrackSwitch()
        switching = false;
        menuAudioId = currentAudioId; // 重绘回 A

        // 随后 B 的续体以 hotSwitched=true 回到 UI 线程，尽管 seq=1 != 2 且 token 已取消
        var decision = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: true,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: requestSeq,
            lastCommittedSeq: committedSeq,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: switching);

        Assert.True(decision.ShouldSyncCommittedTrack);
        Assert.True(decision.ShouldRefreshUiNow);
        Assert.False(decision.ShouldShowFallbackToast);
        Assert.True(decision.ShouldReturnImmediately);

        if (decision.ShouldSyncCommittedTrack)
        {
            committedSeq = Math.Max(committedSeq, 1);
            currentAudioId = trackB;
        }
        if (decision.ShouldRefreshUiNow)
            menuAudioId = trackB;

        Assert.Equal(trackB, currentAudioId);
        Assert.Equal(trackB, menuAudioId);

        // 用户再次点击 A 时，不再被误判为 NoOp，而是正常发起回切
        Assert.Equal(
            AudioTrackMenuPolicy.AudioTrackSelectionAction.StartNewSwitch,
            AudioTrackMenuPolicy.ResolveTrackSelectionAction(trackA, currentAudioId, switchingAudioTrack: false));
        Assert.Equal(
            AudioTrackMenuPolicy.AudioTrackSelectionAction.NoOp,
            AudioTrackMenuPolicy.ResolveTrackSelectionAction(trackB, currentAudioId, switchingAudioTrack: false));
    }

    [Fact]
    public void HotSwitchCompletion_PreemptedByC_SyncsBWithoutClobberingCInFlight_AndRecoversMenuToBIfCFails()
    {
        const int trackA = 30280;
        const int trackB = 30250;
        const int trackC = 30251;
        int currentAudioId = trackA;
        int menuAudioId = trackA;
        int committedSeq = 0;

        // 用户点击 B (seq=1) 后立即抢占点击 C (seq=2，进行中)
        Assert.Equal(
            AudioTrackMenuPolicy.AudioTrackSelectionAction.StartNewSwitch,
            AudioTrackMenuPolicy.ResolveTrackSelectionAction(trackC, currentAudioId, switchingAudioTrack: true));
        int currentRequestSeq = 2;
        bool switching = true;

        // B 已在工作线程提交完成，但 C 仍在进行中 -> 必须静默同步 _currentAudioId=B，保留 C 的进行中展示
        var decisionB = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: true,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: currentRequestSeq,
            lastCommittedSeq: committedSeq,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: switching);

        Assert.True(decisionB.ShouldSyncCommittedTrack);
        Assert.False(decisionB.ShouldRefreshUiNow);
        Assert.False(decisionB.ShouldShowFallbackToast);
        Assert.True(decisionB.ShouldReturnImmediately);

        committedSeq = Math.Max(committedSeq, 1);
        currentAudioId = trackB;

        // 随后 C 失败且未进入 rebuildMutated -> 以最新 _currentAudioId (B) 恢复菜单，不得回退到旧轨 A
        switching = false;
        menuAudioId = currentAudioId;
        Assert.Equal(trackB, currentAudioId);
        Assert.Equal(trackB, menuAudioId);
        Assert.False(switching);
    }

    [Fact]
    public void HotSwitchCompletion_CFailsBeforeBLatesContinuation_SyncsBAndRefreshesMenuImmediately()
    {
        // C (seq=2) 先快速失败把 _switchingAudioTrack 清为 false，随后 B (seq=1) 的已提交续体到达
        var decision = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: true,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: 2,
            lastCommittedSeq: 0,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: false);

        Assert.True(decision.ShouldSyncCommittedTrack);
        Assert.True(decision.ShouldRefreshUiNow);
        Assert.False(decision.ShouldShowFallbackToast);
        Assert.True(decision.ShouldReturnImmediately);
    }

    [Fact]
    public void HotSwitchCompletion_IgnoresStaleLateCommit_ContextMismatch_AndHandlesNotSwitchedBranches()
    {
        // 极端调度：C (seq=2) 已先提交后，迟到的 B (seq=1) 不得覆盖 C
        var staleCommit = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: true,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: 2,
            lastCommittedSeq: 2,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: false);
        Assert.False(staleCommit.ShouldSyncCommittedTrack);
        Assert.False(staleCommit.ShouldRefreshUiNow);
        Assert.True(staleCommit.ShouldReturnImmediately);

        // 切集/关窗/新 mediaEpoch：直接丢弃
        var contextMismatch = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: true,
            isSamePlaybackContext: false,
            requestSeq: 1,
            currentRequestSeq: 1,
            lastCommittedSeq: 0,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: true);
        Assert.False(contextMismatch.ShouldSyncCommittedTrack);
        Assert.False(contextMismatch.ShouldRefreshUiNow);
        Assert.True(contextMismatch.ShouldReturnImmediately);

        // hotSwitched=false：当前有效请求允许继续回退完整重建；已取消请求立即返回
        var activeFail = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: false,
            isSamePlaybackContext: true,
            requestSeq: 2,
            currentRequestSeq: 2,
            lastCommittedSeq: 1,
            isCancellationRequested: false,
            hasNewerSwitchInFlight: true);
        Assert.False(activeFail.ShouldSyncCommittedTrack);
        Assert.False(activeFail.ShouldReturnImmediately);

        var cancelledFail = AudioTrackMenuPolicy.EvaluateHotSwitchCompletion(
            hotSwitched: false,
            isSamePlaybackContext: true,
            requestSeq: 1,
            currentRequestSeq: 2,
            lastCommittedSeq: 0,
            isCancellationRequested: true,
            hasNewerSwitchInFlight: true);
        Assert.False(cancelledFail.ShouldSyncCommittedTrack);
        Assert.True(cancelledFail.ShouldReturnImmediately);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ShouldRollbackAudioRebuild_RollsBackWhenPlayMediaReturnsFalse(bool playMediaAccepted, bool expectedRollback)
    {
        Assert.Equal(expectedRollback, AudioTrackMenuPolicy.ShouldRollbackAudioRebuild(playMediaAccepted));
    }

    [Fact]
    public void ShouldApplyRefreshedPlayUrl_DiscardsStaleResponsesDuringOrAfterTrackAndQualityChanges()
    {
        // 正常未发生任何变化 -> 允许写回
        Assert.True(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(
            closing: false,
            sameLoadContext: true,
            switchingAudioTrack: false,
            switchingQuality: false,
            snapshotAudioSwitchCommittedSeq: 2,
            currentAudioSwitchCommittedSeq: 2,
            snapshotPreferredAudioId: 30280,
            currentPreferredAudioId: 30280,
            snapshotQn: 80,
            currentQn: 80));

        // 关窗或换片 -> 丢弃
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(true, true, false, false, 2, 2, 30280, 30280, 80, 80));
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, false, false, false, 2, 2, 30280, 30280, 80, 80));

        // 切轨/切清晰度在途 -> 丢弃
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, true, true, false, 2, 2, 30280, 30280, 80, 80));
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, true, false, true, 2, 2, 30280, 30280, 80, 80));

        // 在途期间音轨已热切提交（序号变化） -> 丢弃
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, true, false, false, 2, 3, 30280, 30280, 80, 80));

        // 偏好音轨变化 -> 丢弃
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, true, false, false, 2, 2, 30280, 30250, 80, 80));

        // 清晰度变化 -> 丢弃
        Assert.False(AudioTrackMenuPolicy.ShouldApplyRefreshedPlayUrl(false, true, false, false, 2, 2, 30280, 30280, 80, 112));
    }
}
