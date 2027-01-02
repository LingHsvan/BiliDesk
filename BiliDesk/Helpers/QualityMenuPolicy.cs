using BiliDesk.Models;
using BiliDesk.Services.Playback;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器清晰度菜单的列表规则与无感热切状态决策(纯函数, 可单测)。
///
/// 为什么需要"合并"而不是直接替换: ≤720P 兜底 durl 合流单流(fnval=1)时,
/// durl 封顶 720P, 它的 accept_quality 只有 [720P, 360P] 这类低档。切一次清晰度
/// 就把整份菜单换成这份低档列表, 1080P/4K 会直接消失, 用户再也切不回去。
/// 所以菜单只增不减: 同一视频里已经拿到过的档位一律保留, 新取流返回的档位补充进去。
/// 换片时播放器会清空旧列表(见 PlayerWindow.ResetForNewMedia), 这里无需关心档位串到下一条。
/// </summary>
public static class QualityMenuPolicy
{
    /// <summary>点击清晰度列表项后的处理动作。</summary>
    public enum QualitySelectionAction
    {
        NoOp,
        CancelPendingSwitch,
        StartNewSwitch,
    }

    /// <summary>清晰度热切换完成返回 UI 线程后的状态同步与提示决策。</summary>
    public readonly record struct HotQualitySwitchCompletionDecision(
        bool ShouldSyncCommittedQuality,
        bool ShouldRefreshUiNow,
        bool ShouldShowSwitchedToast,
        bool ShouldShowFailedToast,
        bool ShouldReturnImmediately);

    /// <summary>根据目标清晰度、当前已生效清晰度与是否存在在途预热，决定点击后的动作。</summary>
    public static QualitySelectionAction ResolveSelectionAction(
        int selectedQn,
        int currentQn,
        bool switchingQuality)
    {
        if (selectedQn == currentQn)
            return switchingQuality
                ? QualitySelectionAction.CancelPendingSwitch
                : QualitySelectionAction.NoOp;

        return QualitySelectionAction.StartNewSwitch;
    }

    /// <summary>
    /// 评估 <c>SwitchVideoStreamAsync</c> 返回后是否需要同步已提交清晰度状态。
    /// 若工作线程已提交并返回 Succeeded，即使 UI 侧刚发生取消或抢占，只要仍处于同一播放上下文
    /// 且未被更新提交超越，必须先同步已提交清晰度，避免 UI 与实际画质永久失配。
    /// </summary>
    public static HotQualitySwitchCompletionDecision EvaluateHotSwitchCompletion(
        VideoHotSwitchOutcome outcome,
        bool isSamePlaybackContext,
        int requestSeq,
        int currentRequestSeq,
        int lastCommittedSeq,
        bool isCancellationRequested,
        bool hasNewerSwitchInFlight)
    {
        if (!isSamePlaybackContext)
            return new HotQualitySwitchCompletionDecision(false, false, false, false, ShouldReturnImmediately: true);

        bool isSupersededOrCancelled = requestSeq != currentRequestSeq || isCancellationRequested;
        if (outcome == VideoHotSwitchOutcome.Succeeded)
        {
            if (requestSeq <= lastCommittedSeq)
                return new HotQualitySwitchCompletionDecision(false, false, false, false, ShouldReturnImmediately: true);

            bool refreshUiNow = !isSupersededOrCancelled || !hasNewerSwitchInFlight;
            bool showSwitchedToast = !isSupersededOrCancelled;
            return new HotQualitySwitchCompletionDecision(
                ShouldSyncCommittedQuality: true,
                ShouldRefreshUiNow: refreshUiNow,
                ShouldShowSwitchedToast: showSwitchedToast,
                ShouldShowFailedToast: false,
                ShouldReturnImmediately: true);
        }

        if (outcome == VideoHotSwitchOutcome.Cancelled)
            return new HotQualitySwitchCompletionDecision(false, false, false, false, ShouldReturnImmediately: true);

        if (outcome == VideoHotSwitchOutcome.Failed)
        {
            return new HotQualitySwitchCompletionDecision(
                ShouldSyncCommittedQuality: false,
                ShouldRefreshUiNow: !isSupersededOrCancelled,
                ShouldShowSwitchedToast: false,
                ShouldShowFailedToast: !isSupersededOrCancelled,
                ShouldReturnImmediately: true);
        }

        // Ineligible: 被新切换抢占时直接退出，否则交由调用方回退完整重建。
        return new HotQualitySwitchCompletionDecision(
            ShouldSyncCommittedQuality: false,
            ShouldRefreshUiNow: false,
            ShouldShowSwitchedToast: false,
            ShouldShowFailedToast: false,
            ShouldReturnImmediately: isSupersededOrCancelled);
    }

    /// <summary>
    /// 仅在当前播放形态不支持视频热切（Ineligible）时回退停流重建；
    /// 网络故障（Failed）保持当前清晰度继续流畅播放，取消（Cancelled）静默退出。
    /// </summary>
    public static bool ShouldFallbackToFullRebuild(VideoHotSwitchOutcome outcome)
        => outcome == VideoHotSwitchOutcome.Ineligible;

    /// <summary>开始切换清晰度时的非阻塞 Toast 文案。</summary>
    public static string FormatSwitchingToast(string label)
        => string.IsNullOrWhiteSpace(label) ? "正在切换清晰度…" : $"正在为您切换至 {label.Trim()}…";

    /// <summary>清晰度无感切换完成时的 Toast 文案。</summary>
    public static string FormatSwitchedToast(string label)
        => string.IsNullOrWhiteSpace(label) ? "已切换清晰度" : $"已为您切换至 {label.Trim()}";

    /// <summary>清晰度切换失败（保持原清晰度继续播放）时的 Toast 文案。</summary>
    public static string FormatSwitchFailedToast(string label, string? reason)
    {
        if (!string.IsNullOrWhiteSpace(reason))
            return reason.Trim();
        return string.IsNullOrWhiteSpace(label)
            ? "清晰度切换失败，请检查网络后重试"
            : $"切换至 {label.Trim()} 失败，请检查网络后重试";
    }

    /// <summary>
    /// 合并两份清晰度列表: 按 qn 去重, 保留旧档位, 补入新档位, 从高到低排序。
    ///
    /// <para><paramref name="incoming"/> 里同一个 qn 的显示名优先(它来自最新一次取流,
    /// 文案若跟随接口变化能及时更新)。</para>
    /// <para>非法 qn(&lt;= 0)与播放器渲染不了的档位(杜比视界/HDR/8K)在这里统一挡掉,
    /// 保证任何调用方都不会把"点了必然翻车"的选项塞进菜单。</para>
    /// </summary>
    public static List<(int qn, string label)> Merge(
        IReadOnlyList<(int qn, string label)> current,
        IReadOnlyList<(int qn, string label)> incoming)
    {
        var byQn = new Dictionary<int, string>();
        foreach (var (qn, label) in current)
            Add(byQn, qn, label);
        foreach (var (qn, label) in incoming)
            Add(byQn, qn, label);

        var merged = new List<(int qn, string label)>(byQn.Count);
        foreach (var (qn, label) in byQn)
            merged.Add((qn, label));
        merged.Sort((a, b) => b.qn.CompareTo(a.qn));
        return merged;
    }

    private static void Add(Dictionary<int, string> byQn, int qn, string label)
    {
        if (qn <= 0 || QualityPreference.IsUnsupportedTier(qn)) return;
        byQn[qn] = label;
    }
}
