using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 路由 B：基于 WinRT Windows.Media.Playback.MediaPlayer 的本地 Dolby Atmos（E-AC-3 JOC）解码后端。
/// 优先直接消费 PlaybackCacheService 暴露的 127.0.0.1 本地 Range 代理 URL，零重复下载；
/// 若本地回环代理直开触发 MediaFailed（例如裸 .m4s 缺少 Content-Type: audio/mp4），
/// 自动回退一次改用 HttpRangeRandomAccessStream("audio/mp4") + MediaSource.CreateFromStream（仍走本地缓存）。
/// 仅在 BILIDESK_PLAY_CACHE=0 时直接走带 B 站 Referer/UA 的远端 HttpRangeRandomAccessStream。
/// 打开后检查 AudioTrackSupportInfo.DecoderStatus，若非 FullySupported 则返回 false 以便自动回退至路由 A。
/// </summary>
public sealed class WinRtDolbyAudioBackend : IAudioSinkBackend
{
    private sealed class MediaOpenFailedException(string message) : InvalidOperationException(message);

    private readonly MediaPlayer _player;
    private readonly WinRtAudioClock _clock;
    private readonly Action<string>? _log;
    private MediaSource? _mediaSource;
    private HttpRangeRandomAccessStream? _rangeStream;
    private volatile bool _starting;
    private volatile bool _disposed;

    public AudioRouteKind Route => AudioRouteKind.WinRtDolbyAtmos;
    public IAudioClock Clock => _clock;
    public event Action<string>? Faulted;

