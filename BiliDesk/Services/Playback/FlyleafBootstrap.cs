using System;
using System.IO;
using FlyleafLib;

namespace BiliDesk.Services.Playback;

/// <summary>
/// 进程级 FlyleafLib Engine 一次性初始化器。
/// 按以下顺序解析 FFmpeg 动态库目录：
///   1. 环境变量 BILIDESK_FFMPEG_PATH
///   2. &lt;AppBaseDir&gt;\FFmpeg\win-x64
///   3. &lt;AppBaseDir&gt;\FFmpeg
///   4. ":FFmpeg"（由 Flyleaf 自动从程序目录向上搜索）
/// </summary>
public static class FlyleafBootstrap
{
    private static readonly object Gate = new();
    private static bool _started;
    private static Exception? _lastError;

    public static bool IsReady => Engine.IsLoaded;

    public static Exception? LastError
    {
        get { lock (Gate) return _lastError; }
    }

    public static bool EnsureStarted()
    {
        if (Engine.IsLoaded) return true;
        lock (Gate)
        {
            if (Engine.IsLoaded) return true;
            if (_started && _lastError != null) return false;
            _started = true;

            try
            {
                var ffmpegPath = ResolveFFmpegPath();
                Engine.Start(new EngineConfig
                {
                    FFmpegPath = ffmpegPath,
                    FFmpegLoadProfile = Flyleaf.FFmpeg.LoadProfile.All,
                    PluginsPath = null,
                    UIRefresh = false,
                    LogLevel = LogLevel.Quiet,
                    FFmpegLogLevel = Flyleaf.FFmpeg.LogLevel.Quiet,
                    KeepDisplayActive = true,
                });
                _lastError = null;
                return Engine.IsLoaded;
            }
            catch (Exception ex)
            {
                _lastError = ex;
                return false;
            }
        }
    }

    public static string ResolveFFmpegPath()
        => ResolveFFmpegPath(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("BILIDESK_FFMPEG_PATH"));

    internal static string ResolveFFmpegPath(string baseDir, string? envPath)
    {
        if (!string.IsNullOrWhiteSpace(envPath) && Directory.Exists(envPath.Trim()))
            return envPath.Trim();

        var winX64 = Path.Combine(baseDir, "FFmpeg", "win-x64");
        if (Directory.Exists(winX64))
            return winX64;

        var direct = Path.Combine(baseDir, "FFmpeg");
        if (Directory.Exists(direct))
            return direct;

        return ":FFmpeg";
    }
}
