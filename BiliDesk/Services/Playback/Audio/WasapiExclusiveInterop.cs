using System;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback.Audio;

internal static class WasapiGuids
{
    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IidIAudioClock = new("CD63314F-3FBA-4a1b-812C-EF96358728E7");
}

internal static class WasapiConstants
{
    public const int CLSCTX_ALL = 23;
    public const int E_RENDER = 0;
    public const int E_CONSOLE = 0;
    public const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;
    public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    public const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    public const int AUDCLNT_E_BUFFER_TOO_LARGE = unchecked((int)0x88890006);
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
    [PreserveSig] int GetStreamLatency(out long phnsLatency);
    [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
    [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
    [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
}

[ComImport]
[Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IComAudioClock
{
    [PreserveSig] int GetFrequency(out ulong pu64Frequency);
    [PreserveSig] int GetPosition(out ulong pu64Position, out ulong pu64QPCPosition);
    [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
}

internal sealed class ComAudioClockSource(IComAudioClock clock) : IWasapiClockSource
{
    public int GetFrequency(out ulong frequency) => clock.GetFrequency(out frequency);
    public int GetPosition(out ulong position, out ulong qpcPosition) => clock.GetPosition(out position, out qpcPosition);
}

/// <summary>WASAPI 独占模式 IEC 61937 E-AC-3 设备协商探测。</summary>
public static class WasapiExclusiveProbe
{
    public static WasapiProbeResult Probe(int sampleRate, int channels = 6)
    {
        if (sampleRate != 48_000 && sampleRate != 44_100)
            return new WasapiProbeResult(false, Guid.Empty, $"采样率 {sampleRate}Hz 不支持 HDMI IEC 61937 直通");

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        try
        {
            var enumType = Type.GetTypeFromCLSID(WasapiGuids.ClsidMMDeviceEnumerator);
            if (enumType == null)
                return new WasapiProbeResult(false, Guid.Empty, "无法定位 MMDeviceEnumerator COM 类");

            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            if (enumerator.GetDefaultAudioEndpoint(WasapiConstants.E_RENDER, WasapiConstants.E_CONSOLE, out device) < 0 || device == null)
                return new WasapiProbeResult(false, Guid.Empty, "未找到默认音频输出设备");

            var iid = WasapiGuids.IidIAudioClient;
            if (device.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var obj) < 0 || obj is not IAudioClient ac)
                return new WasapiProbeResult(false, Guid.Empty, "无法激活 IAudioClient");
            client = ac;

            int fmtSize = Marshal.SizeOf<WaveFormatExtensibleIec61937>();
            IntPtr fmtPtr = Marshal.AllocHGlobal(fmtSize);
            try
            {
                foreach (var subFormat in WaveFormatExtensibleIec61937.Eac3SubFormatPreference)
                {
                    if (!WaveFormatExtensibleIec61937.TryCreateForEac3(sampleRate, channels, subFormat, out var fmt))
                        continue;
                    Marshal.StructureToPtr(fmt, fmtPtr, false);
                    int hr = client.IsFormatSupported(WasapiConstants.AUDCLNT_SHAREMODE_EXCLUSIVE, fmtPtr, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    if (hr == 0)
                        return new WasapiProbeResult(true, subFormat);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            return new WasapiProbeResult(false, Guid.Empty, "当前输出设备不支持 E-AC-3 Atmos/DD+ IEC 61937 独占直通");
        }
        catch (Exception ex)
        {
            return new WasapiProbeResult(false, Guid.Empty, $"WASAPI 探测异常: {ex.Message}");
        }
        finally
        {
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }
}
