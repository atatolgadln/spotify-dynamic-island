using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Services;

public sealed class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private string? _lastArtTrackKey;
    private BitmapImage? _lastAlbumArt;
    private Color _lastAccentColor = Color.FromRgb(29, 185, 84);
    private const int MaxArtworkBytes = 8 * 1024 * 1024; // 8 MB cap against oversized SMTC artwork streams
    private long _pushVersion;
    private bool _disposed;

    public bool SpotifyOnly { get; private set; } = true;

    public event Action<TrackInfo?>? TrackChanged;

    public async Task InitializeAsync()
    {
        _sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        if (_sessionManager is not null)
        {
            _sessionManager.CurrentSessionChanged += OnCurrentSessionChanged;
            _sessionManager.SessionsChanged += OnSessionsChanged;
        }

        RefreshActiveSession();
    }

    public void SetSpotifyOnly(bool value)
    {
        if (SpotifyOnly == value)
        {
            return;
        }

        SpotifyOnly = value;
        RefreshActiveSession();
    }

    public async Task PlayPauseAsync()
    {
        var session = _activeSession;
        if (session is not null)
        {
            await session.TryTogglePlayPauseAsync().AsTask();
        }
    }

    public async Task NextTrackAsync()
    {
        var session = _activeSession;
        if (session is not null)
        {
            await session.TrySkipNextAsync().AsTask();
        }
    }

    public async Task PreviousTrackAsync()
    {
        var session = _activeSession;
        if (session is not null)
        {
            await session.TrySkipPreviousAsync().AsTask();
        }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        var session = _activeSession;
        if (session is not null)
        {
            var timeline = session.GetTimelineProperties();
            if (timeline is not null && timeline.EndTime > TimeSpan.Zero)
            {
                var clamped = position < TimeSpan.Zero ? TimeSpan.Zero :
                              position > timeline.EndTime ? timeline.EndTime : position;
                await session.TryChangePlaybackPositionAsync(clamped.Ticks).AsTask();
            }
        }
    }

    public async Task<bool> ToggleShuffleAsync()
    {
        var session = _activeSession;
        if (session is null)
        {
            return false;
        }

        try
        {
            var playback = session.GetPlaybackInfo();
            bool target = !(playback?.IsShuffleActive == true);
            bool ok = await session.TryChangeShuffleActiveAsync(target).AsTask();
            if (ok)
            {
                _ = PushCurrentTrackAsync();
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CycleRepeatModeAsync()
    {
        var session = _activeSession;
        if (session is null)
        {
            return false;
        }

        try
        {
            var current = session.GetPlaybackInfo()?.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
            var next = current switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.None => Windows.Media.MediaPlaybackAutoRepeatMode.List,
                Windows.Media.MediaPlaybackAutoRepeatMode.List => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
                _ => Windows.Media.MediaPlaybackAutoRepeatMode.None,
            };

            bool ok = await session.TryChangeAutoRepeatModeAsync(next).AsTask();
            if (ok)
            {
                _ = PushCurrentTrackAsync();
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _activeSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _activeSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            _activeSession = null;
        }

        if (_sessionManager is not null)
        {
            _sessionManager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _sessionManager.SessionsChanged -= OnSessionsChanged;
            _sessionManager = null;
        }
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        RefreshActiveSession();
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        SessionsChangedEventArgs args)
    {
        RefreshActiveSession();
    }

    private void RefreshActiveSession()
    {
        var candidate = PickSession(_sessionManager);
        var previous = _activeSession;
        _activeSession = candidate;

        if (previous != _activeSession)
        {
            if (previous is not null)
            {
                previous.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                previous.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                previous.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }

            if (_activeSession is not null)
            {
                _activeSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _activeSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
                _activeSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            }
        }

        _ = PushCurrentTrackAsync();
    }

    private GlobalSystemMediaTransportControlsSession? PickSession(
        GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        if (manager is null)
        {
            return null;
        }

        var sessions = manager.GetSessions();
        if (sessions is null || sessions.Count == 0)
        {
            return null;
        }

        static bool IsSpotify(GlobalSystemMediaTransportControlsSession s) =>
            s.SourceAppUserModelId?.Contains("spotify", StringComparison.OrdinalIgnoreCase) == true;

        static bool IsPlaying(GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                return s.GetPlaybackInfo()?.PlaybackStatus ==
                       GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch
            {
                return false;
            }
        }

        if (SpotifyOnly)
        {
            return sessions.FirstOrDefault(s => IsSpotify(s) && IsPlaying(s))
                ?? sessions.FirstOrDefault(IsSpotify);
        }

        // All-media mode: prefer the current session if playing, then ANY playing session
        // (e.g. Disney+/YouTube in browser even if Spotify is paused in the background),
        // then Windows' current session, then Spotify, then first available.
        var current = manager.GetCurrentSession();
        if (current is not null && IsPlaying(current))
        {
            return current;
        }

        var anyPlaying = sessions.FirstOrDefault(IsPlaying);
        if (anyPlaying is not null)
        {
            return anyPlaying;
        }

        return current ?? sessions.FirstOrDefault(IsSpotify) ?? sessions[0];
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        _ = PushCurrentTrackAsync();
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        // If current session paused while All-Media mode is active, switch to any other playing session.
        if (!SpotifyOnly && sender.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            RefreshActiveSession();
            return;
        }

        _ = PushCurrentTrackAsync();
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args)
    {
        _ = PushCurrentTrackAsync();
    }

    private async Task PushCurrentTrackAsync()
    {
        if (_disposed)
        {
            return;
        }

        long version = System.Threading.Interlocked.Increment(ref _pushVersion);
        var session = _activeSession;
        if (session is null)
        {
            if (!_disposed && version == System.Threading.Interlocked.Read(ref _pushVersion))
            {
                TrackChanged?.Invoke(null);
            }
            return;
        }

        try
        {
            var mediaProperties = await session.TryGetMediaPropertiesAsync();
            var timeline = session.GetTimelineProperties();
            var playback = session.GetPlaybackInfo();

            if (mediaProperties is null)
            {
                return;
            }

            var title = mediaProperties.Title ?? string.Empty;
            var artist = mediaProperties.Artist ?? string.Empty;
            var album = mediaProperties.AlbumTitle ?? string.Empty;
            var trackKey = $"{artist.Trim().ToLowerInvariant()}||{title.Trim().ToLowerInvariant()}";

            var timelineUpdatedAt = DateTimeOffset.UtcNow;
            if (timeline is not null && timeline.LastUpdatedTime > DateTimeOffset.MinValue)
            {
                var delta = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                if (delta >= TimeSpan.FromSeconds(-5) && delta < TimeSpan.FromHours(12))
                {
                    timelineUpdatedAt = timeline.LastUpdatedTime;
                }
            }

            BitmapImage? albumArt;
            Color accentColor;
            if (string.Equals(trackKey, _lastArtTrackKey, StringComparison.Ordinal) && _lastAlbumArt is not null)
            {
                albumArt = _lastAlbumArt;
                accentColor = _lastAccentColor;
            }
            else if (mediaProperties.Thumbnail is not null)
            {
                (albumArt, accentColor) = await LoadAlbumArtAsync(mediaProperties.Thumbnail);
                _lastArtTrackKey = trackKey;
                _lastAlbumArt = albumArt;
                _lastAccentColor = accentColor;
            }
            else
            {
                albumArt = null;
                accentColor = Color.FromRgb(29, 185, 84);
                _lastArtTrackKey = trackKey;
                _lastAlbumArt = null;
                _lastAccentColor = accentColor;
            }

            var repeatMode = playback?.AutoRepeatMode switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.List => RepeatMode.List,
                Windows.Media.MediaPlaybackAutoRepeatMode.Track => RepeatMode.Track,
                _ => RepeatMode.None,
            };

            var track = new TrackInfo
            {
                Title = title,
                Artist = artist,
                Album = album,
                SourceAppId = session.SourceAppUserModelId ?? string.Empty,
                IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                IsShuffleActive = playback?.IsShuffleActive == true,
                RepeatMode = repeatMode,
                CanShuffle = playback?.Controls?.IsShuffleEnabled == true,
                CanRepeat = playback?.Controls?.IsRepeatEnabled == true,
                Position = timeline is not null ? Normalize(timeline.Position) : TimeSpan.Zero,
                Duration = timeline is not null ? Normalize(timeline.EndTime) : TimeSpan.Zero,
                TimelineUpdatedAt = timelineUpdatedAt,
                AlbumArt = albumArt,
                AccentColor = accentColor,
            };

            if (_disposed || version != System.Threading.Interlocked.Read(ref _pushVersion))
            {
                return;
            }

            TrackChanged?.Invoke(track);
        }
        catch
        {
            // Transport controls can throw transiently; ignore and keep last known state.
        }
    }

    private static TimeSpan Normalize(TimeSpan value)
    {
        return value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    private static async Task<(BitmapImage? image, Color accent)> LoadAlbumArtAsync(IRandomAccessStreamReference source)
    {
        using var stream = await source.OpenReadAsync();
        if (stream.Size > MaxArtworkBytes)
        {
            return (null, Color.FromRgb(29, 185, 84));
        }

        using var memory = new MemoryStream();
        using var readStream = stream.AsStreamForRead();
        var chunk = new byte[16 * 1024];
        int totalRead = 0;
        int read;
        while ((read = await readStream.ReadAsync(chunk)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxArtworkBytes)
            {
                return (null, Color.FromRgb(29, 185, 84));
            }
            memory.Write(chunk, 0, read);
        }
        memory.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 256;
        image.StreamSource = memory;
        image.EndInit();
        image.Freeze();

        var accent = ExtractAccentColor(image);
        return (image, accent);
    }

    private static Color ExtractAccentColor(BitmapImage image)
    {
        var fallback = Color.FromRgb(29, 185, 84);
        try
        {
            BitmapSource source = (image.Format == PixelFormats.Bgra32 ||
                                   image.Format == PixelFormats.Pbgra32 ||
                                   image.Format == PixelFormats.Bgr32)
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

            int stride = source.PixelWidth * 4;
            var pixels = new byte[stride * source.PixelHeight];
            source.CopyPixels(pixels, stride, 0);

            const int HueBins = 24;
            var binScores = new double[HueBins];
            var binRSum = new double[HueBins];
            var binGSum = new double[HueBins];
            var binBSum = new double[HueBins];

            for (int i = 0; i + 3 < pixels.Length; i += 16) // stride of 4 pixels
            {
                if (pixels[i + 3] < 128) continue;

                double r = pixels[i + 2] / 255.0;
                double g = pixels[i + 1] / 255.0;
                double b = pixels[i] / 255.0;

                RgbToHsv(r, g, b, out double h, out double s, out double v);

                // Skip near-black, near-white, and low-saturation pixels
                if (v < 0.18 || s < 0.20 || (v > 0.92 && s < 0.25))
                {
                    continue;
                }

                // Favor saturated colors with mid-high brightness
                double valueScore = v < 0.55 ? (v / 0.55) : (1.0 - (v - 0.55) * 0.25);
                double weight = (s * s) * (0.25 + 0.75 * valueScore);

                int bin = (int)(h / 15.0) % HueBins;
                binScores[bin] += weight;
                binRSum[bin] += r * weight;
                binGSum[bin] += g * weight;
                binBSum[bin] += b * weight;
            }

            int bestBin = -1;
            double bestScore = 0.0;
            for (int i = 0; i < HueBins; i++)
            {
                if (binScores[i] > bestScore)
                {
                    bestScore = binScores[i];
                    bestBin = i;
                }
            }

            if (bestBin < 0 || bestScore <= 0.0)
            {
                return fallback;
            }

            double domR = binRSum[bestBin] / bestScore;
            double domG = binGSum[bestBin] / bestScore;
            double domB = binBSum[bestBin] / bestScore;

            RgbToHsv(domR, domG, domB, out double domH, out double domS, out double domV);
            domS = Math.Clamp(domS, 0.45, 1.0);
            domV = Math.Clamp(domV, 0.65, 1.0);

            return HsvToColor(domH, domS, domV);
        }
        catch
        {
            // Fall back to Spotify green on any decoding issue.
            return fallback;
        }
    }

    private static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        v = max;
        s = max <= 0.0001 ? 0.0 : delta / max;

        if (delta <= 0.0001)
        {
            h = 0.0;
            return;
        }

        if (max == r)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (h < 0.0) h += 360.0;
        if (h >= 360.0) h -= 360.0;
    }

    private static Color HsvToColor(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double c = v * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = v - c;

        double r1, g1, b1;
        if (h < 60.0) (r1, g1, b1) = (c, x, 0.0);
        else if (h < 120.0) (r1, g1, b1) = (x, c, 0.0);
        else if (h < 180.0) (r1, g1, b1) = (0.0, c, x);
        else if (h < 240.0) (r1, g1, b1) = (0.0, x, c);
        else if (h < 300.0) (r1, g1, b1) = (x, 0.0, c);
        else (r1, g1, b1) = (c, 0.0, x);

        byte r = (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255);
        return Color.FromRgb(r, g, b);
    }
}
