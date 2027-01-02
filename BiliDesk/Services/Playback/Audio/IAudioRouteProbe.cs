namespace BiliDesk.Services.Playback.Audio;

/// <summary>音频路由硬件/解码器能力探测抽象（便于单元测试注入模拟结果）。</summary>
public interface IAudioRouteProbe
{
    WasapiProbeResult ProbeWasapiExclusive(int sampleRate, int channels = 6);
    WinRtDolbyProbeResult ProbeWinRtDolbyAtmos();
}
