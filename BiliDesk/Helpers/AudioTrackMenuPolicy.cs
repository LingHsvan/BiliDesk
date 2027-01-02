using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器音轨菜单的合并、文案格式化与音频路由状态文本规则（纯函数，可单测）。
/// </summary>
public static class AudioTrackMenuPolicy
{
    /// <summary>
    /// 合并同一视频内多次取流返回的音轨 id：去重、忽略非正数，
    /// 按音质档位从高到低排序（同档按 id 降序）。
    /// </summary>
    public static List<int> Merge(IReadOnlyList<int>? current, IReadOnlyList<int>? incoming)
    {
        var set = new HashSet<int>();
        if (current != null)
        {
            foreach (var id in current)
                if (id > 0) set.Add(id);
        }
        if (incoming != null)
        {
            foreach (var id in incoming)
                if (id > 0) set.Add(id);
        }

        var merged = new List<int>(set);
        merged.Sort((a, b) =>
        {
            var cmp = AudioPreference.LevelOf(b).CompareTo(AudioPreference.LevelOf(a));
            return cmp != 0 ? cmp : b.CompareTo(a);
        });
        return merged;
    }

    /// <summary>音轨弹层列表项文案。</summary>
    public static string MenuLabelOf(int audioId) => audioId switch
    {
        30251 => "Hi-Res 无损",
        30250 => "杜比全景声",
        30280 => "192K",
        30232 => "132K",
        30216 => "64K",
        > 0 => $"音轨 {audioId}",
        _ => "音轨",
    };

    /// <summary>控制栏音轨按钮文案。</summary>
    public static string ButtonLabelOf(int audioId) => audioId switch
    {
        30251 => "Hi-Res",
        30250 => "杜比全景声",
        30280 => "192K",
        30232 => "132K",
        30216 => "64K",
        > 0 => $"音轨 {audioId}",
        _ => "音轨",
    };

    /// <summary>
    /// 格式化音轨弹层底部展示的当前实际音频路由状态文本。
    /// 优先展示引擎给出的状态徽章（含降级说明），其次路由标识，最后底层 ao。
    /// </summary>
    public static string FormatRouteStatus(string? activeAudioRoute, string? audioRouteBadge, string? currentAo)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(audioRouteBadge))
        {
            raw = audioRouteBadge.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(activeAudioRoute))
        {
            raw = activeAudioRoute.Trim();
            if (string.Equals(raw, "Dolby Passthrough (WASAPI)", StringComparison.OrdinalIgnoreCase))
                raw = "WASAPI 独占直通";
        }
        else if (!string.IsNullOrWhiteSpace(currentAo))
        {
            var ao = currentAo.Trim();
            raw = string.Equals(ao, "xaudio2", StringComparison.OrdinalIgnoreCase)
                ? "XAudio2"
                : ao;
        }
        else
        {
            raw = "待初始化";
        }

        return $"当前路由：{raw}";
    }

    /// <summary>判断控制栏音轨按钮在当前片源与控制栏宽度档位下是否应显示。</summary>
    public static bool ShouldShowButton(bool isLive, bool isLocalPlayback, int audioTrackCount, bool controlBarCompact)
        => !isLive && !isLocalPlayback && audioTrackCount > 0 && !controlBarCompact;

    /// <summary>点击音轨列表项后的处理动作。</summary>
    public enum AudioTrackSelectionAction
    {
        NoOp,
        CancelPendingSwitch,
        StartNewSwitch,
    }

    /// <summary>根据目标轨、当前已提交轨与是否存在进行中切换，决定点击音轨后的动作。</summary>
    public static AudioTrackSelectionAction ResolveTrackSelectionAction(
        int selectedAudioId,
        int currentAudioId,
        bool switchingAudioTrack)
    {
        if (selectedAudioId == currentAudioId)
            return switchingAudioTrack
                ? AudioTrackSelectionAction.CancelPendingSwitch
                : AudioTrackSelectionAction.NoOp;

        return AudioTrackSelectionAction.StartNewSwitch;
    }

    /// <summary>热切换完成返回 UI 线程后的状态同步与界面刷新决策。</summary>
    public readonly record struct HotSwitchCompletionDecision(
        bool ShouldSyncCommittedTrack,
        bool ShouldRefreshUiNow,
        bool ShouldShowFallbackToast,
        bool ShouldReturnImmediately);

    /// <summary>
    /// 评估 <c>SwitchExternalAudioAsync</c> 返回后是否需要同步已提交轨状态。
    /// 若工作线程已提交 B 并返回 true，即使 UI 侧刚发生取消或并发新切换抢占，只要仍处于同一播放上下文且未被更新提交超越，
    /// 必须先同步已提交轨元数据，避免 UI 与引擎永久失配。
    /// </summary>
    public static HotSwitchCompletionDecision EvaluateHotSwitchCompletion(
        bool hotSwitched,
        bool isSamePlaybackContext,
        int requestSeq,
        int currentRequestSeq,
        int lastCommittedSeq,
        bool isCancellationRequested,
        bool hasNewerSwitchInFlight)
    {
        if (!isSamePlaybackContext)
            return new HotSwitchCompletionDecision(false, false, false, ShouldReturnImmediately: true);

        bool isSupersededOrCancelled = requestSeq != currentRequestSeq || isCancellationRequested;
        if (hotSwitched)
        {
            if (requestSeq <= lastCommittedSeq)
                return new HotSwitchCompletionDecision(false, false, false, ShouldReturnImmediately: true);

            bool refreshUiNow = !isSupersededOrCancelled || !hasNewerSwitchInFlight;
            bool showFallbackToast = !isSupersededOrCancelled;
            return new HotSwitchCompletionDecision(
                ShouldSyncCommittedTrack: true,
                ShouldRefreshUiNow: refreshUiNow,
                ShouldShowFallbackToast: showFallbackToast,
                ShouldReturnImmediately: true);
        }

        return new HotSwitchCompletionDecision(
            ShouldSyncCommittedTrack: false,
            ShouldRefreshUiNow: false,
            ShouldShowFallbackToast: false,
            ShouldReturnImmediately: isSupersededOrCancelled);
    }

    /// <summary>判断切轨回退完整重建是否需要回滚已写入的元数据与地址状态。</summary>
    public static bool ShouldRollbackAudioRebuild(bool playMediaAccepted) => !playMediaAccepted;

    /// <summary>
    /// 判断在途 <c>RefreshPlayUrlAsync</c> 响应返回时是否仍可安全写入当前播放态元数据与回退地址。
    /// 若期间发生关窗、切集、正在切轨/切清晰度，或已提交音轨序号/偏好音轨/清晰度任一变化，则丢弃陈旧响应。
    /// </summary>
    public static bool ShouldApplyRefreshedPlayUrl(
        bool closing,
        bool sameLoadContext,
        bool switchingAudioTrack,
        bool switchingQuality,
        int snapshotAudioSwitchCommittedSeq,
        int currentAudioSwitchCommittedSeq,
        int snapshotPreferredAudioId,
        int currentPreferredAudioId,
        int snapshotQn,
        int currentQn)
    {
        if (closing || !sameLoadContext)
            return false;

        if (switchingAudioTrack || switchingQuality)
            return false;

        return snapshotAudioSwitchCommittedSeq == currentAudioSwitchCommittedSeq
               && snapshotPreferredAudioId == currentPreferredAudioId
               && snapshotQn == currentQn;
    }
}
