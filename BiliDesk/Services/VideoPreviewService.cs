using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlyleafLib;
using FlyleafLib.MediaPlayer;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services.Playback;

namespace BiliDesk.Services;

/// <summary>
/// 卡片预览的"显示面"。由 <see cref="VideoCard"/> 实现, 服务只负责驱动, 不直接碰卡片控件。
///
/// 为什么要这层接口: 服务是进程级单例, 若直接引用 VideoCard 会形成 Services → Views.Controls
/// 的反向依赖, 也让这个类没法脱离 WPF 单独理解。接口只用 <see cref="WriteableBitmap"/> 表达
/// "把哪块画面贴上去", 卡片自己决定贴到哪个 Image、什么时候淡入淡出。
/// </summary>
public interface IVideoPreviewTarget
{
    /// <summary>预览开始出画面: 把这张位图挂到卡片的预览层(UI 线程调用)。</summary>
    void OnPreviewStarted(WriteableBitmap frame);

    /// <summary>预览结束: 收起预览层, 露出封面(UI 线程调用)。</summary>
    void OnPreviewEnded();

    /// <summary>这次没能起播(取流失败/被换卡打断): 卡片保持原样即可(UI 线程调用)。</summary>
    void OnPreviewFailed();
}

/// <summary>
/// 视频卡片"悬停自动播放预览"的进程级单例（基于 FlyleafLib 无头快照渲染）。
/// </summary>
public sealed class VideoPreviewService
{
    public static VideoPreviewService Instance { get; } = new();

    private VideoPreviewService() { }

    private readonly Dispatcher _dispatcher =
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    // ------------------------------------------------------------ 待生效(悬停防抖)

    /// <summary>当前悬停着的卡片。用户一移开就清掉。</summary>
    private IVideoPreviewTarget? _target;
    private VideoItem? _item;
    private DispatcherTimer? _hoverTimer;
    private bool _hoverHooked;

    // ------------------------------------------------------------ 正在播的会话

    private PreviewSession? _session;
    private DispatcherTimer? _loopTimer;

    /// <summary>预览代次。每次开始/结束都自增, 用来作废在途的取流结果。</summary>
    private int _token;

    /// <summary>playurl 缓存: bvid → (地址, 写入时刻)。见 <see cref="VideoPreviewPolicy.UrlCacheMs"/>。</summary>
    private readonly ConcurrentDictionary<string, (string Url, long CachedAt)> _urlCache = new(StringComparer.Ordinal);

    // ------------------------------------------------------------ 对外入口

    /// <summary>
    /// 卡片进入悬停。延迟 <paramref name="delayMs"/> 后若仍停在这张卡上, 才真正取流起播。
    /// 同一张卡重复调用是幂等的(已在播就保持, 不会重来)。
    /// </summary>
    public void Hover(IVideoPreviewTarget target, VideoItem item, int delayMs = VideoPreviewPolicy.HoverDelayMs)
    {
        if (target == null || !VideoPreviewPolicy.IsPreviewable(item, false)) return;

        // 同一张卡已经在播: 保持现状。
        if (_session != null && ReferenceEquals(_session.Target, target) && ReferenceEquals(_item, item))
            return;

        _target = target;
        _item = item;

        // 换了一张卡: 上一张立刻收画面(后台慢慢拆原生资源)。
        if (_session != null && !ReferenceEquals(_session.Target, target)) EndActive();

        _hoverTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        if (!_hoverHooked)
        {
            _hoverHooked = true;
            _hoverTimer.Tick += OnHoverTimer;
        }
        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
        _hoverTimer.Start();
    }

    /// <summary>卡片离开悬停 / 被回收 / 点击播放: 取消待生效, 并停掉属于它的预览。</summary>
    public void Leave(IVideoPreviewTarget target)
    {
        if (ReferenceEquals(_target, target))
        {
            _target = null;
            _item = null;
            _hoverTimer?.Stop();
        }
        if (_session != null && ReferenceEquals(_session.Target, target)) EndActive();
    }

    /// <summary>进程退出前收尾: 停掉预览并清缓存。</summary>
    public void Shutdown()
    {
        _hoverTimer?.Stop();
        _target = null;
        _item = null;
        EndActive();
        _urlCache.Clear();
    }

    // ------------------------------------------------------------ 防抖 → 起播

