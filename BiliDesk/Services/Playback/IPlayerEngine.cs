using System;
using System.Collections.Generic;

namespace BiliDesk.Services.Playback;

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

    void Seek(double seconds, bool exact = true);

    void SetSpeed(double rate);

    void SetVolume(double volume);

    void SetMute(bool mute);

    /// <summary>选择音轨；id &lt; 0 表示禁用音轨。</summary>
    bool SetAudioTrack(int trackId);

    void Stop();

    long ReadEstimatedFrameNumber();

    IReadOnlyList<PlaybackTrackInfo> GetTracks();
}
