using System;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 运行时默认音频路由探测实现（M4 提供 WinRT 探测；M5 接入 WASAPI Exclusive 探测）。
/// </summary>
public sealed class SystemAudioRouteProbe : IAudioRouteProbe
{
    public static SystemAudioRouteProbe Instance { get; } = new();

    private SystemAudioRouteProbe() { }

    public WasapiProbeResult ProbeWasapiExclusive(int sampleRate, int channels = 6)
    {
        return WasapiExclusiveProbe.Probe(sampleRate, channels);
    }

    public WinRtDolbyProbeResult ProbeWinRtDolbyAtmos()
    {
        try
        {
            return WinRtDolbyCapabilityDetector.ProbeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return new WinRtDolbyProbeResult(false, false, FailureReason: ex.Message);
        }
    }
}