    private void OnHoverTimer(object? sender, EventArgs e)
    {
        _hoverTimer?.Stop();
        var target = _target;
        var item = _item;
        if (target == null || item == null) return;
        StartAsync(target, item).Forget();
    }

    private async Task StartAsync(IVideoPreviewTarget target, VideoItem item)
    {
        var token = ++_token;

        string? url = null;
        try { url = await ResolveUrlAsync(item.Bvid); }
        catch (Exception ex) { App.ReportError(ex); }

        // 取流期间用户已经移开/换卡: 结果作废。
        if (token != _token || !ReferenceEquals(_target, target)) return;
        if (string.IsNullOrEmpty(url))
        {
            target.OnPreviewFailed();
            return;
        }

        PreviewSession? session = null;
        try
        {
            if (!FlyleafBootstrap.EnsureStarted())
            {
                if (token == _token) target.OnPreviewFailed();
                return;
            }
            var dispatcher = _dispatcher;
            session = await Task.Run(() => new PreviewSession(target, dispatcher, HandleSessionOpenFailed));
            if (token != _token || !ReferenceEquals(_target, target))
            {
                session.TeardownInBackground();
                return;
            }
            _session = session;
            if (!session.Load(url!))
            {
                _session = null;
                session.TeardownInBackground();
                if (token == _token) target.OnPreviewFailed();
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            if (ReferenceEquals(_session, session)) _session = null;
            session?.TeardownInBackground();
            if (token == _token) target.OnPreviewFailed();
            return;
        }

        // 起播请求发出后用户又移开/换卡: 这条作废。
        if (token != _token || !ReferenceEquals(_target, target))
        {
            if (ReferenceEquals(_session, session)) _session = null;
            session.TeardownInBackground();
            return;
        }

        StartLoopTimer();
    }

    private async Task<string?> ResolveUrlAsync(string bvid)
    {
        if (string.IsNullOrWhiteSpace(bvid)) return null;

        var nowTick = Environment.TickCount64;
        if (_urlCache.TryGetValue(bvid, out var cached) &&
            VideoPreviewPolicy.IsCacheFresh(nowTick, cached.CachedAt, VideoPreviewPolicy.UrlCacheMs))
            return cached.Url;

        // 列表接口不给 cid, 预览也只需要低清晰度(360P): 先取详情拿 cid, 再取流地址。
        // forceDash: 不能走播放器那条"≤720P 优先 durl"的近路 —— 长视频的 durl 是一个
        // 整段巨型 MP4, 远端 avformat 打开它首帧极慢; DASH 是 fMP4 分片, 从第一片就能起播。
        var (ok, _, detail) = await Svc.Api.GetVideoAsync(bvid);
        if (!ok || detail == null || detail.Cid <= 0) return null;

        var play = await Svc.Api.GetPlayUrlAsync(bvid, detail.Cid, qn: 16, forceDash: true);
        if (!play.ok || string.IsNullOrEmpty(play.url)) return null;

        SweepUrlCacheIfNeeded();
        _urlCache[bvid] = (play.url!, Environment.TickCount64);
        return play.url;
    }

    /// <summary>
    /// 缓存条目数越过水位时清一次: 先清过期的, 仍超上限再按最旧淘汰。
    /// 淘汰规则本身在 <see cref="VideoPreviewPolicy.PickEvictions"/>(纯函数, 有单测)。
    /// </summary>
    private void SweepUrlCacheIfNeeded()
    {
        if (!VideoPreviewPolicy.ShouldSweep(_urlCache.Count)) return;

        var evictions = VideoPreviewPolicy.PickEvictions(
            _urlCache.Select(kv => (kv.Key, kv.Value.CachedAt)).ToList(),
            Environment.TickCount64,
            VideoPreviewPolicy.UrlCacheMaxEntries);

        foreach (var key in evictions) _urlCache.TryRemove(key, out _);
    }

    // ------------------------------------------------------------ 循环播放

    private void StartLoopTimer()
    {
        _loopTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        if (_loopTimer.IsEnabled) return;
        _loopTimer.Tick -= OnLoopTick;
        _loopTimer.Tick += OnLoopTick;
        _loopTimer.Start();
    }

    /// <summary>
    /// 播到 <see cref="VideoPreviewPolicy.LoopAfterMs"/> 就把播放位置拨回 0, 一直是"最近 15 秒"的循环。
    /// 拨 seek 而不是重建会话: 对已缓冲的分片是零网络开销, 也不会闪一下黑屏。
    /// </summary>
    private void OnLoopTick(object? sender, EventArgs e)
    {
        var session = _session;
        if (session == null) { _loopTimer?.Stop(); return; }
        try
        {
            var elapsed = Environment.TickCount64 - session.StartedAt;

            // 起播后迟迟没有第一帧: 放弃这一条, 别让卡片一直"空转"(见 FirstFrameTimeoutMs)。
            if (VideoPreviewPolicy.FirstFrameTimedOut(session.HasFrame, elapsed))
            {
                EndActive();
                return;
            }

            // 兜底: 失焦/切程序时 MouseLeave 可能不来, 超过最长存活时间就自动收起。
            if (VideoPreviewPolicy.ShouldAutoStop(elapsed))
            {
                EndActive();
                return;
            }
        }
        catch { /* 切流/拆解瞬间读快照可能抛, 忽略即可 */ }
    }

    // ------------------------------------------------------------ 收尾

    /// <summary>立即收起当前预览画面, 原生资源交给后台拆。</summary>
    private void EndActive()
    {
        _token++;
        _loopTimer?.Stop();

        var session = _session;
        _session = null;
        if (session == null) return;

        try { session.Target.OnPreviewEnded(); }
        catch (Exception ex) { App.ReportError(ex); }

        session.TeardownInBackground();
    }

    private void HandleSessionOpenFailed(PreviewSession session)
    {
        if (!ReferenceEquals(_session, session)) return;
        _token++;
        _loopTimer?.Stop();
        _session = null;
        try { session.Target.OnPreviewFailed(); }
        catch (Exception ex) { App.ReportError(ex); }
        session.TeardownInBackground();
    }

    internal const int TeardownJoinTimeoutMs = 5_000;

    internal static bool ShouldNotifyPreviewOpenFailed(bool failedToOpen, bool disposed)
        => failedToOpen && !disposed;

    internal static bool ShouldRequestPreviewLoopSeek(long posTicks, long nowTickMs, long lastLoopSeekTickMs)
        => posTicks > 0
           && VideoPreviewPolicy.ShouldLoop(posTicks / 10_000)
           && (lastLoopSeekTickMs <= 0 || nowTickMs - lastLoopSeekTickMs >= 1_000);

    internal static bool WaitForRenderThreadExit(Thread? thread, int timeoutMs = TeardownJoinTimeoutMs, Action<string>? logWarning = null)
    {
        if (thread == null || !thread.IsAlive || thread == Thread.CurrentThread)
            return true;
        try
        {
            bool exited = thread.Join(timeoutMs);
            if (!exited)
                logWarning?.Invoke($"[VideoPreview] 渲染线程在 {timeoutMs}ms 内未退出");
            return exited;
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"[VideoPreview] 等待渲染线程退出异常: {ex.Message}");
            return false;
        }
    }

