using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Web.Http;

namespace BiliDesk.Services.Playback.Audio;

/// <summary>
/// 路由 B：基于 WinRT Windows.Media.Playback.MediaPlayer 的本地 Dolby Atmos（E-AC-3 JOC）解码后端。
/// 优先直接消费 PlaybackCacheService 暴露的 127.0.0.1 本地 Range 代理 URL，零重复下载；
/// 仅在 BILIDESK_PLAY_CACHE=0 时回退至附带 B 站 HTTP Header 的 AdaptiveMediaSource。
/// 打开后检查 AudioTrackSupportInfo.DecoderStatus，若无 Dolby Access 扩展支持则立即返回 false 以便自动回退至路由 A。
/// </summary>
public sealed class WinRtDolbyAudioBackend : IAudioSinkBackend
{
    private readonly MediaPlayer _player;
    private readonly WinRtAudioClock _clock;
    private MediaSource? _mediaSource;
    private AdaptiveMediaSource? _adaptiveSource;
    private HttpClient? _httpClient;
    private bool _disposed;

    public AudioRouteKind Route => AudioRouteKind.WinRtDolbyAtmos;
    public IAudioClock Clock => _clock;
    public event Action<string>? Faulted;

    public WinRtDolbyAudioBackend()
    {
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AutoPlay = false,
            Volume = 1.0,
            IsMuted = false,
        };
        _player.MediaFailed += OnMediaFailed;
        _clock = new WinRtAudioClock(new MediaPlaybackSessionProvider(_player.PlaybackSession));
    }

    public async Task<bool> StartAsync(AudioRouteRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;

        try
        {
            var probe = await WinRtDolbyCapabilityDetector.ProbeAsync().ConfigureAwait(false);
            if (!probe.Supported || probe.IsInboxFallbackOnly)
            {
                Faulted?.Invoke(probe.FailureReason ?? "未检测到 Dolby Access 解码扩展");
                return false;
            }

            var sourceMode = AudioSinkRouter.ResolveWinRtSourceMode(request);
            if (sourceMode == WinRtAudioSourceMode.None)
            {
                Faulted?.Invoke("WinRT 杜比后端无可用音轨地址");
                return false;
            }

            ReleaseSources();

            if (sourceMode == WinRtAudioSourceMode.LoopbackProxy)
            {
                _mediaSource = MediaSource.CreateFromUri(new Uri(request.ProxyAudioUrl!));
            }
            else
            {
                var url = request.OriginalAudioUrl ?? request.ProxyAudioUrl!;
                _httpClient = new HttpClient();
                var effRef = string.IsNullOrWhiteSpace(request.Referrer)
                    ? FlyleafOptionsBuilder.DefaultReferrer
                    : request.Referrer!.Trim();
                var effUa = string.IsNullOrWhiteSpace(request.UserAgent)
                    ? FlyleafOptionsBuilder.DefaultUserAgent
                    : request.UserAgent!.Trim();
                _httpClient.DefaultRequestHeaders.Referer = new Uri(effRef);
                _httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd(effUa);

                var adaptiveResult = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(url), _httpClient);
                if (adaptiveResult.Status != AdaptiveMediaSourceCreationStatus.Success || adaptiveResult.MediaSource == null)
                {
                    Faulted?.Invoke($"AdaptiveMediaSource 创建失败: {adaptiveResult.Status}");
                    ReleaseSources();
                    return false;
                }
                _adaptiveSource = adaptiveResult.MediaSource;
                _mediaSource = MediaSource.CreateFromAdaptiveMediaSource(_adaptiveSource);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var item = new MediaPlaybackItem(_mediaSource);
            _player.Source = item;

            // 等待媒体打开并检查 AudioTrackSupportInfo.DecoderStatus
            await _mediaSource.OpenAsync().AsTask(cancellationToken).WaitAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);

            var audioTracks = item.AudioTracks;
            if (audioTracks.Count > 0)
            {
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

    public void Play()
    {
        if (_disposed) return;
        try { _player.Play(); } catch { }
    }

    public void Pause()
    {
        if (_disposed) return;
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

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (_disposed) return;
        Faulted?.Invoke($"WinRT MediaPlayer 播放失败: {args.Error} ({args.ErrorMessage})");
    }

    private void ReleaseSources()
    {
        try { _mediaSource?.Dispose(); } catch { }
        _mediaSource = null;
        try { _adaptiveSource?.Dispose(); } catch { }
        _adaptiveSource = null;
        try { _httpClient?.Dispose(); } catch { }
        _httpClient = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.IsActive = false;
        _player.MediaFailed -= OnMediaFailed;
        ReleaseSources();
        try { _player.Dispose(); } catch { }
    }

    private sealed class MediaPlaybackSessionProvider(MediaPlaybackSession session) : IWinRtPositionProvider
    {
        public TimeSpan Position => session.Position;
        public double PlaybackRate => session.PlaybackRate;
        public bool IsPlaying => session.PlaybackState == MediaPlaybackState.Playing;
    }
}
