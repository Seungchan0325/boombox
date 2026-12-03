using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Boombox.Core;
using Boombox.Core.Models;

namespace Boombox.InnerTube.Telemetry;

/// <summary>
/// Reports YouTube Music playback history telemetry (api/stats/playback -> api/stats/watchtime)
/// so Boombox listening activity syncs to YouTube Music History, Listen Again, and Recap.
/// </summary>
public sealed partial class PlaybackTelemetryReporter : IDisposable
{
    private const string CpnAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private readonly HttpClient _httpClient;
    private readonly InnerTubeClient _innerTube;
    private readonly Lock _gate = new();

    private string? _activeVideoId;
    private string? _cpn;
    private PlaybackTrackingUrls? _trackingUrls;
    private int _itag;
    private double _durationSeconds;
    private DateTimeOffset _sessionStartUtc;
    private double _segmentStartSeconds;
    private double _lastPositionSeconds;
    private double _accumulatedPlayingSeconds;
    private DateTimeOffset _lastTickUtc;
    private DateTimeOffset _lastWatchtimeSentUtc;
    private int _watchtimeCount;
    private bool _playbackBeaconSent;
    private bool _wasPlaying;
    private double _volume = 0.8;
    private bool _isMuted;
    private bool _disposed;

    public PlaybackTelemetryReporter(HttpClient httpClient, InnerTubeClient innerTube)
    {
        _httpClient = httpClient;
        _innerTube = innerTube;
    }

    /// <returns>The session id, for <see cref="AttachTrackingUrls"/>; null after dispose.</returns>
    public string? StartTrackSession(Track track, ResolvedAudioStream stream)
    {
        string? finalizeUrl = null;
        string sessionId;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            finalizeUrl = BuildPendingFinalWatchtimeUrlLocked();

            _activeVideoId = track.VideoId;
            _cpn = sessionId = GenerateCpn();
            _trackingUrls = stream.TrackingUrls;
            _itag = stream.Itag;
            _durationSeconds = track.Duration.TotalSeconds;
            _sessionStartUtc = DateTimeOffset.UtcNow;
            _segmentStartSeconds = 0;
            _lastPositionSeconds = 0;
            _accumulatedPlayingSeconds = 0;
            _lastTickUtc = _sessionStartUtc;
            _lastWatchtimeSentUtc = _sessionStartUtc;
            _watchtimeCount = 0;
            _playbackBeaconSent = false;
            _wasPlaying = false;
        }

        if (finalizeUrl is not null)
        {
            FireBeaconAsync(finalizeUrl);
        }