    // ============================================================ 一次预览会话

    /// <summary>
    /// 一次预览：一个无头 FlyleafLib Player（禁用音轨/字幕、软解）+ 后台定时抓取帧位图贴进 WriteableBitmap。
    /// </summary>
    private sealed class PreviewSession
    {
        public IVideoPreviewTarget Target { get; }

        /// <summary>会话创建时刻(TickCount64), 供"最长存活时间"兜底。</summary>
        public long StartedAt { get; } = Environment.TickCount64;

        /// <summary>是否已经收到过至少一帧(用来判断"起播后一直没画面")。</summary>
        public bool HasFrame => Volatile.Read(ref _framesSeen) > 0;
        private int _framesSeen;

        private readonly Player _player;
        private readonly object _disposeGate = new();
        private bool _playerDisposed;
        private readonly Dispatcher _dispatcher;
        private readonly Action<PreviewSession>? _onOpenFailed;
        private readonly Thread _renderThread;
        private readonly object _frameGate = new();

        private byte[]? _pixelBuf;
        private int _width;
        private int _height;
        private int _stride;
        private int _frontSerial;
        private int _copiedSerial;

        private WriteableBitmap? _frame;
        private int _uiPumpQueued;
        private int _teardownStarted;
        private int _renderExited;
        private int _openFailedNotified;
        private Timer? _teardownTimeoutTimer;
        private volatile bool _disposed;
        private bool _runtimeRegistered;

