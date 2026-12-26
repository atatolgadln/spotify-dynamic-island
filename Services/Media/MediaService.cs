using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Services;

public sealed partial class MediaService : IDisposable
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
}
