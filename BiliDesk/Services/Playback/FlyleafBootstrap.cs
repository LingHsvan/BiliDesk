using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    public const string DefaultEngineInitErrorMessage = "播放器初始化失败";
    public const string FFmpegMissingErrorMessage =
        "播放器初始化失败：未找到或无法加载 FFmpeg 动态库，请将匹配的 x64 FFmpeg DLL 放入程序目录的 FFmpeg\\win-x64 文件夹后重试";
    public const string FFmpegLoadLockedErrorMessage =
        "播放器初始化失败：无法加载 FFmpeg 动态库，请将匹配的 x64 FFmpeg DLL 放入程序目录的 FFmpeg\\win-x64 文件夹；请修复后重启应用";

    private const int MaxErrorDetailLength = 200;
    private const string EngineInitPrefix = "Flyleaf 引擎初始化失败：";
    // 与 Engine.Start 的 FFmpegLoadProfile = LoadProfile.All 保持严格一致，防止预检放行后启动失败永久锁死 _started。
    internal static readonly string[] CoreFFmpegPatterns =
    [
        "avcodec*.dll",
        "avformat*.dll",
        "avutil*.dll",
        "swresample*.dll",
        "swscale*.dll",
        "avdevice*.dll",
        "avfilter*.dll",
    ];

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
            return EnsureStartedCore(
                ref _started,
                ref _lastError,
                isEngineLoaded: () => Engine.IsLoaded,
                resolvePath: ResolveFFmpegPath,
                probeRuntime: path => ProbeFFmpegRuntime(path, AppContext.BaseDirectory),
                startEngine: ffmpegPath => Engine.Start(new EngineConfig
                {
                    FFmpegPath = ffmpegPath,
                    FFmpegLoadProfile = Flyleaf.FFmpeg.LoadProfile.All,
                    PluginsPath = null,
                    UIRefresh = false,
                    LogLevel = LogLevel.Quiet,
                    FFmpegLogLevel = Flyleaf.FFmpeg.LogLevel.Quiet,
                    KeepDisplayActive = true,
                }));
        }
    }

    internal static bool EnsureStartedCore(
        ref bool started,
        ref Exception? lastError,
        Func<bool> isEngineLoaded,
        Func<string> resolvePath,
        Func<string, (string? ResolvedDir, string[] MissingPatterns)> probeRuntime,
        Action<string> startEngine)
    {
        if (isEngineLoaded()) return true;
        if (started && lastError != null) return false;

        try
        {
            var ffmpegPath = resolvePath();
            var (resolvedDir, missing) = probeRuntime(ffmpegPath);
            if (missing.Length > 0)
            {
                // 预检缺失时尚未触碰一次性 Engine.Start，不锁死 started，允许补齐 DLL 后直接重试。
                lastError = new FileNotFoundException(
                    resolvedDir == null
                        ? $"Loading FFmpeg libraries '{ffmpegPath}' failed: directory not found (missing: {string.Join(", ", missing)})"
                        : $"Loading FFmpeg libraries '{resolvedDir}' failed: missing {string.Join(", ", missing)}");
                return false;
            }

            started = true;
            startEngine(ffmpegPath);
            if (isEngineLoaded())
            {
                lastError = null;
                return true;
            }

            lastError = new InvalidOperationException(
                $"Flyleaf Engine.Start 未抛异常但引擎未能进入就绪状态 (ffmpegPath='{ffmpegPath}')");
            return false;
        }
        catch (Exception ex)
        {
            lastError = ex;
            return false;
        }
    }

    public static string FormatEngineInitFailureMessage(Exception? ex)
    {
        Exception? bootstrapLastError;
        bool isStartLocked;
        lock (Gate)
        {
            bootstrapLastError = _lastError;
            isStartLocked = _started && !Engine.IsLoaded && _lastError != null;
        }
        return FormatEngineInitFailureMessage(ex, bootstrapLastError, isStartLocked);
    }

    internal static string FormatEngineInitFailureMessage(
        Exception? ex,
        Exception? bootstrapLastError,
        bool isStartLocked = false)
    {
        if (IsFFmpegLoadFailure(ex) || IsFFmpegLoadFailure(bootstrapLastError))
            return isStartLocked ? FFmpegLoadLockedErrorMessage : FFmpegMissingErrorMessage;

        var detail = ExtractConciseErrorDetail(ex) ?? ExtractConciseErrorDetail(bootstrapLastError);
        var message = string.IsNullOrEmpty(detail)
            ? DefaultEngineInitErrorMessage
            : $"{DefaultEngineInitErrorMessage}：{detail}";
        return isStartLocked ? $"{message}，请修复后重启应用" : message;
    }

    internal static bool IsFFmpegLoadFailure(Exception? error, int depth = 0)
    {
        for (var current = error; current != null && depth < 16; current = current.InnerException, depth++)
        {
            if (!string.IsNullOrEmpty(current.Message) &&
                current.Message.Contains("Loading FFmpeg libraries", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (IsFFmpegLoadFailure(inner, depth + 1))
                        return true;
                }
            }
        }
        return false;
    }

    internal static (string? ResolvedDir, string[] MissingPatterns) ProbeFFmpegRuntime(
        string configuredPath,
        string baseDir)
    {
        string? resolvedDir = null;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim();
            if (trimmed.StartsWith(':'))
            {
                var folderName = trimmed[1..];
                var current = baseDir;
                while (!string.IsNullOrEmpty(current))
                {
                    var candidate = Path.Combine(current, folderName);
                    if (Directory.Exists(candidate))
                    {
                        resolvedDir = candidate;
                        break;
                    }
                    current = Directory.GetParent(current)?.FullName;
                }
            }
            else
            {
                var full = Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(trimmed, baseDir);
                if (Directory.Exists(full))
                    resolvedDir = full;
            }
        }

        if (resolvedDir == null)
            return (null, [.. CoreFFmpegPatterns]);

        var missing = new List<string>();
        foreach (var pattern in CoreFFmpegPatterns)
        {
            if (!HasNonEmptyFile(resolvedDir, pattern))
                missing.Add(pattern);
        }
        return (resolvedDir, missing.ToArray());
    }

    private static bool HasNonEmptyFile(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly)
                .Any(path =>
                {
                    try { return new FileInfo(path).Length > 0; }
                    catch { return false; }
                });
        }
        catch
        {
            return false;
        }
    }

    private static bool DirectoryHasNonEmptyDll(string dir)
        => Directory.Exists(dir) && HasNonEmptyFile(dir, "*.dll");

    public static string ResolveFFmpegPath()
        => ResolveFFmpegPath(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("BILIDESK_FFMPEG_PATH"));

    internal static string ResolveFFmpegPath(string baseDir, string? envPath)
    {
        if (!string.IsNullOrWhiteSpace(envPath) && Directory.Exists(envPath.Trim()))
            return envPath.Trim();

        var winX64 = Path.Combine(baseDir, "FFmpeg", "win-x64");
        if (DirectoryHasNonEmptyDll(winX64))
            return winX64;

        var direct = Path.Combine(baseDir, "FFmpeg");
        if (DirectoryHasNonEmptyDll(direct))
            return direct;

        return ":FFmpeg";
    }

    private static string? ExtractConciseErrorDetail(Exception? error)
    {
        var depth = 0;
        for (var current = error; current != null && depth < 16; current = current.InnerException, depth++)
        {
            if (string.IsNullOrWhiteSpace(current.Message))
                continue;

            var firstLine = current.Message
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .FirstOrDefault(s => s.Length > 0);
            if (string.IsNullOrEmpty(firstLine))
                continue;

            if (firstLine.StartsWith(EngineInitPrefix, StringComparison.Ordinal))
                firstLine = firstLine[EngineInitPrefix.Length..].Trim();
            if (string.IsNullOrEmpty(firstLine))
                continue;

            return firstLine.Length <= MaxErrorDetailLength
                ? firstLine
                : firstLine[..MaxErrorDetailLength] + "…";
        }
        return null;
    }
}
