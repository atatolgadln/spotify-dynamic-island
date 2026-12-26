using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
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

    // Every currently known SMTC session. PlaybackInfoChanged is subscribed on ALL of them
    // (not just the active one) so a background app starting to play — e.g. Spotify
    // transitioning Paused -> Playing while another app is active — is detected immediately,
    // even when Windows does not raise SessionsChanged. Media/Timeline events stay scoped to
    // the active session only. Guarded by _sessionSync for thread-safety.
    private readonly List<GlobalSystemMediaTransportControlsSession> _trackedSessions = new();
    private readonly object _sessionSync = new();

    // When the user explicitly switches to a specific session, remember it so auto-priority
    // does not yank the UI away while it keeps playing. Cleared when the session disappears,
    // pauses while another session is playing, or when SpotifyOnly is toggled.
    private string? _pinnedSessionId;
    private GlobalSystemMediaTransportControlsSession? _pinnedSession;

    private string? _lastArtTrackKey;
    private BitmapImage? _lastAlbumArt;
    private AuroraPalette _lastPalette = AuroraPalette.Default;
    private const int MaxArtworkBytes = 8 * 1024 * 1024; // 8 MB cap against oversized SMTC artwork streams
    private long _pushVersion;
    private bool _disposed;

    // ---- "Launch Spotify Minimized & Play" --------------------------------
    // 0 = idle, 1 = a launch/resume attempt is in flight. Guarded with Interlocked
    // so rapid Play clicks never race two launches (or two SMTC resumes).
    private int _isLaunchingSpotify;
    private static readonly TimeSpan SpotifySessionWaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SpotifySessionPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SpotifyWindowMinimizeWatchDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan SpotifyWindowMinimizePollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan SpotifySmtcRegisterDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SpotifyAppCommandInterval = TimeSpan.FromMilliseconds(400);

    public bool SpotifyOnly { get; private set; } = true;

    public event Action<TrackInfo?>? TrackChanged;

    public async Task InitializeAsync()
    {
        // Capture the WPF dispatcher on the UI thread so SMTC events arriving on worker
        // threads are marshalled back for deterministic, race-free event subscription.
        try
        {
            _uiDispatcher = System.Windows.Application.Current?.Dispatcher;
        }
        catch
        {
            _uiDispatcher = null;
        }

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
        _pinnedSessionId = null;
        _pinnedSession = null;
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

    /// <summary>
    /// Resumes playback on the current SMTC session without blindly toggling it: if the
    /// session is already playing the call is a no-op, otherwise <c>TryPlay</c> is used
    /// (falling back to <c>TryTogglePlayPause</c> only when <c>TryPlay</c> is unsupported).
    /// Safe to call when no session is active.
    /// </summary>
    public Task<bool> TryPlayAsync()
    {
        var session = _activeSession ?? FindSpotifySession(_sessionManager);
        return session is null ? Task.FromResult(false) : TryPlayOnSessionAsync(session);
    }

    /// <summary>
    /// Fallback for callers that only know how to toggle: resumes the active session
    /// with <c>TryPlay</c> and toggles only when the session does not support <c>TryPlay</c>.
    /// No-op when nothing is active.
    /// </summary>
    public Task<bool> TryTogglePlayPauseAsync()
    {
        var session = _activeSession ?? FindSpotifySession(_sessionManager);
        if (session is null)
        {
            return Task.FromResult(false);
        }

        return TogglePlayPauseOnSessionAsync(session);
    }

    private static async Task<bool> TogglePlayPauseOnSessionAsync(
        GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            bool ok = await session.TryPlayAsync().AsTask().ConfigureAwait(false);
            if (!ok)
            {
                ok = await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);
            }

            return ok;
        }
        catch
        {
            Log.Warn("SMTC play/pause failed");
            return false;
        }
    }

    /// <summary>
    /// "Launch Spotify Minimized &amp; Play" — used when the user clicks Play while no
    /// media is active. If Spotify is not running it is started minimized (desktop exe
    /// first, then the Store alias, then the <c>spotify:</c> URI); Store/URI launches
    /// that briefly flash a window are pushed back to the taskbar. Then waits for the
    /// Spotify SMTC session to register and asks it to play. If Spotify is already
    /// running it simply waits for its session and plays (nudging the hidden main
    /// window with <c>WM_APPCOMMAND</c> if SMTC does not register).
    /// Never throws; returns <c>true</c> once a play request was issued.
    /// </summary>
    public async Task<bool> LaunchSpotifyAndPlayAsync()
    {
        if (_disposed)
        {
            return false;
        }

        // Atomic guard: only one launch/resume at a time. A click that arrives while
        // a launch is already in flight is ignored.
        if (Interlocked.CompareExchange(ref _isLaunchingSpotify, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            bool alreadyRunning;
            Process[] existing = GetSpotifyProcesses();
            try
            {
                alreadyRunning = existing.Length > 0;
            }
            finally
            {
                foreach (var p in existing)
                {
                    try { p.Dispose(); } catch { }
                }
            }

            if (!alreadyRunning)
            {
                if (!await LaunchSpotifyMinimizedAsync().ConfigureAwait(false))
                {
                    return false;
                }
            }

            // Store/URI launches (and cold starts of the desktop client that ignore
            // --minimized) may pop a main window; briefly watch for it and push it
            // back to the taskbar with SW_SHOWMINNOACTIVE while the SMTC session comes
            // up. Runs concurrently with the wait below.
            using var minimizeCts = new CancellationTokenSource();
            Task minimizeWatch = Task.Run(
                () => MinimizeSpotifyWindowsForStartupAsync(minimizeCts.Token));

            GlobalSystemMediaTransportControlsSession? session =
                await WaitForSpotifySessionAsync(SpotifySessionWaitTimeout).ConfigureAwait(false);

            if (session is null && alreadyRunning)
            {
                // Already running but SMTC never registered: nudge the process by
                // delivering a media command to its window, then give SMTC a little
                // more time to appear.
                _ = await TrySendMediaCommandToSpotifyAsync().ConfigureAwait(false);
                session = await WaitForSpotifySessionAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }

            if (session is not null)
            {
                ApplyActiveSession(session);
            }

            // Give a freshly started client a beat to finish initializing SMTC
            // play controls before we press Play.
            await Task.Delay(SpotifySmtcRegisterDelay).ConfigureAwait(false);

            bool played;
            if (session is not null)
            {
                played = await TryPlayOnSessionAsync(session).ConfigureAwait(false);
            }
            else
            {
                // No SMTC session at all (Spotify running hidden in the tray without
                // having registered, or SMTC unavailable): send WM_APPCOMMAND to its
                // window and treat that as the play attempt.
                played = await TrySendMediaCommandToSpotifyAsync().ConfigureAwait(false);
            }

            // Stop the minimize watcher so a slow launch does not keep it running.
            try
            {
                minimizeCts.Cancel();
                await minimizeWatch.ConfigureAwait(false);
            }
            catch
            {
                // Never let background minimization affect the result.
            }

            return played;
        }
        catch
        {
            Log.Warn("Launch Spotify and play failed");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _isLaunchingSpotify, 0);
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
            Log.Warn("Shuffle toggle failed");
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
            Log.Warn("Repeat mode cycle failed");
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

        // Unsubscribe PlaybackInfoChanged from every tracked session.
        List<GlobalSystemMediaTransportControlsSession> all;
        lock (_sessionSync)
        {
            all = new List<GlobalSystemMediaTransportControlsSession>(_trackedSessions);
            _trackedSessions.Clear();
        }

        foreach (var session in all)
        {
            try
            {
                session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            }
            catch
            {
                // Session may already be invalid.
            }
        }

        _pinnedSessionId = null;
        _pinnedSession = null;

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

    private static bool IsSpotifySession(GlobalSystemMediaTransportControlsSession s) =>
        IsSpotifyAppId(s.SourceAppUserModelId);

    /// <summary>
    /// True when an SMTC SourceAppUserModelId belongs to Spotify (e.g. "Spotify.exe",
    /// "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"). Shared with the lyrics gate so only
    /// Spotify tracks ever fetch or show lyrics.
    /// </summary>
    public static bool IsSpotifyAppId(string? sourceAppId) =>
        !string.IsNullOrWhiteSpace(sourceAppId) &&
        sourceAppId.Contains("spotify", StringComparison.OrdinalIgnoreCase);

    private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession s)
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

    /// <summary>
    /// Returns the ordered list of sessions shown by the switcher.
    /// SpotifyOnly: only Spotify sessions (playing first).
    /// All-media: playing Spotify first, then other playing sessions (playing order by app id),
    /// then non-playing Spotify, then other non-playing sessions (by app id).
    /// </summary>
    private List<GlobalSystemMediaTransportControlsSession> GetOrderedSessions(
        GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        var ordered = new List<GlobalSystemMediaTransportControlsSession>();
        if (manager is null)
        {
            return ordered;
        }

        GlobalSystemMediaTransportControlsSession[] raw;
        try
        {
            var live = manager.GetSessions();
            if (live is null || live.Count == 0)
            {
                return ordered;
            }
            raw = live.ToArray();
        }
        catch
        {
            Log.Warn("Media session enumeration failed");
            return ordered;
        }

        if (SpotifyOnly)
        {
            var spotify = raw.Where(IsSpotifySession).ToList();
            return spotify
                .OrderByDescending(IsSessionPlaying)
                .ThenBy(s => s.SourceAppUserModelId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var playingSpotify = new List<GlobalSystemMediaTransportControlsSession>();
        var playingOther = new List<GlobalSystemMediaTransportControlsSession>();
        var idleSpotify = new List<GlobalSystemMediaTransportControlsSession>();
        var idleOther = new List<GlobalSystemMediaTransportControlsSession>();

        foreach (var s in raw)
        {
            bool spotify = IsSpotifySession(s);
            bool playing = IsSessionPlaying(s);
            if (playing && spotify) playingSpotify.Add(s);
            else if (playing) playingOther.Add(s);
            else if (spotify) idleSpotify.Add(s);
            else idleOther.Add(s);
        }

        StringComparer appIdComparer = StringComparer.OrdinalIgnoreCase;
        playingSpotify.Sort((a, b) => appIdComparer.Compare(a.SourceAppUserModelId ?? string.Empty, b.SourceAppUserModelId ?? string.Empty));
        playingOther.Sort((a, b) => appIdComparer.Compare(a.SourceAppUserModelId ?? string.Empty, b.SourceAppUserModelId ?? string.Empty));
        idleSpotify.Sort((a, b) => appIdComparer.Compare(a.SourceAppUserModelId ?? string.Empty, b.SourceAppUserModelId ?? string.Empty));
        idleOther.Sort((a, b) => appIdComparer.Compare(a.SourceAppUserModelId ?? string.Empty, b.SourceAppUserModelId ?? string.Empty));

        ordered.AddRange(playingSpotify);
        ordered.AddRange(playingOther);
        ordered.AddRange(idleSpotify);
        ordered.AddRange(idleOther);
        return ordered;
    }

    /// <summary>
    /// Switches to the next (+1) or previous (-1) session in the ordered list.
    /// Only available in All-Media mode when more than one session exists.
    /// </summary>
    public bool SwitchSession(int delta)
    {
        if (SpotifyOnly || delta == 0)
        {
            return false;
        }

        var ordered = GetOrderedSessions(_sessionManager);
        int count = ordered.Count;
        if (count <= 1)
        {
            return false;
        }

        int currentIndex = -1;
        var active = _activeSession;
        if (active is not null)
        {
            currentIndex = ordered.FindIndex(s => ReferenceEquals(s, active));
            if (currentIndex < 0)
            {
                currentIndex = ordered.FindIndex(s =>
                    string.Equals(s.SourceAppUserModelId, active.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (currentIndex < 0)
        {
            currentIndex = 0;
        }

        int targetIndex = ((currentIndex + delta) % count + count) % count;
        var target = ordered[targetIndex];
        _pinnedSession = target;
        _pinnedSessionId = target.SourceAppUserModelId;

        ApplyActiveSession(target);
        _ = PushCurrentTrackAsync();
        return true;
    }

    /// <summary>
    /// Switches directly to the session at <paramref name="index"/> in the ordered list.
    /// </summary>
    public bool SelectSessionByIndex(int index)
    {
        if (SpotifyOnly || index < 0)
        {
            return false;
        }

        var ordered = GetOrderedSessions(_sessionManager);
        if (index >= ordered.Count)
        {
            return false;
        }

        var target = ordered[index];
        _pinnedSession = target;
        _pinnedSessionId = target.SourceAppUserModelId;

        ApplyActiveSession(target);
        _ = PushCurrentTrackAsync();
        return true;
    }

    private void ApplyActiveSession(GlobalSystemMediaTransportControlsSession? candidate)
    {
        var previous = _activeSession;
        _activeSession = candidate;

        if (ReferenceEquals(previous, candidate))
        {
            return;
        }

        if (previous is not null)
        {
            previous.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            previous.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }

        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _activeSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
    }

    /// <summary>
    /// Reconciles the tracked-session list with the manager's live sessions so
    /// PlaybackInfoChanged is subscribed on every currently known session.
    /// </summary>
    private void SyncTrackedSessions(GlobalSystemMediaTransportControlsSession[]? liveSessions)
    {
        GlobalSystemMediaTransportControlsSession[] current;
        try
        {
            current = liveSessions ?? _sessionManager?.GetSessions()?.ToArray() ?? Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }
        catch
        {
            current = Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }

        List<GlobalSystemMediaTransportControlsSession> toUnsubscribe = new();
        List<GlobalSystemMediaTransportControlsSession> toSubscribe = new();

        lock (_sessionSync)
        {
            foreach (var tracked in _trackedSessions)
            {
                if (!current.Any(s => ReferenceEquals(s, tracked)))
                {
                    toUnsubscribe.Add(tracked);
                }
            }

            foreach (var stale in toUnsubscribe)
            {
                _trackedSessions.Remove(stale);
            }

            foreach (var s in current)
            {
                if (!_trackedSessions.Any(t => ReferenceEquals(t, s)))
                {
                    _trackedSessions.Add(s);
                    toSubscribe.Add(s);
                }
            }
        }

        foreach (var s in toUnsubscribe)
        {
            try
            {
                s.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            }
            catch
            {
                // Session may already be invalid.
            }
        }

        foreach (var s in toSubscribe)
        {
            try
            {
                s.PlaybackInfoChanged += OnPlaybackInfoChanged;
            }
            catch
            {
                // Session may already be invalid.
            }
        }
    }

    // Thread-safe, coalesced refresh: multiple SMTC events arriving back-to-back on a
    // worker thread collapse into a single refresh on the UI dispatcher. The actual
    // event subscriptions are then applied on the WPF dispatcher thread, so subscribing
    // and unsubscribing the same COM event is never interleaved.
    private int _refreshQueued;
    private System.Windows.Threading.Dispatcher? _uiDispatcher;

    private void RefreshActiveSession()
    {
        if (_disposed)
        {
            return;
        }

        System.Windows.Threading.Dispatcher? dispatcher = _uiDispatcher;
        if (dispatcher is null)
        {
            try
            {
                dispatcher = System.Windows.Application.Current?.Dispatcher;
            }
            catch
            {
                dispatcher = null;
            }
        }

        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            if (dispatcher.CheckAccess())
            {
                RefreshActiveSessionCore();
            }
            else if (System.Threading.Interlocked.Exchange(ref _refreshQueued, 1) == 0)
            {
                try
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        System.Threading.Interlocked.Exchange(ref _refreshQueued, 0);
                        RefreshActiveSessionCore();
                    }));
                }
                catch
                {
                    System.Threading.Interlocked.Exchange(ref _refreshQueued, 0);
                    RefreshActiveSessionCore();
                }
            }
            else
            {
                // A refresh is already queued; make sure the latest state is pushed.
                _ = PushCurrentTrackAsync();
            }

            return;
        }

        RefreshActiveSessionCore();
    }

    private void RefreshActiveSessionCore()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var manager = _sessionManager;
            GlobalSystemMediaTransportControlsSession[]? liveSessions = null;
            if (manager is not null)
            {
                try
                {
                    liveSessions = manager.GetSessions()?.ToArray();
                }
                catch
                {
                    liveSessions = null;
                }
            }

            SyncTrackedSessions(liveSessions);

            var candidate = PickSession(manager, liveSessions);
            ApplyActiveSession(candidate);
        }
        catch
        {
            // SMTC can throw transiently; keep the last known active session.
            Log.Warn("SMTC active session refresh failed");
        }

        _ = PushCurrentTrackAsync();
    }

    private GlobalSystemMediaTransportControlsSession? PickSession(
        GlobalSystemMediaTransportControlsSessionManager? manager,
        GlobalSystemMediaTransportControlsSession[]? liveSessions = null)
    {
        if (manager is null)
        {
            return null;
        }

        var sessions = liveSessions;
        if (sessions is null || sessions.Length == 0)
        {
            try
            {
                var live = manager.GetSessions();
                if (live is null || live.Count == 0)
                {
                    return null;
                }
                sessions = live.ToArray();
            }
            catch
            {
                Log.Warn("Failed to read media sessions");
                return null;
            }
        }

        if (SpotifyOnly)
        {
            return sessions.FirstOrDefault(s => IsSpotifySession(s) && IsSessionPlaying(s))
                ?? sessions.FirstOrDefault(IsSpotifySession);
        }

        var current = manager.GetCurrentSession();

        // 1) Manual pin: keep the user-chosen session while it exists and is either playing
        //    or nothing else is playing. Drop the pin when it paused (someone else is playing)
        //    or when it disappeared.
        var pinnedRef = _pinnedSession;
        var pinned = _pinnedSessionId;
        if (pinnedRef is not null || !string.IsNullOrEmpty(pinned))
        {
            GlobalSystemMediaTransportControlsSession? pinnedSession = null;
            if (pinnedRef is not null)
            {
                pinnedSession = sessions.FirstOrDefault(s => ReferenceEquals(s, pinnedRef));
            }
            if (pinnedSession is null && !string.IsNullOrEmpty(pinned))
            {
                pinnedSession = sessions.FirstOrDefault(s =>
                    string.Equals(s.SourceAppUserModelId, pinned, StringComparison.OrdinalIgnoreCase));
            }

            if (pinnedSession is not null &&
                (IsSessionPlaying(pinnedSession) || !sessions.Any(IsSessionPlaying)))
            {
                _pinnedSession = pinnedSession;
                return pinnedSession;
            }

            _pinnedSession = null;
            _pinnedSessionId = null;
        }

        // 2) Auto-priority: Spotify always wins while it is playing, even when another
        //    media app is also playing.
        var spotifyPlaying = sessions.FirstOrDefault(s => IsSpotifySession(s) && IsSessionPlaying(s));
        if (spotifyPlaying is not null)
        {
            return spotifyPlaying;
        }

        // 3) Windows' current session if it is playing.
        if (current is not null && IsSessionPlaying(current))
        {
            return current;
        }

        // 4) Any other playing session.
        var anyPlaying = sessions.FirstOrDefault(IsSessionPlaying);
        if (anyPlaying is not null)
        {
            return anyPlaying;
        }

        // 5) Windows' current session even if paused.
        if (current is not null)
        {
            return current;
        }

        // 6) Any Spotify session, then the first available.
        return sessions.FirstOrDefault(IsSpotifySession) ?? sessions[0];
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
        if (_disposed)
        {
            return;
        }

        if (SpotifyOnly)
        {
            // Only the active session matters in Spotify-only mode; its playback state
            // (play/pause flag) must be reflected in the UI.
            if (ReferenceEquals(sender, _activeSession))
            {
                _ = PushCurrentTrackAsync();
            }
            return;
        }

        // All-Media mode.
        if (!ReferenceEquals(sender, _activeSession))
        {
            // A background session started playing. Switch immediately if Spotify gets
            // auto-priority (no manual pin) OR if the currently displayed session is idle/paused
            // so the island never stays flatlined while another media source is playing.
            if (IsSessionPlaying(sender))
            {
                bool spotifyPriority = IsSpotifySession(sender) && _pinnedSession is null && _pinnedSessionId is null;
                bool activeIdle = _activeSession is null || !IsSessionPlaying(_activeSession);
                if (spotifyPriority || activeIdle)
                {
                    RefreshActiveSession();
                }
            }
            return;
        }

        // Active session changed playback state.
        if (!IsSessionPlaying(sender))
        {
            // Active session paused/stopped: Let PickSession decide (stay on it if it was
            // explicitly pinned or nothing else is playing, otherwise switch to a playing one).
            RefreshActiveSession();
            return;
        }

        // Active session started/resumed playing (or its shuffle/repeat state changed).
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
            var sourceAppId = session.SourceAppUserModelId ?? string.Empty;

            // Include the source app in the artwork cache key so switching between sessions
            // (even with identical/empty metadata) never reuses stale artwork.
            var trackKey = $"{sourceAppId.Trim().ToLowerInvariant()}||{artist.Trim().ToLowerInvariant()}||{title.Trim().ToLowerInvariant()}";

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
            AuroraPalette palette;
            if (string.Equals(trackKey, _lastArtTrackKey, StringComparison.Ordinal) && _lastAlbumArt is not null)
            {
                albumArt = _lastAlbumArt;
                palette = _lastPalette;
            }
            else if (mediaProperties.Thumbnail is not null)
            {
                (albumArt, palette) = await LoadAlbumArtAsync(mediaProperties.Thumbnail);
                _lastArtTrackKey = trackKey;
                _lastAlbumArt = albumArt;
                _lastPalette = palette;
            }
            else
            {
                albumArt = null;
                palette = AuroraPalette.Default;
                _lastArtTrackKey = trackKey;
                _lastAlbumArt = null;
                _lastPalette = palette;
            }

            var repeatMode = playback?.AutoRepeatMode switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.List => RepeatMode.List,
                Windows.Media.MediaPlaybackAutoRepeatMode.Track => RepeatMode.Track,
                _ => RepeatMode.None,
            };

            // Session-switcher metadata: ordered list reflects the visual order in the switcher.
            var orderedSessions = GetOrderedSessions(_sessionManager);
            int sessionCount = orderedSessions.Count;
            int activeIndex = -1;
            for (int i = 0; i < orderedSessions.Count; i++)
            {
                if (ReferenceEquals(orderedSessions[i], session))
                {
                    activeIndex = i;
                    break;
                }
            }
            if (activeIndex < 0)
            {
                // Fallback: match by app id when SMTC recreated the session object.
                activeIndex = orderedSessions.FindIndex(s =>
                    string.Equals(s.SourceAppUserModelId, sourceAppId, StringComparison.OrdinalIgnoreCase));
            }
            if (activeIndex < 0)
            {
                activeIndex = 0;
            }
            if (sessionCount < 1)
            {
                sessionCount = 1;
            }

            var track = new TrackInfo
            {
                Title = title,
                Artist = artist,
                Album = album,
                SourceAppId = sourceAppId,
                SourceAppName = GetFriendlyAppName(sourceAppId),
                SessionCount = sessionCount,
                ActiveSessionIndex = activeIndex,
                IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                IsShuffleActive = playback?.IsShuffleActive == true,
                RepeatMode = repeatMode,
                CanShuffle = playback?.Controls?.IsShuffleEnabled == true,
                CanRepeat = playback?.Controls?.IsRepeatEnabled == true,
                Position = timeline is not null ? Normalize(timeline.Position) : TimeSpan.Zero,
                Duration = timeline is not null ? Normalize(timeline.EndTime) : TimeSpan.Zero,
                TimelineUpdatedAt = timelineUpdatedAt,
                AlbumArt = albumArt,
                AccentColor = palette.Accent,
                Palette = palette,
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
            Log.Warn("Failed to read current track from media session");
        }
    }

    private static TimeSpan Normalize(TimeSpan value)
    {
        return value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    /// <summary>
    /// Maps an SMTC SourceAppUserModelId (e.g. "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify",
    /// "Chrome", "C:\...\vlc.exe") to a short, friendly display name.
    /// Falls back to a cleaned-up last readable segment, or "Medya".
    /// </summary>
    public static string GetFriendlyAppName(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId))
        {
            return Strings.Media;
        }

        string raw = sourceAppId.Trim();

        static bool Has(string value, string token) =>
            value.Contains(token, StringComparison.OrdinalIgnoreCase);

        if (Has(raw, "spotify")) return "Spotify";
        if (Has(raw, "chrome")) return "Chrome";
        if (Has(raw, "msedge") || Has(raw, "edge")) return "Edge";
        if (Has(raw, "firefox")) return "Firefox";
        if (Has(raw, "brave")) return "Brave";
        if (Has(raw, "opera")) return "Opera";
        if (Has(raw, "vivaldi")) return "Vivaldi";
        if (Has(raw, "vlc")) return "VLC";
        if (Has(raw, "discord")) return "Discord";
        if (Has(raw, "applemusic") || Has(raw, "itunes")) return "Apple Music";
        if (Has(raw, "twitter") || Has(raw, "x.com")) return "X";
        if (Has(raw, "whatsapp")) return "WhatsApp";
        if (Has(raw, "telegram")) return "Telegram";
        if (Has(raw, "musicbee")) return "MusicBee";
        if (Has(raw, "foobar")) return "foobar2000";
        if (Has(raw, "potplayer")) return "PotPlayer";
        if (Has(raw, "mpv")) return "mpv";

        // Fallback cleanup. Strip a UWP "!App" suffix, then a "_hash" package publisher suffix.
        string cleaned = raw;
        int bang = cleaned.LastIndexOf('!');
        if (bang >= 0 && bang < cleaned.Length - 1)
        {
            string appPart = cleaned[(bang + 1)..].Trim();
            // UWP IDs look like "Publisher.App_pfnhash!App" — the "!App" part is not a
            // meaningful app name, so fall back to the package name before the "!".
            if (appPart.Length >= 3 && appPart.Equals("App", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..bang];
            }
            else
            {
                cleaned = appPart;
            }
        }

        // First take the last path segment (handles "C:\Apps\Foo.exe").
        int lastSep = cleaned.LastIndexOfAny(new[] { '\\', '/' });
        if (lastSep >= 0 && lastSep < cleaned.Length - 1)
        {
            cleaned = cleaned[(lastSep + 1)..];
        }

        // Then the last package segment (handles "Publisher.AppName").
        int lastDot = cleaned.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < cleaned.Length - 1)
        {
            string tail = cleaned[(lastDot + 1)..];
            if (tail.Length >= 3 && tail.Length <= 7 && tail.All(char.IsLetterOrDigit) &&
                !tail.Equals("com", StringComparison.OrdinalIgnoreCase))
            {
                // Looks like an extension (".exe", ".app", etc.).
                cleaned = cleaned[..lastDot];
            }
        }

        // Trim a trailing "_hash" package suffix (e.g. "SpotifyMusic_zpdnekdrzrea0").
        int underscore = cleaned.LastIndexOf('_');
        if (underscore > 0 && underscore < cleaned.Length - 1)
        {
            cleaned = cleaned[..underscore];
        }

        cleaned = cleaned.Trim().Trim('_', '-', ' ');
        if (cleaned.Length == 0)
        {
            return Strings.Media;
        }

        return char.ToUpperInvariant(cleaned[0]) + cleaned[1..];
    }

    private static async Task<(BitmapImage? image, AuroraPalette palette)> LoadAlbumArtAsync(IRandomAccessStreamReference source)
    {
        using var stream = await source.OpenReadAsync();
        if (stream.Size > MaxArtworkBytes)
        {
            return (null, AuroraPalette.Default);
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
                return (null, AuroraPalette.Default);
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

        var palette = ExtractAuroraPalette(image);
        return (image, palette);
    }

    private readonly record struct ColorCluster(
        int Bin,
        double Score,
        double Share,
        double R,
        double G,
        double B,
        double DarkR,
        double DarkG,
        double DarkB,
        double DarkWeight,
        double BrightR,
        double BrightG,
        double BrightB,
        double BrightWeight);

    /// <summary>
    /// Extracts a 3-layer aurora palette + readable UI accent directly from the album art.
    /// Uses true chroma (<c>max - min</c>) and 1-pixel spatial coherence so tiny focal accents
    /// (e.g. red eyes on a black-and-white cover) survive while JPEG chroma noise is rejected,
    /// and black-and-white / dark-dominated covers get an obsidian-carve 3-wave contrast palette.
    /// </summary>
    private static AuroraPalette ExtractAuroraPalette(BitmapImage image)
    {
        try
        {
            BitmapSource source = (image.Format == PixelFormats.Bgra32 ||
                                   image.Format == PixelFormats.Pbgra32 ||
                                   image.Format == PixelFormats.Bgr32)
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return AuroraPalette.Default;
            }

            int stride = width * 4;
            var pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);

            const int HueBins = 36; // 10 degrees per bin
            var binScore = new double[HueBins];
            var binCount = new int[HueBins];
            var binR = new double[HueBins];
            var binG = new double[HueBins];
            var binB = new double[HueBins];
            var darkSubW = new double[HueBins];
            var darkSubR = new double[HueBins];
            var darkSubG = new double[HueBins];
            var darkSubB = new double[HueBins];
            var brightSubW = new double[HueBins];
            var brightSubR = new double[HueBins];
            var brightSubG = new double[HueBins];
            var brightSubB = new double[HueBins];

            var mutedScore = new double[HueBins];
            var mutedCountArr = new int[HueBins];
            var mutedR = new double[HueBins];
            var mutedG = new double[HueBins];
            var mutedB = new double[HueBins];

            var vividScore = new double[HueBins];
            var vividCountArr = new int[HueBins];
            var vividR = new double[HueBins];
            var vividG = new double[HueBins];
            var vividB = new double[HueBins];

            int opaqueCount = 0;
            int darkCount = 0;
            int lightCount = 0;
            int mutedTotalCount = 0;

            double avgR = 0.0, avgG = 0.0, avgB = 0.0;
            double darkW = 0.0, darkR = 0.0, darkG = 0.0, darkB = 0.0;
            double lightW = 0.0, lightR = 0.0, lightG = 0.0, lightB = 0.0;

            // 2D 128x128 grid scan (step 2 in both axes avoids 1D stride vertical aliasing).
            for (int y = 0; y < height; y += 2)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < width; x += 2)
                {
                    int idx = rowOffset + (x * 4);
                    if (pixels[idx + 3] < 128)
                    {
                        continue;
                    }

                    double r = pixels[idx + 2] / 255.0;
                    double g = pixels[idx + 1] / 255.0;
                    double b = pixels[idx] / 255.0;

                    opaqueCount++;
                    avgR += r;
                    avgG += g;
                    avgB += b;

                    double max = Math.Max(r, Math.Max(g, b));
                    double min = Math.Min(r, Math.Min(g, b));
                    double chroma = max - min;
                    double v = max;
                    double s = max > 1e-4 ? chroma / max : 0.0;
                    double lum = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);

                    // 1) Dark / Obsidian neutral bucket
                    if (lum < 0.16 || v < 0.18)
                    {
                        darkCount++;
                        double dw = lum >= 0.03 ? 1.5 : 0.6;
                        darkW += dw;
                        darkR += r * dw;
                        darkG += g * dw;
                        darkB += b * dw;
                    }

                    // 2) Light / Chalk neutral bucket
                    if ((chroma < 0.12 && v >= 0.60) || (s < 0.15 && v >= 0.75))
                    {
                        lightCount++;
                        double lw = v * v;
                        lightW += lw;
                        lightR += r * lw;
                        lightG += g * lw;
                        lightB += b * lw;
                    }

                    if (chroma < 0.045)
                    {
                        continue;
                    }

                    double hue = ComputeHue(r, g, b, max, chroma);
                    int bin = (int)(hue / 10.0) % HueBins;

                    // 3) Standard chromatic pass (gated on true chroma, not HSV S alone)
                    if (v >= 0.16 && chroma >= 0.10 && s >= 0.16 && !(v > 0.94 && s < 0.18))
                    {
                        double lumFactor = 1.0 - (Math.Abs((2.0 * lum) - 1.03) * 0.55);
                        double w = Math.Pow(chroma, 1.15) * (0.35 + (0.65 * Math.Clamp(lumFactor, 0.0, 1.0)));

                        binScore[bin] += w;
                        binCount[bin]++;
                        binR[bin] += r * w;
                        binG[bin] += g * w;
                        binB[bin] += b * w;

                        if (lum < 0.48)
                        {
                            darkSubW[bin] += w;
                            darkSubR[bin] += r * w;
                            darkSubG[bin] += g * w;
                            darkSubB[bin] += b * w;
                        }
                        else
                        {
                            brightSubW[bin] += w;
                            brightSubR[bin] += r * w;
                            brightSubG[bin] += g * w;
                            brightSubB[bin] += b * w;
                        }
                    }
                    else if (chroma >= 0.045 && v >= 0.22)
                    {
                        double w = chroma * (0.30 + (0.70 * v));
                        mutedScore[bin] += w;
                        mutedCountArr[bin]++;
                        mutedR[bin] += r * w;
                        mutedG[bin] += g * w;
                        mutedB[bin] += b * w;
                        mutedTotalCount++;
                    }

                    // 4) Coherent micro-accent detector (catches ~0.10%-1.5% focal accents like red eyes)
                    if (chroma >= 0.34 && s >= 0.48 && v >= 0.30)
                    {
                        bool coherent = false;
                        if (x + 1 < width)
                        {
                            int nIdx = idx + 4;
                            if (pixels[nIdx + 3] >= 128 && PixelChroma(pixels, nIdx) >= 0.25)
                            {
                                coherent = true;
                            }
                        }
                        if (!coherent && y + 1 < height)
                        {
                            int nIdx = idx + stride;
                            if (pixels[nIdx + 3] >= 128 && PixelChroma(pixels, nIdx) >= 0.25)
                            {
                                coherent = true;
                            }
                        }

                        if (coherent)
                        {
                            double vw = (chroma * chroma) * (0.40 + (0.60 * v));
                            vividScore[bin] += vw;
                            vividCountArr[bin]++;
                            vividR[bin] += r * vw;
                            vividG[bin] += g * vw;
                            vividB[bin] += b * vw;
                        }
                    }
                }
            }

            if (opaqueCount == 0)
            {
                return AuroraPalette.Default;
            }

            double darkRatio = darkCount / (double)opaqueCount;
            double lightRatio = lightCount / (double)opaqueCount;

            // ---- Step B: Circular 3-bin peak extraction with ±30° non-maximum suppression ----
            var clusters = new List<ColorCluster>(3);
            var suppressed = new bool[HueBins];

            int minStdPixels = Math.Max(8, (int)(opaqueCount * 0.012));
            double primaryScore = 0.0;

            for (int pick = 0; pick < 3; pick++)
            {
                if (!TryFindBestHueCluster(
                    binScore, binCount, binR, binG, binB,
                    darkSubW, darkSubR, darkSubG, darkSubB,
                    brightSubW, brightSubR, brightSubG, brightSubB,
                    suppressed, opaqueCount, minStdPixels,
                    pick == 0 ? 0.0 : primaryScore * 0.07,
                    out ColorCluster cluster))
                {
                    break;
                }

                if (pick == 0)
                {
                    primaryScore = cluster.Score;
                }

                clusters.Add(cluster);
                SuppressAround(suppressed, cluster.Bin, radius: 3);
            }

            // Promote a coherent micro-accent (e.g. red eyes on For All The Dogs) if not already picked.
            if (clusters.Count < 3)
            {
                double totalVividScore = 0.0;
                for (int i = 0; i < HueBins; i++)
                {
                    totalVividScore += vividScore[i];
                }

                int minVividPixels = Math.Max(14, (int)(opaqueCount * 0.0010));
                if (totalVividScore > 0.0 &&
                    TryFindBestHueCluster(
                        vividScore, vividCountArr, vividR, vividG, vividB,
                        null, null, null, null, null, null, null, null,
                        suppressed, opaqueCount, minVividPixels, 0.0,
                        out ColorCluster micro))
                {
                    // Confirm the vivid pixels form a concentrated focal feature (>= 55% of all vivid score).
                    if (micro.Score >= totalVividScore * 0.55)
                    {
                        clusters.Add(micro);
                        SuppressAround(suppressed, micro.Bin, radius: 3);
                    }
                }
            }

            // Muted / pastel fallback when no vivid/standard chromatic clusters exist at all.
            bool fromMuted = false;
            if (clusters.Count == 0 && mutedTotalCount >= Math.Max(24, (int)(opaqueCount * 0.06)))
            {
                var mutedSuppressed = new bool[HueBins];
                int minMutedPixels = Math.Max(16, (int)(opaqueCount * 0.025));
                if (TryFindBestHueCluster(
                    mutedScore, mutedCountArr, mutedR, mutedG, mutedB,
                    null, null, null, null, null, null, null, null,
                    mutedSuppressed, opaqueCount, minMutedPixels, 0.0,
                    out ColorCluster mutedCluster))
                {
                    clusters.Add(mutedCluster);
                    fromMuted = true;
                }
            }

            // ---- Step C: Map extracted clusters + neutrals into 3 wave roles ----
            avgR /= opaqueCount;
            avgG /= opaqueCount;
            avgB /= opaqueCount;
            AuroraPalette.RgbToHsl(avgR, avgG, avgB, out double avgH, out double avgS, out _);

            Color lightNeutral = lightW > 0.0
                ? NormalizeNeutralLight(lightR / lightW, lightG / lightW, lightB / lightW)
                : AuroraPalette.HslToRgb(avgH, Math.Min(avgS, 0.08), 0.84);

            Color darkNeutral = darkW > 0.0
                ? NormalizeNeutralDark(darkR / darkW, darkG / darkW, darkB / darkW)
                : AuroraPalette.HslToRgb(avgH, Math.Min(avgS, 0.06), 0.11);

            // Case 1: Pure Monochrome / B&W cover (e.g. Push Ups)
            if (clusters.Count == 0)
            {
                double tintS = Math.Min(avgS, 0.09);
                Color backSilver = AuroraPalette.HslToRgb(avgH, tintS, 0.74);
                Color midObsidian = AuroraPalette.HslToRgb(avgH, Math.Min(tintS, 0.06), 0.10);
                Color frontWhite = AuroraPalette.HslToRgb(avgH, tintS * 0.30, 0.96);
                Color accentSilver = AuroraPalette.HslToRgb(avgH, tintS * 0.40, 0.90);
                return new AuroraPalette(accentSilver, backSilver, midObsidian, frontWhite, HasDarkMidLayer: true);
            }

            // Case 2: Dark / B&W dominated cover + single vivid accent (e.g. For All The Dogs)
            if (clusters.Count == 1 && !fromMuted &&
                (darkRatio >= 0.38 || (darkRatio >= 0.15 && (darkRatio + lightRatio) >= 0.75 && clusters[0].Share < 0.18)))
            {
                Color vivid = BoostVivid(clusters[0].R, clusters[0].G, clusters[0].B, minS: 0.60, minL: 0.52, maxL: 0.64);
                AuroraPalette.RgbToHsl(vivid, out double vh, out double vs, out _);

                if (lightRatio >= 0.04)
                {
                    // Has white/cream artwork (e.g. FATD chalk sketch + black backdrop + red eyes)
                    return new AuroraPalette(
                        Accent: vivid,
                        Layer1: lightNeutral,
                        Layer2: darkNeutral,
                        Layer3: vivid,
                        HasDarkMidLayer: true);
                }

                // Pure black + neon/vivid logo without white
                Color deepBack = AuroraPalette.HslToRgb(vh, Math.Clamp(vs * 1.05, 0.55, 1.0), 0.46);
                Color tintedObsidian = AuroraPalette.HslToRgb(vh, 0.18, 0.10);
                Color brightFront = AuroraPalette.HslToRgb(vh, Math.Clamp(vs * 0.85, 0.45, 0.95), 0.74);
                return new AuroraPalette(
                    Accent: vivid,
                    Layer1: deepBack,
                    Layer2: tintedObsidian,
                    Layer3: brightFront,
                    HasDarkMidLayer: true);
            }

            // Case 3: Rich Multi-Color cover (2 or 3 distinct chromatic clusters)
            if (clusters.Count >= 2)
            {
                // Pick UI Accent: best combination of prominence and saturation.
                ColorCluster accentCluster = clusters[0];
                double bestAccentMetric = -1.0;
                foreach (var cl in clusters)
                {
                    AuroraPalette.RgbToHsl(cl.R, cl.G, cl.B, out _, out double cs, out _);
                    double metric = cl.Score * (0.45 + (0.55 * cs));
                    if (metric > bestAccentMetric)
                    {
                        bestAccentMetric = metric;
                        accentCluster = cl;
                    }
                }

                Color uiAccent = NormalizeChromatic(accentCluster.R, accentCluster.G, accentCluster.B, 0.45, 1.0, 0.50, 0.72);

                // Majority black cover + 2 smaller accents -> Obsidian-Carve with both cover accents.
                if (clusters.Count == 2 && darkRatio >= 0.52 && lightRatio < 0.07)
                {
                    Color c0 = NormalizeChromatic(clusters[0].R, clusters[0].G, clusters[0].B, 0.48, 1.0, 0.52, 0.74);
                    Color c1 = NormalizeChromatic(clusters[1].R, clusters[1].G, clusters[1].B, 0.52, 1.0, 0.54, 0.78);
                    AuroraPalette.RgbToHsl(c0, out _, out _, out double l0);
                    AuroraPalette.RgbToHsl(c1, out _, out _, out double l1);
                    Color backC = l0 >= l1 ? c0 : c1;
                    Color frontC = l0 >= l1 ? c1 : c0;
                    return new AuroraPalette(uiAccent, backC, darkNeutral, frontC, HasDarkMidLayer: true);
                }

                Color colA = ColorFromUnitRgb(clusters[0].R, clusters[0].G, clusters[0].B);
                Color colB = ColorFromUnitRgb(clusters[1].R, clusters[1].G, clusters[1].B);
                Color colC;

                if (clusters.Count >= 3)
                {
                    colC = ColorFromUnitRgb(clusters[2].R, clusters[2].G, clusters[2].B);
                }
                else if (lightRatio >= 0.07)
                {
                    colC = NormalizeNeutralLight(
                        lightW > 0 ? lightR / lightW : avgR,
                        lightW > 0 ? lightG / lightW : avgG,
                        lightW > 0 ? lightB / lightW : avgB,
                        minL: 0.84, maxL: 0.93);
                }
                else
                {
                    // Derive highlight from the brighter cluster's bright sub-bucket (no arbitrary hue shift).
                    AuroraPalette.RgbToHsl(colA, out _, out _, out double la);
                    AuroraPalette.RgbToHsl(colB, out _, out _, out double lb);
                    ColorCluster brighter = la >= lb ? clusters[0] : clusters[1];
                    if (brighter.BrightWeight > 0.0)
                    {
                        colC = NormalizeChromatic(
                            brighter.BrightR / brighter.BrightWeight,
                            brighter.BrightG / brighter.BrightWeight,
                            brighter.BrightB / brighter.BrightWeight,
                            0.35, 0.85, 0.74, 0.90);
                    }
                    else
                    {
                        AuroraPalette.RgbToHsl(brighter.R, brighter.G, brighter.B, out double bh, out double bs, out _);
                        colC = AuroraPalette.HslToRgb(bh, Math.Clamp(bs * 0.80, 0.25, 0.85), 0.82);
                    }
                }

                // Sort the 3 colors by lightness ascending: deepest back -> mid -> brightest front.
                var trio = new[] { colA, colB, colC };
                Array.Sort(trio, (a, b) =>
                {
                    AuroraPalette.RgbToHsl(a, out _, out _, out double la);
                    AuroraPalette.RgbToHsl(b, out _, out _, out double lb);
                    return la.CompareTo(lb);
                });

                Color layer1 = NormalizeLayer(trio[0], satScale: 1.08, minL: 0.38, maxL: 0.60);
                Color layer2 = NormalizeLayer(trio[1], satScale: 1.05, minL: 0.50, maxL: 0.74);
                Color layer3 = NormalizeLayer(trio[2], satScale: 0.95, minL: 0.68, maxL: 0.93);

                return new AuroraPalette(uiAccent, layer1, layer2, layer3, HasDarkMidLayer: false);
            }

            // Case 4: Single-Hue Chromatic or Pastel Cover
            ColorCluster single = clusters[0];
            AuroraPalette.RgbToHsl(single.R, single.G, single.B, out double sh, out double ss, out double sl);

            if (fromMuted)
            {
                double mutS = Math.Clamp(ss * 1.35, 0.18, 0.45);
                Color accent = AuroraPalette.HslToRgb(sh, mutS, Math.Clamp(sl, 0.58, 0.76));
                Color l1 = AuroraPalette.HslToRgb(sh, Math.Clamp(mutS * 1.10, 0.18, 0.50), 0.46);
                Color l2 = AuroraPalette.HslToRgb(sh + 10.0, mutS, 0.64);
                Color l3 = lightRatio >= 0.12
                    ? lightNeutral
                    : AuroraPalette.HslToRgb(sh + 5.0, Math.Clamp(mutS * 0.70, 0.10, 0.35), 0.84);
                return new AuroraPalette(accent, l1, l2, l3, HasDarkMidLayer: false);
            }

            Color singleAccent = NormalizeChromatic(single.R, single.G, single.B, 0.45, 1.0, 0.52, 0.72);
            bool hasDistinctTones = single.DarkWeight > 0.0 && single.BrightWeight > 0.0;

            Color sLayer1 = single.DarkWeight > 0.0
                ? NormalizeChromatic(
                    single.DarkR / single.DarkWeight,
                    single.DarkG / single.DarkWeight,
                    single.DarkB / single.DarkWeight,
                    0.45, 1.0, 0.38, 0.54)
                : AuroraPalette.HslToRgb(sh, Math.Clamp(ss * 1.12, 0.45, 1.0), 0.44);

            Color sLayer2;
            if (hasDistinctTones)
            {
                sLayer2 = NormalizeChromatic(
                    single.BrightR / single.BrightWeight,
                    single.BrightG / single.BrightWeight,
                    single.BrightB / single.BrightWeight,
                    0.45, 1.0, 0.55, 0.72);
            }
            else
            {
                // Flat single-color cover (e.g. solid green): subtle +12 deg analogous lift.
                sLayer2 = AuroraPalette.HslToRgb(sh + 12.0, Math.Clamp(ss * 1.05, 0.45, 1.0), 0.64);
            }

            Color sLayer3 = lightRatio >= 0.12
                ? lightNeutral
                : AuroraPalette.HslToRgb(sh + 6.0, Math.Clamp(ss * 0.72, 0.30, 0.85), 0.84);

            return new AuroraPalette(singleAccent, sLayer1, sLayer2, sLayer3, HasDarkMidLayer: false);
        }
        catch
        {
            return AuroraPalette.Default;
        }
    }

    private static double PixelChroma(byte[] pixels, int idx)
    {
        double r = pixels[idx + 2] / 255.0;
        double g = pixels[idx + 1] / 255.0;
        double b = pixels[idx] / 255.0;
        return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
    }

    private static double ComputeHue(double r, double g, double b, double max, double chroma)
    {
        if (chroma <= 1e-5)
        {
            return 0.0;
        }

        double h;
        if (max == r)
        {
            h = 60.0 * (((g - b) / chroma) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / chroma) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / chroma) + 4.0);
        }

        if (h < 0.0) h += 360.0;
        if (h >= 360.0) h -= 360.0;
        return h;
    }

    private static bool TryFindBestHueCluster(
        double[] scores,
        int[] counts,
        double[] rSum,
        double[] gSum,
        double[] bSum,
        double[]? darkSubW,
        double[]? darkSubR,
        double[]? darkSubG,
        double[]? darkSubB,
        double[]? brightSubW,
        double[]? brightSubR,
        double[]? brightSubG,
        double[]? brightSubB,
        bool[] suppressed,
        int opaqueCount,
        int minPixels,
        double minScore,
        out ColorCluster cluster)
    {
        int bins = scores.Length;
        int bestBin = -1;
        double bestSmoothed = 0.0;

        for (int i = 0; i < bins; i++)
        {
            if (suppressed[i] || scores[i] <= 0.0)
            {
                continue;
            }

            int p = (i - 1 + bins) % bins;
            int n = (i + 1) % bins;
            int totalCount = counts[i] + (suppressed[p] ? 0 : counts[p]) + (suppressed[n] ? 0 : counts[n]);
            if (totalCount < minPixels)
            {
                continue;
            }

            double smoothed = scores[i]
                + (suppressed[p] ? 0.0 : scores[p] * 0.55)
                + (suppressed[n] ? 0.0 : scores[n] * 0.55);

            if (smoothed > bestSmoothed && smoothed >= minScore)
            {
                bestSmoothed = smoothed;
                bestBin = i;
            }
        }

        if (bestBin < 0)
        {
            cluster = default;
            return false;
        }

        int prev = (bestBin - 1 + bins) % bins;
        int next = (bestBin + 1) % bins;
        double wp = suppressed[prev] ? 0.0 : 0.55;
        double wn = suppressed[next] ? 0.0 : 0.55;

        double totalW = scores[bestBin] + (scores[prev] * wp) + (scores[next] * wn);
        if (totalW <= 0.0)
        {
            cluster = default;
            return false;
        }

        double avgR = (rSum[bestBin] + (rSum[prev] * wp) + (rSum[next] * wn)) / totalW;
        double avgG = (gSum[bestBin] + (gSum[prev] * wp) + (gSum[next] * wn)) / totalW;
        double avgB = (bSum[bestBin] + (bSum[prev] * wp) + (bSum[next] * wn)) / totalW;

        double dW = 0.0, dR = 0.0, dG = 0.0, dB = 0.0;
        if (darkSubW is not null && darkSubR is not null && darkSubG is not null && darkSubB is not null)
        {
            dW = darkSubW[bestBin] + (darkSubW[prev] * wp) + (darkSubW[next] * wn);
            dR = darkSubR[bestBin] + (darkSubR[prev] * wp) + (darkSubR[next] * wn);
            dG = darkSubG[bestBin] + (darkSubG[prev] * wp) + (darkSubG[next] * wn);
            dB = darkSubB[bestBin] + (darkSubB[prev] * wp) + (darkSubB[next] * wn);
        }

        double bW = 0.0, bR = 0.0, bG = 0.0, bB = 0.0;
        if (brightSubW is not null && brightSubR is not null && brightSubG is not null && brightSubB is not null)
        {
            bW = brightSubW[bestBin] + (brightSubW[prev] * wp) + (brightSubW[next] * wn);
            bR = brightSubR[bestBin] + (brightSubR[prev] * wp) + (brightSubR[next] * wn);
            bG = brightSubG[bestBin] + (brightSubG[prev] * wp) + (brightSubG[next] * wn);
            bB = brightSubB[bestBin] + (brightSubB[prev] * wp) + (brightSubB[next] * wn);
        }

        int clusterPixels = counts[bestBin]
            + (suppressed[prev] ? 0 : counts[prev])
            + (suppressed[next] ? 0 : counts[next]);

        cluster = new ColorCluster(
            bestBin,
            totalW,
            clusterPixels / (double)opaqueCount,
            avgR, avgG, avgB,
            dR, dG, dB, dW,
            bR, bG, bB, bW);
        return true;
    }

    private static void SuppressAround(bool[] suppressed, int center, int radius)
    {
        int n = suppressed.Length;
        for (int d = -radius; d <= radius; d++)
        {
            suppressed[(center + d + n) % n] = true;
        }
    }

    private static Color BoostVivid(double r, double g, double b, double minS, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(Math.Max(s, minS), 0.0, 1.0), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeChromatic(double r, double g, double b, double minS, double maxS, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(s, minS, maxS), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeLayer(Color c, double satScale, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(c, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(s * satScale, 0.0, 1.0), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeNeutralLight(double r, double g, double b, double minL = 0.78, double maxL = 0.88)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Min(s, 0.18), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeNeutralDark(double r, double g, double b)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Min(s, 0.14), Math.Clamp(l, 0.09, 0.13));
    }

    private static Color ColorFromUnitRgb(double r, double g, double b)
    {
        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255));
    }

    // ---- Spotify launch helpers -------------------------------------------

    private static Process[] GetSpotifyProcesses()
    {
        try
        {
            return Process.GetProcessesByName("Spotify");
        }
        catch
        {
            return Array.Empty<Process>();
        }
    }

    private static GlobalSystemMediaTransportControlsSession? FindSpotifySession(
        GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        if (manager is null)
        {
            return null;
        }

        try
        {
            var sessions = manager.GetSessions();
            if (sessions is null || sessions.Count == 0)
            {
                return null;
            }

            GlobalSystemMediaTransportControlsSession[] all = sessions.ToArray();
            foreach (var s in all)
            {
                if (IsSpotifySession(s))
                {
                    return s;
                }
            }

            // Some Spotify builds (typically the Store/MSIX client) report a
            // SourceAppUserModelId that does not contain "spotify"; match on the
            // well-known SMTC app-id tokens instead (e.g. "SpotifyAB.SpotifyMusic_...").
            foreach (var s in all)
            {
                try
                {
                    string appId = s.SourceAppUserModelId ?? string.Empty;
                    if (appId.Contains("spotify", StringComparison.OrdinalIgnoreCase) ||
                        appId.Contains("account_prod@microsoft.com", StringComparison.OrdinalIgnoreCase))
                    {
                        return s;
                    }
                }
                catch
                {
                    // Session may be invalid.
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSession?> WaitForSpotifySessionAsync(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (_disposed)
            {
                return null;
            }

            var session = FindSpotifySession(_sessionManager);
            if (session is not null)
            {
                return session;
            }

            try
            {
                await Task.Delay(SpotifySessionPollInterval).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        return _disposed ? null : FindSpotifySession(_sessionManager);
    }

    /// <summary>
    /// Launches Spotify minimized via the first available path:
    /// 1) %APPDATA%\Spotify\Spotify.exe --minimized (classic desktop install)
    /// 2) %LOCALAPPDATA%\Microsoft\WindowsApps\Spotify.exe (Store alias)
    /// 3) spotify: URI
    /// </summary>
    private static Task<bool> LaunchSpotifyMinimizedAsync()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates =
        {
            string.IsNullOrWhiteSpace(appData)
                ? string.Empty
                : Path.Combine(appData, "Spotify", "Spotify.exe"),
            string.IsNullOrWhiteSpace(localAppData)
                ? string.Empty
                : Path.Combine(localAppData, "Microsoft", "WindowsApps", "Spotify.exe"),
        };

        // 1) Classic desktop install.
        string desktopExe = candidates[0];
        if (!string.IsNullOrEmpty(desktopExe) && File.Exists(desktopExe))
        {
            if (TryStartSpotifyProcess(desktopExe, "--minimized"))
            {
                return Task.FromResult(true);
            }
        }

        // 2) Microsoft Store alias.
        string storeExe = candidates[1];
        if (!string.IsNullOrEmpty(storeExe) && File.Exists(storeExe))
        {
            if (TryStartSpotifyProcess(storeExe, string.Empty))
            {
                return Task.FromResult(true);
            }
        }

        // 3) spotify: URI through the shell.
        return Task.FromResult(TryStartSpotifyUri());
    }

    private static bool TryStartSpotifyProcess(string exePath, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized,
            };
            System.Diagnostics.Process.Start(info);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStartSpotifyUri()
    {
        // Start from the shell so the registered spotify: protocol handler launches.
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "spotify:",
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(info);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Briefly watches for the Spotify main window to appear and minimizes it with
    /// <c>ShowWindow(SW_SHOWMINNOACTIVE)</c> so Store/URI launches that ignore
    /// <c>--minimized</c> do not pop up in front of the user. Uses the first matching
    /// process handle so Win32 calls can be made directly.
    /// </summary>
    private static async Task MinimizeSpotifyWindowsForStartupAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (stopwatch.Elapsed < SpotifyWindowMinimizeWatchDuration && !cancellationToken.IsCancellationRequested)
            {
                // Re-scan every tick: the Spotify window may appear some time after the
                // process starts, and a Store/URI launch can create it late.
                TryMinimizeSpotifyWindows();

                try
                {
                    await Task.Delay(SpotifyWindowMinimizePollInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        catch
        {
            // Best effort only.
        }
    }

    /// <summary>
    /// Minimizes every visible top-level window owned by a Spotify process using
    /// SW_SHOWMINNOACTIVE (7), without stealing focus. Falls back to enumerating
    /// windows by process id for Store/MSIX clients whose MainWindowHandle is 0.
    /// </summary>
    private static bool TryMinimizeSpotifyWindows()
    {
        var processes = GetSpotifyProcesses();
        if (processes.Length == 0)
        {
            return false;
        }

        try
        {
            var processIds = new HashSet<int>();
            foreach (var process in processes)
            {
                try
                {
                    processIds.Add(process.Id);
                }
                catch
                {
                    // Process may have exited.
                }
            }

            bool minimizedAny = false;

            foreach (var process in processes)
            {
                try
                {
                    nint hwnd = process.MainWindowHandle;
                    if (hwnd != 0 && IsWindowVisible(hwnd))
                    {
                        ShowWindow(hwnd, SW_SHOWMINNOACTIVE);
                        minimizedAny = true;
                    }
                }
                catch
                {
                    // Process may have exited; the EnumWindows pass below still covers it.
                }
            }

            // EnumWindows fallback: catches Store/MSIX windows with no MainWindowHandle
            // and secondary windows that belong to the Spotify process tree.
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        if (hWnd == 0 || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        if (IsWindowMinimized(hWnd))
                        {
                            return true;
                        }

                        GetWindowThreadProcessId(hWnd, out uint windowPid);
                        if (processIds.Contains((int)windowPid))
                        {
                            ShowWindow(hWnd, SW_SHOWMINNOACTIVE);
                            minimizedAny = true;
                        }
                    }
                    catch
                    {
                        // Keep enumerating.
                    }

                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
                // Enumeration is best effort.
            }

            return minimizedAny;
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }

    private static bool IsWindowMinimized(nint hWnd)
    {
        try
        {
            return IsIconic(hWnd);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryPlayOnSessionAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            if (IsSessionPlaying(session))
            {
                return true;
            }

            // Preferred: TryPlay (does not pause something that is already playing).
            bool ok = await session.TryPlayAsync().AsTask().ConfigureAwait(false);
            if (!ok)
            {
                // Fallback: toggle.
                ok = await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);
            }

            return ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Delivers an app-command media key (WM_APPCOMMAND) to the Spotify main window.
    /// Used only when Spotify is already running but its SMTC session has not
    /// registered: APPCOMMAND_MEDIA_PLAY wakes the client. If Spotify is already
    /// playing, the play/pause command is sent instead and immediately followed by
    /// a play command so the pause is undone after one command interval.
    /// </summary>
    private static async Task<bool> TrySendMediaCommandToSpotifyAsync()
    {
        try
        {
            nint hwnd = FindSpotifyMainWindowHandle();
            if (hwnd == 0)
            {
                return false;
            }

            bool wasPlaying = false;
            try
            {
                var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
                var existing = FindSpotifySession(manager);
                wasPlaying = existing is not null && IsSessionPlaying(existing);
            }
            catch
            {
                // If we cannot tell, assume not playing and just send PLAY.
            }

            // APPCOMMAND_MEDIA_PLAY_PAUSE = 14, APPCOMMAND_MEDIA_PLAY = 46.
            const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
            const int APPCOMMAND_MEDIA_PLAY = 46;

            if (wasPlaying)
            {
                SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY_PAUSE);
                await Task.Delay(SpotifyAppCommandInterval).ConfigureAwait(false);
                SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY);
                return true;
            }

            return SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY);
        }
        catch
        {
            return false;
        }
    }

    private static nint FindSpotifyMainWindowHandle()
    {
        var processes = GetSpotifyProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    nint hwnd = process.MainWindowHandle;
                    if (hwnd != 0)
                    {
                        return hwnd;
                    }
                }
                catch
                {
                    // Ignore exited processes.
                }
            }

            // Fallback for Store/MSIX clients whose MainWindowHandle stays 0.
            nint found = 0;
            try
            {
                var processIds = new HashSet<int>();
                foreach (var process in processes)
                {
                    try
                    {
                        processIds.Add(process.Id);
                    }
                    catch
                    {
                        // Ignore exited processes.
                    }
                }

                if (processIds.Count == 0)
                {
                    return 0;
                }

                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        if (hWnd == 0 || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        GetWindowThreadProcessId(hWnd, out uint windowPid);
                        if (processIds.Contains((int)windowPid))
                        {
                            found = hWnd;
                            return false;
                        }
                    }
                    catch
                    {
                        // Keep enumerating.
                    }

                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
                // Best effort.
            }

            return found;
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }

    private const int WM_APPCOMMAND = 0x0319;
    private const int SW_SHOWMINNOACTIVE = 7;

    private static bool SendAppCommand(nint hwnd, int appCommand)
    {
        if (hwnd == 0)
        {
            return false;
        }

        try
        {
            nint lParam = (nint)((long)appCommand << 16);
            SendMessage(hwnd, WM_APPCOMMAND, IntPtr.Zero, lParam);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc enumFunc, nint lParam);
}