    public WinRtDolbyAudioBackend(Action<string>? log = null)
    {
        _log = log;
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AutoPlay = false,
            Volume = 1.0,
            IsMuted = false,
        };
        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.SeekCompleted += OnSeekCompleted;
        _clock = new WinRtAudioClock(new MediaPlaybackSessionProvider(_player.PlaybackSession));
    }

    public async Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;

        try
        {
            var probe = await WinRtDolbyCapabilityDetector.ProbeAsync().ConfigureAwait(false);
            if (!probe.Supported)
            {
                Faulted?.Invoke(probe.FailureReason ?? "未检测到可用 E-AC-3 解码器");
                return false;
            }

            var selectedDecoder = string.IsNullOrWhiteSpace(probe.DecoderDisplayName)
                ? "未知"
                : probe.DecoderDisplayName;
            Log($"WinRT 杜比后端探测通过，选用解码器: {selectedDecoder} (status={probe.DecoderStatusName ?? "Unknown"}, inboxOnly={probe.IsInboxFallbackOnly})");

            var sourceMode = AudioSinkRouter.ResolveWinRtSourceMode(request);
            if (sourceMode == WinRtAudioSourceMode.None)
            {
                Faulted?.Invoke("WinRT 杜比后端无可用音轨地址");
                return false;
            }

            var effRef = string.IsNullOrWhiteSpace(request.Referrer)
                ? FlyleafOptionsBuilder.DefaultReferrer
                : request.Referrer!.Trim();
            var effUa = string.IsNullOrWhiteSpace(request.UserAgent)
                ? FlyleafOptionsBuilder.DefaultUserAgent
                : request.UserAgent!.Trim();

            ReleaseSources();

            _starting = true;
            try
            {
                MediaPlaybackItem item;
                if (sourceMode == WinRtAudioSourceMode.LoopbackProxy)
                {
                    var uriText = !string.IsNullOrWhiteSpace(request.ProxyAudioUrl)
                        && Uri.TryCreate(request.ProxyAudioUrl, UriKind.Absolute, out var pUri)
                        && (pUri.IsFile || (!request.PlayCacheDisabled && pUri.IsLoopback))
                        ? request.ProxyAudioUrl!
                        : request.OriginalAudioUrl!;
                    var proxyUri = new Uri(uriText);
                    _mediaSource = MediaSource.CreateFromUri(proxyUri);

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    try
                    {
                        item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                    }
                    catch (MediaOpenFailedException ex) when (
                        !_disposed
                        && !cancellationToken.IsCancellationRequested
                        && IsLoopbackHttpUri(proxyUri))
                    {
                        Log($"WinRT 回环代理直开失败，自动回退 HttpRangeRandomAccessStream(audio/mp4): {ex.Message}");
                        ReleaseSources();
                        _rangeStream = await HttpRangeRandomAccessStream.OpenAsync(
                            proxyUri,
                            effRef,
                            effUa,
                            "audio/mp4",
                            cancellationToken: cancellationToken).ConfigureAwait(false);

                        cancellationToken.ThrowIfCancellationRequested();
                        if (_disposed)
                        {
                            ReleaseSources();
                            return false;
                        }

                        _mediaSource = MediaSource.CreateFromStream(_rangeStream, _rangeStream.ContentType);
                        item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    var url = request.OriginalAudioUrl ?? request.ProxyAudioUrl!;
                    _rangeStream = await HttpRangeRandomAccessStream.OpenAsync(
                        new Uri(url),
                        effRef,
                        effUa,
                        "audio/mp4",
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        ReleaseSources();
                        return false;
                    }

                    _mediaSource = MediaSource.CreateFromStream(_rangeStream, _rangeStream.ContentType);
                    item = await OpenAndWaitAsync(_mediaSource, cancellationToken).ConfigureAwait(false);
                }

                if (_disposed)
                {
                    ReleaseSources();
                    return false;
                }

                var audioTracks = item.AudioTracks;
                if (audioTracks.Count == 0)
                {
                    Faulted?.Invoke("WinRT MediaPlayer 未检测到有效音轨");
                    ReleaseSources();
                    return false;
                }

                var support = audioTracks[0].SupportInfo;
                var eval = WinRtDolbyCapabilityDetector.EvaluateTrackSupport(
                    support.DecoderStatus,
                    hasNonInboxAtmosDecoder: probe.Supported && !probe.IsInboxFallbackOnly,
                    decoderDisplayName: probe.DecoderDisplayName);
                if (!eval.Supported)
                {
                    Faulted?.Invoke(eval.FailureReason ?? "音轨解码能力检查未通过");
                    ReleaseSources();
                    return false;
                }

                Log($"WinRT 音轨解码校验通过，解码器: {eval.DecoderDisplayName ?? selectedDecoder} (status={eval.DecoderStatusName ?? "Unknown"}, inboxOnly={eval.IsInboxFallbackOnly})");
            }
            finally
            {
                _starting = false;
            }

            _clock.IsActive = true;
            _clock.IsDiscontinuous = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            ReleaseSources();
            return false;
        }
        catch (Exception ex)
        {
            Faulted?.Invoke($"WinRT 杜比后端启动失败: {ex.Message}");
            ReleaseSources();
            return false;
        }
    }

    private static bool IsLoopbackHttpUri(Uri uri)
        => uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task<MediaPlaybackItem> OpenAndWaitAsync(MediaSource mediaSource, CancellationToken cancellationToken)
    {
        var openedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleOpened(MediaPlayer s, object a) => openedTcs.TrySetResult(true);
        void HandleFailed(MediaPlayer s, MediaPlayerFailedEventArgs a)
            => openedTcs.TrySetException(new MediaOpenFailedException($"WinRT MediaPlayer 打开失败: {a.Error} ({a.ErrorMessage})"));

        _player.MediaOpened += HandleOpened;
        _player.MediaFailed += HandleFailed;
        try
        {
            var item = new MediaPlaybackItem(mediaSource);
            _player.Source = item;

            // 等待 MediaPlayer 完成管线打开后再校验音轨解码能力，确保后续 Seek/倍速立即生效
            await openedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
            return item;
        }
        finally
        {
            _player.MediaOpened -= HandleOpened;
            _player.MediaFailed -= HandleFailed;
        }
    }

    private void Log(string message)
    {
        var handler = _log;
        if (handler == null) return;
        try { handler(message); } catch { }
    }

    public void Play()
    {
        if (_disposed) return;
        _clock.NotifyPauseResume();
        try { _player.Play(); } catch { }
    }

    public void Pause()
    {
        if (_disposed) return;
        _clock.NotifyPauseResume();
        try { _player.Pause(); } catch { }
    }

    public void Seek(double seconds)
    {
        if (_disposed || !double.IsFinite(seconds) || seconds < 0) return;
        try
        {
            var target = TimeSpan.FromSeconds(seconds);
            _clock.NotifySeek(target.Ticks);
            _player.PlaybackSession.Position = target;
        }
        catch { }
    }

    public void SetVolume(double volume)
    {
        if (_disposed) return;
        try { _player.Volume = Math.Clamp(volume / 100.0, 0.0, 1.0); } catch { }
    }

    public void SetMute(bool mute)
    {
        if (_disposed) return;
        try { _player.IsMuted = mute; } catch { }
    }

    public void SetPlaybackRate(double rate)
    {
        if (_disposed || !double.IsFinite(rate) || rate <= 0) return;
        try { _player.PlaybackSession.PlaybackRate = rate; } catch { }
    }

    public void Stop()
    {
        _clock.IsActive = false;
        if (_disposed) return;
        try { _player.Pause(); } catch { }
        try { _player.Source = null; } catch { }
        ReleaseSources();
    }

    private void OnSeekCompleted(MediaPlaybackSession sender, object args)
    {
        if (_disposed) return;
        _clock.NotifySeekCompleted();
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (_disposed || _starting) return;
        Faulted?.Invoke($"WinRT MediaPlayer 播放失败: {args.Error} ({args.ErrorMessage})");
    }

    private void ReleaseSources(bool clearPlayerSource = true)
    {
        if (clearPlayerSource)
        {
            try { _player.Source = null; } catch { }
        }
        try { _mediaSource?.Dispose(); } catch { }
        _mediaSource = null;
        try { _rangeStream?.Dispose(); } catch { }
        _rangeStream = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.Detach();
        _player.MediaFailed -= OnMediaFailed;
        _player.PlaybackSession.SeekCompleted -= OnSeekCompleted;
        try { _player.Pause(); } catch { }
        try { _player.Source = null; } catch { }
        ReleaseSources(clearPlayerSource: false);
        try { _player.Dispose(); } catch { }
    }

    private sealed class MediaPlaybackSessionProvider(MediaPlaybackSession session) : IWinRtPositionProvider
    {
        public TimeSpan Position => session.Position;
        public double PlaybackRate => session.PlaybackRate;
        public bool IsPlaying => session.PlaybackState == MediaPlaybackState.Playing;
    }
}
