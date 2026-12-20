namespace BiliDesk.Services.Playback;

/// <summary>
/// 外部音频主时钟契约（用于路由 B WinRT Dolby Atmos 与路由 C WASAPI Exclusive 直通）。
/// 实现需保证线程安全；<see cref="GetPositionTicks"/> 返回 100ns（TimeSpan ticks）单位的当前媒体时间位置。
/// </summary>
public interface IAudioClock
{
    /// <summary>外部时钟当前是否激活并接管视频同步。</summary>
    bool IsActive { get; }

    /// <summary>返回当前音频播放位置（100ns ticks，对齐媒体 PTS 时间轴）。</summary>
    long GetPositionTicks();

    /// <summary>当前播放倍速（正常速度为 1.0）。</summary>
    double PlaybackRate { get; }

    /// <summary>Seek 或设备重连导致时钟不连续时置 true，Flyleaf 同步线程消费后重置锚点并清回 false。</summary>
    bool IsDiscontinuous { get; set; }
}
