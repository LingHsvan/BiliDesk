namespace BiliDesk.Helpers;

/// <summary>
/// <c>CommitSeek</c> 对 <c>_seekAfterEndedGuard</c> 的判定结果。
/// </summary>
public enum SeekAfterEndedGuardDecision
{
    /// <summary>闸门未置位，正常放行。</summary>
    Allow,

    /// <summary>仍处于播完重建/未真正进入 Playing 的防重窗口，拦截重复触发的跳转。</summary>
    BlockDuplicate,

    /// <summary>新流已稳定进入 Playing 态，但残留了陈旧闸门：先复位再放行本次跳转。</summary>
    ClearStaleAndAllow,
}

/// <summary>
/// 播完后跳转防重闸门（<c>_seekAfterEndedGuard</c>）生命周期的纯逻辑策略。
///
/// 背景：
/// 视频播完后点击进度条会置位 <c>_seekAfterEndedGuard</c> 并走 <c>RebuildMediaAndSeek</c> 重建；
/// 正常路径下由 <c>MarkSeekIssued</c> 清零该闸门。但 Flyleaf 在 <c>OpenCore</c> 已直接应用
/// <c>StartSeconds</c>，<c>OnEnginePlaybackRestart</c> 会设置 <c>skipPostOpenSeek = true</c>
/// 并跳过 <c>MarkSeekIssued</c>，若不在重启收尾同步复位，后续 Playing 态下的每次跳转都会被永久拦截。
/// </summary>
public static class SeekAfterEndedGuardPolicy
{
    /// <summary>
    /// 在 <c>OnEnginePlaybackRestart</c> 收尾时，是否应同步复位播完后跳转闸门与瞬时基线
    /// （<c>_seekAfterEndedGuard</c> / <c>_ended</c> / <c>_anchorMs</c> / <c>_displayedMs</c> / <c>HideEndPage</c>）。
    /// </summary>
    /// <param name="willResumeSeek">本次重启是否仍会进入 <c>MarkSeekIssued</c>（后者内部已负责复位）。</param>
    /// <param name="skipPostOpenSeek">Flyleaf 已在 <c>OpenCore</c> 应用 <c>StartSeconds</c> 并跳过后置 seek。</param>
    /// <param name="seekAfterEndedGuard">当前是否仍挂着播完后跳转防重闸门。</param>
    /// <param name="ended">当前是否仍挂着播完标记。</param>
    public static bool ShouldResetOnPlaybackRestart(
        bool willResumeSeek,
        bool skipPostOpenSeek,
        bool seekAfterEndedGuard,
        bool ended)
        => !willResumeSeek && (skipPostOpenSeek || seekAfterEndedGuard || ended);

    /// <summary>
    /// 在发起跳转时评估 <c>_seekAfterEndedGuard</c>：
    /// 保留同一次点击双事件（<c>ValueChanged + Thumb.DragCompleted</c>）在重建/未起播窗口的防重，
    /// 同时保证任何新流稳定进入 <c>Playing</c> 态后都不会被上一次播完留下的陈旧闸门锁死。
    /// </summary>
    /// <param name="guardActive">当前 <c>_seekAfterEndedGuard</c> 是否为 true。</param>
    /// <param name="ended">当前 <c>_ended</c> 是否为 true。</param>
    /// <param name="rebuildInFlight">是否仍在 <c>RebuildMediaAndSeek</c> 执行中。</param>
    /// <param name="hasPendingResume">是否仍有待 <c>OnEnginePlaybackRestart</c> 消费的续播/重建目标。</param>
    /// <param name="isPlaying">引擎当前是否已处于 <c>Playing</c> 态。</param>
    public static SeekAfterEndedGuardDecision Evaluate(
        bool guardActive,
        bool ended,
        bool rebuildInFlight,
        bool hasPendingResume,
        bool isPlaying)
    {
        if (!guardActive)
            return SeekAfterEndedGuardDecision.Allow;

        if (ended || rebuildInFlight || hasPendingResume || !isPlaying)
            return SeekAfterEndedGuardDecision.BlockDuplicate;

        return SeekAfterEndedGuardDecision.ClearStaleAndAllow;
    }
}