        public PreviewSession(IVideoPreviewTarget target, Dispatcher dispatcher, Action<PreviewSession>? onOpenFailed = null)
        {
            Target = target;
            _dispatcher = dispatcher;
            _onOpenFailed = onOpenFailed;

            var config = new Config();
            config.Playback.AutoPlay = true;
            config.Playback.SnapshotAlways = true;
            config.Video.HWAcceleration = false;
            config.Video.AllowHDRSwapchain = false;
            config.Subtitles.SearchLocal = false;
            config.Subtitles.SearchOnline = false;
            foreach (var kv in FlyleafOptionsBuilder.BuildFormatOptions())
            {
                config.Demuxer.FormatOpt[kv.Key] = kv.Value;
                config.Demuxer.AudioFormatOpt[kv.Key] = kv.Value;
            }

            _player = new Player(config);
            _player.Audio.Enabled = false;
            _player.Subtitles.Enabled = false;
            PlayerRuntime.RegisterPlayer();
            _runtimeRegistered = true;

            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "BiliDesk.PreviewRender"
            };
            _renderThread.Start();
        }

        private string? _pendingUrl;

        public bool Load(string url)
        {
            if (_disposed || string.IsNullOrWhiteSpace(url)) return false;
            Volatile.Write(ref _pendingUrl, url);
            return true;
        }

        private void RenderLoop()
        {
            long lastPresented = -1;
            long lastLoopSeekTickMs = 0;
            bool failedToOpen = false;
            try
            {
                while (!_disposed)
                {
                    var pendingUrl = Interlocked.Exchange(ref _pendingUrl, null);
                    if (pendingUrl != null)
                    {
                        if (_disposed) break;
                        lastPresented = -1;
                        lastLoopSeekTickMs = 0;
                        try
                        {
                            // 在 _renderThread 上同步打开预览流，彻底消除 OpenAsync 与 Dispose 的并发竞态
                            var openArgs = _player.Open(pendingUrl, defaultPlaylistItem: true, defaultVideo: true, defaultAudio: false, defaultSubtitles: false);
                            if (_disposed) break;
                            if (!openArgs.Success)
                            {
                                failedToOpen = true;
                                break;
                            }
                        }
                        catch
                        {
                            if (!_disposed)
                                failedToOpen = true;
                            break;
                        }
                        continue;
                    }

                    if (!_player.Video.IsOpened || !_player.IsPlaying)
                    {
                        Thread.Sleep(40);
                        continue;
                    }

                    long nowTickMs = Environment.TickCount64;
                    if (ShouldRequestPreviewLoopSeek(_player.CurTime, nowTickMs, lastLoopSeekTickMs))
                    {
                        lastLoopSeekTickMs = nowTickMs;
                        try { _player.SeekAccurate(0); } catch { }
                        continue;
                    }

                    var presented = _player.Video.FramesPresented;
                    if (presented == lastPresented)
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                    lastPresented = presented;

                    var rotation = ((_player.Renderer?.Rotation ?? 0) + (_player.Video.Stream?.Rotation ?? 0)) % 360;
                    var (dispW, dispH) = ResolvePreviewSourceSize(
                        _player.Video.Width,
                        _player.Video.Height,
                        _player.Video.AspectRatio.Value,
                        rotation);
                    var (w, h) = VideoPreviewPolicy.FitFrame(dispW, dispH);
                    if (w <= 0 || h <= 0) { w = 480; h = 270; }

                    BitmapSource? snap = null;
                    try { snap = _player.Renderer?.TakeSnapshotBitmapSource((uint)w, (uint)h); }
                    catch { }

                    if (snap != null && snap.PixelWidth > 0 && snap.PixelHeight > 0)
                    {
                        var sw = snap.PixelWidth;
                        var sh = snap.PixelHeight;
                        var stride = sw * 4;
                        var bytes = stride * sh;
                        lock (_frameGate)
                        {
                            if (_pixelBuf == null || _pixelBuf.Length != bytes)
                                _pixelBuf = new byte[bytes];
                            snap.CopyPixels(_pixelBuf, stride, 0);
                            _width = sw;
                            _height = sh;
                            _stride = stride;
                            _frontSerial++;
                        }
                        Interlocked.Exchange(ref _framesSeen, 1);
                        QueueUiPump();
                    }

                    Thread.Sleep(33);
                }
            }
            catch
            {
                if (!_disposed)
                    failedToOpen = true;
            }
            finally
            {
                lock (_disposeGate)
                {
                    if (!_playerDisposed)
                    {
                        _playerDisposed = true;
                        try { _player.CancelCurrentOperation(); } catch { }
                        try { _player.Dispose(); } catch { }
                    }
                }
                if (_runtimeRegistered)
                {
                    _runtimeRegistered = false;
                    PlayerRuntime.UnregisterPlayer();
                }
                if (ShouldNotifyPreviewOpenFailed(failedToOpen, _disposed))
                    NotifyOpenFailed();
                Interlocked.Exchange(ref _renderExited, 1);
                var timer = Interlocked.Exchange(ref _teardownTimeoutTimer, null);
                try { timer?.Dispose(); } catch { }
            }
        }

