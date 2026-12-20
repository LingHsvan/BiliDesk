using System;
using System.Threading;
using System.Threading.Tasks;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>外部音频输出后端统一契约（路由 B / 路由 C）。</summary>
public interface IAudioSinkBackend : IDisposable
{
    AudioRouteKind Route { get; }
    IAudioClock Clock { get; }
    event Action<string>? Faulted;

    Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default);
    void Play();
    void Pause();
    void Seek(double seconds);
    void SetVolume(double volume);
    void SetMute(bool mute);
    void SetPlaybackRate(double rate);
    void Stop();
}