        return sessionId;
    }

    /// <summary>
    /// Supplies the tracking URLs for a session started without them (playing from the smart cache).
    /// Ignored if another session has started since.
    /// </summary>
    public void AttachTrackingUrls(string sessionId, PlaybackTrackingUrls urls)
    {
        lock (_gate)
        {
            if (!_disposed && _activeVideoId is not null && _trackingUrls is null &&
                string.Equals(_cpn, sessionId, StringComparison.Ordinal))
            {
                _trackingUrls = urls;
            }
        }
    }

    public void OnSnapshot(PlaybackSnapshot snapshot)
    {
        string? urlToSend = null;
        lock (_gate)
        {
            if (_disposed || snapshot.CurrentTrack is null || _trackingUrls is null)
            {
                return;
            }

            if (!string.Equals(snapshot.CurrentTrack.VideoId, _activeVideoId, StringComparison.Ordinal))
            {
                return;
            }

            if (snapshot.Duration > TimeSpan.Zero)
            {
                _durationSeconds = snapshot.Duration.TotalSeconds;
            }

            _volume = snapshot.Volume;
            _isMuted = snapshot.IsMuted;

            var now = DateTimeOffset.UtcNow;
            var pos = snapshot.Position.TotalSeconds;
            var isPlaying = snapshot.Status == PlaybackStatus.Playing;

            // Detect user seek (jump > 2.5s while already playing)
            if (_wasPlaying && _playbackBeaconSent && Math.Abs(pos - _lastPositionSeconds) > 2.5)
            {
                urlToSend = BuildWatchtimeUrlLocked(_segmentStartSeconds, _lastPositionSeconds, pos, isPlaying ? "playing" : "paused", isFinal: false);
                _segmentStartSeconds = pos;
                _lastWatchtimeSentUtc = now;
            }
            else if (!_wasPlaying && Math.Abs(pos - _lastPositionSeconds) > 2.5)
            {
                // Seek while paused: nothing between the old and new position was watched, so
                // the next segment must start here instead of at the pre-seek position.
                _segmentStartSeconds = pos;
            }

            if (isPlaying)
            {
                if (_wasPlaying)
                {
                    var delta = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0, 2.0);
                    _accumulatedPlayingSeconds += delta;
                }

                // Wait until >= 2 seconds of actual playback before reporting stats/playback
                if (!_playbackBeaconSent && _accumulatedPlayingSeconds >= 2.0)
                {
                    _playbackBeaconSent = true;
                    _lastWatchtimeSentUtc = now;
                    urlToSend ??= BuildPlaybackUrlLocked(pos);
                }
                else if (_playbackBeaconSent && urlToSend is null)
                {
                    var intervalSeconds = _watchtimeCount < 3 ? 10.0 : 40.0;
                    if ((now - _lastWatchtimeSentUtc).TotalSeconds >= intervalSeconds && pos > _segmentStartSeconds + 0.5)
                    {
                        urlToSend = BuildWatchtimeUrlLocked(_segmentStartSeconds, pos, pos, "playing", isFinal: false);
                        _segmentStartSeconds = pos;
                        _lastWatchtimeSentUtc = now;
                        _watchtimeCount++;
                    }
                }
            }
            else if (_wasPlaying && _playbackBeaconSent && snapshot.Status == PlaybackStatus.Paused)
            {
                if (pos > _segmentStartSeconds + 0.5)
                {
                    urlToSend = BuildWatchtimeUrlLocked(_segmentStartSeconds, pos, pos, "paused", isFinal: false);
                    _segmentStartSeconds = pos;
                    _lastWatchtimeSentUtc = now;
                }
            }

            _wasPlaying = isPlaying;
            _lastPositionSeconds = pos;
            _lastTickUtc = now;
        }

        if (urlToSend is not null)
        {
            FireBeaconAsync(urlToSend);
        }
    }

    public void CompleteCurrentSession()
    {
        string? finalUrl;
        lock (_gate)
        {
            finalUrl = BuildPendingFinalWatchtimeUrlLocked();
            _activeVideoId = null;
            _trackingUrls = null;
            _playbackBeaconSent = false;
            _wasPlaying = false;
        }

        if (finalUrl is not null)
        {
            FireBeaconAsync(finalUrl);
        }
    }

    private string? BuildPendingFinalWatchtimeUrlLocked()
    {
        if (!_playbackBeaconSent || _trackingUrls?.WatchtimeUrl is null)
        {
            return null;
        }

        var endPos = Math.Max(_segmentStartSeconds, _lastPositionSeconds);
        return BuildWatchtimeUrlLocked(_segmentStartSeconds, endPos, endPos, "paused", isFinal: true);
    }

    private string? BuildPlaybackUrlLocked(double currentPos)
    {
        if (string.IsNullOrWhiteSpace(_trackingUrls?.PlaybackUrl) || string.IsNullOrWhiteSpace(_cpn))
        {
            return null;
        }

        return AppendCommonParams(_trackingUrls.PlaybackUrl, currentPos);
    }

    private string? BuildWatchtimeUrlLocked(double st, double et, double cmt, string state, bool isFinal)
    {
        if (string.IsNullOrWhiteSpace(_trackingUrls?.WatchtimeUrl) || string.IsNullOrWhiteSpace(_cpn))
        {
            return null;
        }

        var baseUrl = AppendCommonParams(_trackingUrls.WatchtimeUrl, cmt);
        var sb = new StringBuilder(baseUrl);
        sb.Append("&st=").Append(st.ToString("F3", CultureInfo.InvariantCulture));
        sb.Append("&et=").Append(et.ToString("F3", CultureInfo.InvariantCulture));
        sb.Append("&state=").Append(state);
        if (isFinal)
        {
            sb.Append("&final=1");
        }

        return sb.ToString();
    }

    private string AppendCommonParams(string rawBaseUrl, double cmtSeconds)
    {
        var ctx = _innerTube.BuildContext();
        var rtSeconds = Math.Max(0, (DateTimeOffset.UtcNow - _sessionStartUtc).TotalSeconds);
        var normalizedUrl = rawBaseUrl.Replace("https://s.youtube.com/", "https://music.youtube.com/", StringComparison.OrdinalIgnoreCase);
        var sep = normalizedUrl.Contains('?') ? '&' : '?';

        var sb = new StringBuilder(normalizedUrl);
        sb.Append(sep).Append("cpn=").Append(Uri.EscapeDataString(_cpn!));
        sb.Append("&ver=2");
        sb.Append("&c=").Append(InnerTubeClient.WebRemixClientName);
        sb.Append("&cver=").Append(Uri.EscapeDataString(ctx.Client.ClientVersion));
        sb.Append("&el=detailpage");
        sb.Append("&hl=").Append(Uri.EscapeDataString(ctx.Client.Hl));
        sb.Append("&gl=").Append(Uri.EscapeDataString(ctx.Client.Gl));
        sb.Append("&rt=").Append(rtSeconds.ToString("F3", CultureInfo.InvariantCulture));
        sb.Append("&cmt=").Append(cmtSeconds.ToString("F3", CultureInfo.InvariantCulture));
        if (_durationSeconds > 0)
        {
            sb.Append("&len=").Append(_durationSeconds.ToString("F3", CultureInfo.InvariantCulture));
        }

        if (_itag > 0)
        {
            sb.Append("&afmt=").Append(_itag.ToString(CultureInfo.InvariantCulture));
        }

        sb.Append("&muted=").Append(_isMuted ? "1" : "0");
        sb.Append("&volume=").Append(((int)Math.Round(Math.Clamp(_volume, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private void FireBeaconAsync(string url)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Origin", InnerTubeClient.BaseOrigin);
                req.Headers.TryAddWithoutValidation("Referer", $"{InnerTubeClient.BaseOrigin}/");
                using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                DiagLog.Write("Telemetry", $"GET {req.RequestUri?.AbsolutePath} -> {(int)res.StatusCode}");
            }
            catch
            {
                // Silently ignore telemetry failures (e.g. offline playback).
            }
        });
    }

    public static string GenerateCpn()
    {
        Span<char> chars = stackalloc char[16];
        RandomNumberGenerator.GetItems(CpnAlphabet.AsSpan(), chars);
        return new string(chars);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            CompleteCurrentSession();
            _disposed = true;
        }
    }
}