        private void NotifyOpenFailed()
        {
            var callback = _onOpenFailed;
            if (callback == null || Interlocked.Exchange(ref _openFailedNotified, 1) != 0)
                return;
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => callback(this)));
            }
            catch { }
        }

        private void QueueUiPump()
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _uiPumpQueued, 1) != 0) return;
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PumpFrame));
            }
            catch
            {
                Interlocked.Exchange(ref _uiPumpQueued, 0);
            }
        }

        private void PumpFrame()
        {
            Interlocked.Exchange(ref _uiPumpQueued, 0);
            if (_disposed) return;
            WriteableBitmap? created = null;
            lock (_frameGate)
            {
                if (_pixelBuf == null || _frontSerial == _copiedSerial || _width <= 0 || _height <= 0) return;
                var w = _width;
                var h = _height;
                var stride = _stride;
                if (_frame == null || _frame.PixelWidth != w || _frame.PixelHeight != h)
                {
                    _frame = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    created = _frame;
                }
                try
                {
                    _frame!.WritePixels(new Int32Rect(0, 0, w, h), _pixelBuf, stride, 0);
                }
                catch { return; }
                _copiedSerial = _frontSerial;
            }
            if (created != null)
            {
                try { Target.OnPreviewStarted(created); }
                catch (Exception ex) { App.ReportError(ex); }
            }
        }

        public void TeardownInBackground()
        {
            if (Interlocked.Exchange(ref _teardownStarted, 1) != 0) return;
            _disposed = true;
            Volatile.Write(ref _pendingUrl, null);
            lock (_disposeGate)
            {
                if (!_playerDisposed)
                {
                    try { _player.CancelCurrentOperation(); } catch { }
                }
            }
            var renderThread = _renderThread;
            if (Volatile.Read(ref _renderExited) == 0 && renderThread.IsAlive && renderThread != Thread.CurrentThread)
            {
                // 使用无阻塞定时器替代 ThreadPool 反复同步 Join(5000)，避免快速悬停/移开耗尽线程池
                var timer = new Timer(_ =>
                {
                    var old = Interlocked.Exchange(ref _teardownTimeoutTimer, null);
                    try { old?.Dispose(); } catch { }
                    if (Volatile.Read(ref _renderExited) == 0 && renderThread.IsAlive)
                        App.ReportError(new TimeoutException($"[VideoPreview] 渲染线程在 {TeardownJoinTimeoutMs}ms 内未退出"));
                }, null, TeardownJoinTimeoutMs, Timeout.Infinite);
                var prev = Interlocked.Exchange(ref _teardownTimeoutTimer, timer);
                try { prev?.Dispose(); } catch { }
                if (Volatile.Read(ref _renderExited) != 0 || !renderThread.IsAlive)
                {
                    var created = Interlocked.Exchange(ref _teardownTimeoutTimer, null);
                    try { created?.Dispose(); } catch { }
                }
            }
        }
    }

    internal static (int DisplayWidth, int DisplayHeight) ResolvePreviewSourceSize(
        int width,
        int height,
        double aspectRatio,
        uint rotationDegrees)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);

        int dispW = width;
        int dispH = height;
        if (double.IsFinite(aspectRatio) && aspectRatio > 0)
            dispW = Math.Max(1, (int)Math.Round(dispH * aspectRatio));

        if ((rotationDegrees % 180) != 0)
            (dispW, dispH) = (dispH, dispW);

        return (dispW, dispH);
    }
}
