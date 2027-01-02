using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BiliDesk.Services.Playback;

/// <summary>点播视频清晰度后台预缓冲热切结果。</summary>
public enum VideoHotSwitchOutcome
{
    Succeeded,
    Ineligible,
    Cancelled,
    Failed,
}

/// <summary>
/// 与具体播放内核解耦的引擎抽象。
/// 让 PlayerWindow、PlayerService 与上层业务不再直接依赖 libmpv 或 FlyleafLib 类型。
/// </summary>
public interface IPlayerEngine : IDisposable
{
    PlaybackSnapshot Snapshot { get; }

    IReadOnlyList<string> OptionFailures { get; }

    /// <summary>可选外部音频主时钟（由路由 B/C 后端注入）。</summary>
    IAudioClock? ExternalAudioClock { get; set; }

    /// <summary>是否请求启用 NVIDIA RTX VSR。</summary>
    bool VideoSuperResolutionEnabled { get; set; }

    /// <summary>是否请求启用 NVIDIA RTX TrueHDR。</summary>
    bool TrueHdrEnabled { get; set; }

    /// <summary>当前音频路由简短徽章文本。</summary>
    string? ActiveAudioRouteBadge { get; }

    event Action<PlaybackSnapshot>? SnapshotChanged;
    event Action? FileLoaded;
    event Action<PlaybackEndInfo>? EndFile;
    event Action? PlaybackRestart;
    event Action? VideoReconfig;
    event Action<string>? LogLine;

    /// <summary>绑定视频宿主控件（例如 FlyleafVideoView）。</summary>
    void AttachHost(object host);

    bool Load(PlaybackMediaSource source, PlaybackLoadOptions? options = null);

    void Play();

    void Pause();

    void SetPause(bool paused);

    void Seek(double seconds, bool exact = false);

    void SetSpeed(double rate);

    void SetVolume(double volume);

    void SetMute(bool mute);

    /// <summary>选择音轨；id &lt; 0 表示禁用音轨。</summary>
    bool SetAudioTrack(int trackId);

    /// <summary>
    /// 在不停止、不重载视频流的前提下热切换点播分离流的外挂音轨。
    /// 返回 true 表示热切换成功；返回 false 表示当前状态不支持或切换失败，调用方应回退完整重建。
    /// </summary>
    Task<bool> SwitchExternalAudioAsync(
        string audioUrl,
        string? originalAudioUrl,
        int audioTrackId,
        string? audioCodecs,
        int sampleRate = 48_000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 在不停止音频、不中断当前播放的前提下，后台预缓冲并热切换点播 DASH 视频流。
    /// </summary>
    Task<VideoHotSwitchOutcome> SwitchVideoStreamAsync(
        string videoUrl,
        string? originalVideoUrl,
        IReadOnlyList<string>? backupProxyUrls = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(VideoHotSwitchOutcome.Ineligible);

    /// <summary>
    /// 异步执行音频链路软重置（区分“用户禁轨”与“音频自愈软重置”）：
    /// 路由 A 后台持锁重建 XAudio2、路由 B 重同步 WinRT 会话、路由 C 保持 WASAPI 直通重建。
    /// </summary>
    Task<bool> SoftResetAudioAsync(CancellationToken cancellationToken = default);

    void Stop();

    long ReadEstimatedFrameNumber();

    IReadOnlyList<PlaybackTrackInfo> GetTracks();
}
