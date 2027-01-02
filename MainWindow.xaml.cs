using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland;

/// <summary>
/// Frameless, transparent, non-activating "dynamic island" pill.
/// The OS window is a fixed 480×230 transparent canvas; every visual change
/// (pill width/height/corner-radius, glow, crossfades, mini equalizer) is
/// animated inside it, so the window itself never moves or resizes.
/// </summary>
public partial class MainWindow : Window
{
    // ---- Geometry -------------------------------------------------------
    private const double CanvasWidth = 720;
    private const double CanvasHeight = 238;
    private const double TopMarginDip = 8;

    private const double CollapsedWidth = 188;
    private const double CollapsedMinWidth = 128;
    private const double CollapsedMaxWidth = 680;
    private const double CollapsedHeight = 30;
    private const double CollapsedCorner = 15;

    private const double ExpandedWidth = 372;
    private const double ExpandedHeight = 204;
    private const double ExpandedHeightCompact = 172;
    private const double ExpandedCorner = 26;

    // ---- Timings --------------------------------------------------------
    private const int ExpandDelayMs = 100;
    private const int CollapseDelayMs = 350;
    private static readonly TimeSpan ExpandDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan CollapseDuration = TimeSpan.FromMilliseconds(320);
    private static readonly TimeSpan CollapsedWidthAnimDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan CollapsedTextFade = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LyricFadeDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan SessionSwitchSlideDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan SessionSwitchScaleDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan SessionSwitchFadeDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SessionSwitchBackdropDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan SessionSwitchLabelDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan CollapsedSwitchSlideDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan CollapsedSwitchFadeDuration = TimeSpan.FromMilliseconds(180);
    private const double ExpandedSwitchSlideDistance = 32.0;
    private const double CollapsedSwitchSlideDistance = 10.0;
    private const long SessionWheelDebounceMs = 180;
    private const double BaseCollapsedWidth = 80.0;
    private const double MultiSessionWidthBonus = 12.0;

    // ---- Collapsed label marquee ----------------------------------------
    private const double CollapsedTextSafetyMargin = 4.0;
    private const double MarqueeOverflowThreshold = 1.5;
    private const double MarqueeEndGap = 8.0;
    private const double MarqueeScrollPixelsPerSecond = 42.0;
    private static readonly TimeSpan MarqueeStartHold = TimeSpan.FromSeconds(0.65);
    private static readonly TimeSpan MarqueeMinScroll = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan MarqueeMaxScroll = TimeSpan.FromSeconds(8.0);
    private static readonly TimeSpan MarqueeEndHold = TimeSpan.FromSeconds(0.9);
    private static readonly TimeSpan MarqueeReturnDuration = TimeSpan.FromSeconds(0.6);

    // ---- Performance: polling timer runs ONLY while playing -------------
    private const double TimerIntervalMs = 150;

    private static readonly Color SpotifyGreen = Color.FromRgb(29, 185, 84);
    private static readonly SolidColorBrush WhiteBrush = CreateFrozenBrush(Colors.White);

    private readonly MediaService _mediaService;
    private readonly LyricsService _lyricsService;
    private readonly SettingsService _settingsService;
    private readonly VolumeService _volumeService;
    private readonly PerformanceService _performanceService;
    private AppSettings _settings;

    // ---- Pill scale / opacity ------------------------------------------------
    private double _pillScale = 1.0;
    private double _pillOpacity = 1.0;

    // Last hotkey string successfully registered via RegisterOrUpdateHotkey. Used to
    // restore the previous combination when a newly requested hotkey conflicts.
    private string? _lastRegisteredHotkey;

    // ---- Volume HUD ----------------------------------------------------------
    private DispatcherTimer? _volumeHudTimer;

    // ---- State ----------------------------------------------------------
    private TrackInfo? _track;
    private string? _trackKey;
    private LyricsResult _lyrics = new();
    private (string Prev, string Current, string Next) _lyricLines = (string.Empty, string.Empty, string.Empty);
    private int _activeLyricIndex = -1;
    private int _renderedLyricIndex = int.MinValue;
    private double _renderedLyricOpacity = 1.0;

    private string _lastCollapsedText = string.Empty;
    private double _lastCollapsedOpacity = 1.0;
    private bool _collapsedSlotShowsA = true;
    private bool _lyricSlotShowsA = true;

    private bool _isExpanded;
    private bool _isExpandedPinned;
    private bool _pointerInsidePill;
    private bool _pointerOnTopEdge;
    private bool _isDockedHidden;
    private bool _isPeeking;
    private bool _autoHiddenByPause;
    private bool _isSeeking;

    public bool IsDockedVisible => !_isDockedHidden;
    private bool _isDisposed;
    private bool _lyricsEnabledForView = true;

    // True while a lyrics fetch for the currently-displayed (expanded) track is in flight.
    // While loading, the expanded card is kept at its full height so it never shrinks to the
    // no-lyrics size prematurely and get stuck there when the lyrics arrive.
    private bool _lyricsLoading;

    // ---- Session switching (multi-media) --------------------------------
    private int _pendingSwitchDirection;
    private long _lastSessionWheelTick = long.MinValue;
    private int _renderedSessionCount = -1;
    private int _renderedSessionIndex = -1;

    private DispatcherTimer? _expandTimer;
    private DispatcherTimer? _collapseTimer;
    private DispatcherTimer? _playbackTimer;
    private CancellationTokenSource? _lyricsCts;

    private Color _accentColor = SpotifyGreen;
    private AuroraPalette _palette = AuroraPalette.Default;

    public MainWindow(MediaService mediaService, LyricsService lyricsService, SettingsService settingsService)
    {
        ArgumentNullException.ThrowIfNull(mediaService);
        ArgumentNullException.ThrowIfNull(lyricsService);
        ArgumentNullException.ThrowIfNull(settingsService);

        _mediaService = mediaService;
        _lyricsService = lyricsService;
        _settingsService = settingsService;
        _settings = settingsService.Load();
        _lyricsEnabledForView = _settings.ShowLyricsInExpanded;
        _isExpandedPinned = _settings.PinExpanded;
        _pillScale = Math.Clamp(_settings.PillScale, 0.5, 2.0);
        _pillOpacity = Math.Clamp(_settings.PillOpacity, 0.70, 1.0);

        // Per-session volume control (Ctrl+mouse wheel over the pill).
        _volumeService = new VolumeService();
        _volumeService.VolumeChanged += OnVolumeServiceVolumeChanged;

        // Device- and battery-aware target FPS for the audio-reactive controls.
        _performanceService = new PerformanceService();
        _performanceService.PerformanceChanged += OnPerformanceChanged;
        _performanceService.Start();

        InitializeComponent();

        SeekBar.SeekPreview += OnSeekBarPreview;
        SeekBar.SeekCommitted += OnSeekBarCommitted;

        ApplyPerformanceTargets();

        Width = CanvasWidth;
        Height = CanvasHeight;
        Left = 0;
        Top = 0;

        Loaded += OnLoaded;
        Closed += OnWindowClosed;
        SourceInitialized += OnSourceInitialized;

        _mediaService.TrackChanged += OnTrackChanged;
    }

    // =====================================================================
    //  Window lifecycle
    // =====================================================================

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        WindowInterop.ApplyNoActivateToolWindow(this);

        // Centre the fixed canvas at the top of the chosen monitor, 8px below
        // the work-area top. The pill inside it sits at Margin.Top = 6.
        RefreshPosition();

        ApplyPalette(_palette, animate: false);
        ApplyEqualizerVisual(false);
        (string initialCollapsedText, double initialCollapsedOpacity) = ComputeCollapsedLabel();
        ApplyCollapsedText(initialCollapsedText, initialCollapsedOpacity, animate: false);
        UpdateSeekBarPlayingState();
        UpdatePlaybackTimer();
        UpdateLyricLines(force: true);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }

        ApplyPillScaleAndOpacity();
    }

    /// <summary>
    /// Registers the global show/hide hotkey from <see cref="AppSettings.Hotkey"/>, unregistering any
    /// previously registered hotkey first. If registration fails (conflict) logs a warning and keeps
    /// the previous working hotkey instead of crashing.
    /// </summary>
    public void RegisterOrUpdateHotkey()
    {
        if (_isDisposed)
        {
            return;
        }

        string requested = _settings.Hotkey;
        if (!HotkeyParser.TryParse(requested, out uint modifiers, out uint vk, out string normalized))
        {
            Log.Warn($"Invalid global hotkey '{requested}'; keeping previous.");
            return;
        }

        // Unregister the previously registered hotkey (by id) so we can re-register with the new combo.
        string? previous = _lastRegisteredHotkey;
        WindowInterop.UnregisterToggleHotkey(this);

        if (!WindowInterop.RegisterToggleHotkey(this, modifiers, vk))
        {
            // Registration failed (e.g. conflict with another app). Log and restore the
            // previously working hotkey instead of leaving nothing registered.
            Log.Warn($"Failed to register global hotkey '{normalized}' (conflict); restoring previous.");
            if (previous is not null &&
                HotkeyParser.TryParse(previous, out uint previousModifiers, out uint previousVk, out string _) &&
                WindowInterop.RegisterToggleHotkey(this, previousModifiers, previousVk))
            {
                _settings.Hotkey = previous;
                _settingsService.Save(_settings);
            }

            _lastRegisteredHotkey = previous;
            return;
        }

        _lastRegisteredHotkey = requested;
    }

    /// <summary>
    /// Applies <see cref="AppSettings.PillScale"/> (via ScaleTransform, pivoted at the pill's top-center so
    /// top-center positioning/centering is preserved) and <see cref="AppSettings.PillOpacity"/> to the pill.
    /// </summary>
    private void ApplyPillScaleAndOpacity()
    {
        if (_isDisposed || PillScaleTransform is null)
        {
            return;
        }

        double scale = Math.Clamp(_pillScale, 0.5, 2.0);
        PillScaleTransform.ScaleX = scale;
        PillScaleTransform.ScaleY = scale;

        if (Pill is not null)
        {
            // Only touch opacity when the pill is visible; a hidden pill must stay at 0
            // so the HideToTopEdge fade-out clock (FillBehavior.Stop) doesn't remain
            // attached and block later local assignments.
            if (!_isDockedHidden || _isPeeking)
            {
                Pill.BeginAnimation(OpacityProperty, null);
                Pill.Opacity = Math.Clamp(_pillOpacity, 0.70, 1.0);
            }
        }
    }

    private void OnVolumeServiceVolumeChanged(int percent)
    {
        ShowVolumeHud(percent);
    }

    private void ShowVolumeHud(int percent)
    {
        if (_isDisposed || VolumeHud is null)
        {
            return;
        }

        // Cancel any pending hide.
        if (_volumeHudTimer is not null)
        {
            _volumeHudTimer.Stop();
            _volumeHudTimer.Tick -= OnVolumeHudTimerTick;
        }

        VolumeHud.Text = Strings.VolumePercent(percent);
        VolumeHud.Visibility = Visibility.Visible;
        VolumeHud.BeginAnimation(OpacityProperty, null);
        VolumeHud.Opacity = 1.0;

        var timer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1200),
        };
        timer.Tick += OnVolumeHudTimerTick;
        _volumeHudTimer = timer;
        timer.Start();
    }

    private void OnVolumeHudTimerTick(object? sender, EventArgs e)
    {
        if (_volumeHudTimer is not null)
        {
            _volumeHudTimer.Stop();
            _volumeHudTimer.Tick -= OnVolumeHudTimerTick;
            _volumeHudTimer = null;
        }

        if (VolumeHud is not null && !_isDisposed)
        {
            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(200));
            VolumeHud.BeginAnimation(OpacityProperty, fade);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WindowInterop.WM_HOTKEY && wParam.ToInt32() == WindowInterop.HotkeyToggleId)
        {
            ToggleDockVisibility();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnHideClick(object sender, RoutedEventArgs e)
    {
        HideToTopEdge();
        e.Handled = true;
    }

    public void ToggleDockVisibility()
    {
        if (_isDockedHidden)
        {
            PinNotch();
        }
        else
        {
            HideToTopEdge();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshPosition();
        UpdateClipRegions();
        ApplyPerformanceTargets();
        UpdatePinToggleVisual();

        if (_isExpandedPinned && (!_isDockedHidden || _isPeeking))
        {
            ExpandPill();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        WindowInterop.UnregisterToggleHotkey(this);
        _mediaService.TrackChanged -= OnTrackChanged;
        StopAllTimers();
        CancelLyricsRequest();
        DisposePerformanceService();
        AudioMeterService.Shared.Dispose();
        _volumeService.Dispose();

        try
        {
            if (SeekBar != null)
            {
                SeekBar.SeekPreview -= OnSeekBarPreview;
                SeekBar.SeekCommitted -= OnSeekBarCommitted;
            }
        }
        catch
        {
            // The visual tree may already be gone.
        }
    }

    /// <summary>
    /// Called by <see cref="App"/> right before closing the window (tray exit)
    /// so no animation clock, timer or pending HTTP request keeps running.
    /// </summary>
    internal void PrepareForExit()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        WindowInterop.UnregisterToggleHotkey(this);
        _mediaService.TrackChanged -= OnTrackChanged;
        StopAllTimers();
        CancelLyricsRequest();
        DisposePerformanceService();
        AudioMeterService.Shared.Dispose();
        _volumeService.Dispose();

        try
        {
            Pill.BeginAnimation(WidthProperty, null);
            Pill.BeginAnimation(HeightProperty, null);
            Pill.BeginAnimation(OpacityProperty, null);
            PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            PlayPauseButton.BeginAnimation(OpacityProperty, null);
            ExpandedLayer.BeginAnimation(OpacityProperty, null);
            CollapsedLayer.BeginAnimation(OpacityProperty, null);
            CurrentLyricA.BeginAnimation(OpacityProperty, null);
            CurrentLyricB.BeginAnimation(OpacityProperty, null);
            CollapsedTextA.BeginAnimation(OpacityProperty, null);
            CollapsedTextB.BeginAnimation(OpacityProperty, null);
            CollapsedTextSlotA.BeginAnimation(OpacityProperty, null);
            CollapsedTextSlotB.BeginAnimation(OpacityProperty, null);
            StopCollapsedMarquee(CollapsedTextSlotA);
            StopCollapsedMarquee(CollapsedTextSlotB);

            // Session-switch animations
            ExpandedSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ExpandedSwitchContainer.BeginAnimation(OpacityProperty, null);
            CardBackdropArt.BeginAnimation(OpacityProperty, null);
            SourceAppLabel.BeginAnimation(OpacityProperty, null);
            CollapsedSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);

            MiniWave.IsPlaying = false;
        }
        catch
        {
            // Best effort only; the window is being torn down.
        }
    }

    // =====================================================================
    //  Positioning
    // =====================================================================

    /// <summary>
    /// Moves the window so that it is horizontally centred at the top of the
    /// selected monitor. Safe to call from the tray menu at any time.
    /// </summary>
    public void RefreshPosition()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            if (WindowInterop.PositionWindowTopCenter(this, _settings.MonitorIndex, CanvasWidth))
            {
                return;
            }

            Rect workArea = WindowInterop.GetMonitorWorkArea(_settings.MonitorIndex, this);
            if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0)
            {
                return;
            }

            Left = Math.Round(workArea.Left + (workArea.Width - CanvasWidth) / 2.0);
            Top = Math.Round(workArea.Top);
        }
        catch
        {
            // Monitor enumeration can transiently fail (display hot-plug).
        }
    }

    /// <summary>
    /// Re-applies everything that can change from the tray menu.
    /// </summary>
    public void RefreshFromSettings()
    {
        if (_isDisposed)
        {
            return;
        }

        _settings = _settingsService.Load();
        _lyricsEnabledForView = _settings.ShowLyricsInExpanded;
        _isExpandedPinned = _settings.PinExpanded;
        if (_isExpandedPinned && !_isExpanded && (!_isDockedHidden || _isPeeking))
        {
            ExpandPill();
        }
        _pillScale = Math.Clamp(_settings.PillScale, 0.5, 2.0);
        _pillOpacity = Math.Clamp(_settings.PillOpacity, 0.70, 1.0);
        RefreshPosition();
        ApplyPillScaleAndOpacity();
        RegisterOrUpdateHotkey();
        ApplyEqualizerColors();
        UpdateLyricLines(force: true);
        UpdateCollapsedLabel(animate: true);
        UpdateLyricsVisibility();
        UpdatePinToggleVisual();
        UpdatePlaybackTimer();
        EvaluateAutoHideWhenPaused();
    }

    // =====================================================================
    //  Track changes and lyrics fetching
    // =====================================================================

    private void OnTrackChanged(TrackInfo? track)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnTrackChanged(track)));
            return;
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            ApplyTrack(track);
        }
    }

    private string GetIdleText()
    {
        return _settings.SpotifyOnly ? Strings.WaitingForSpotify : Strings.WaitingForMedia;
    }

    private void ApplyTrack(TrackInfo? track)
    {
        TrackInfo? previous = _track;
        _track = track;

        // Point the shared audio analyser at the new media app's output.
        AudioMeterService.Shared.SetTargetApp(track?.SourceAppId);

        bool trackChanged = track is null
            ? _trackKey is not null
            : !string.Equals(track.TrackKey, _trackKey, StringComparison.Ordinal);

        if (track is null)
        {
            _trackKey = null;
        }
        else
        {
            _trackKey = track.TrackKey;
        }

        // ---- Decide whether this update is a session switch (possibly with the same track) ----
        int requestedDirection = _pendingSwitchDirection;
        _pendingSwitchDirection = 0;

        bool sourceChanged = previous is not null && track is not null &&
            !string.Equals(previous.SourceAppId, track.SourceAppId, StringComparison.OrdinalIgnoreCase);

        // Same source but a different session slot (e.g. two browser windows): still a switch.
        bool sessionMovedWithoutSourceChange = previous is not null && track is not null && !sourceChanged &&
            previous.SessionCount == track.SessionCount && previous.ActiveSessionIndex != track.ActiveSessionIndex;

        // A slider/dot click always requests a direction; when it lands without changing a track
        // key (e.g. two sessions of the same app moving around) still animate it.
        bool forcedSwitch = requestedDirection != 0 && previous is not null &&
            (previous.SourceAppId != (track?.SourceAppId ?? string.Empty) ||
             previous.ActiveSessionIndex != (track?.ActiveSessionIndex ?? -1));

        int switchDirection = requestedDirection;
        bool sessionSwitched = sourceChanged || sessionMovedWithoutSourceChange || forcedSwitch;
        if (sessionSwitched && switchDirection == 0)
        {
            // Automatic switches (e.g. Spotify starting over another app) animate like a forward switch.
            switchDirection = +1;
        }

        if (trackChanged || track is null)
        {
            ResetLyricsState();

            // Cancel any in-flight seek before the new track's timeline takes over.
            if (_isSeeking)
            {
                _isSeeking = false;
            }
        }
        else if (sourceChanged || sessionMovedWithoutSourceChange)
        {
            // Same metadata, different session: lyrics belong to the other app; re-fetch for the new one.
            ResetLyricsState();
            trackChanged = true;
        }

        // ---- Album art (same frozen BitmapImage for all slots) ----
        BitmapSource? art = track?.AlbumArt;
        CardBackdropArt.Source = art;
        CollapsedArt.Source = art;
        ExpandedArt.Source = art;
        bool hasArt = art is not null;
        CollapsedArtPlaceholder.Visibility = hasArt ? Visibility.Collapsed : Visibility.Visible;
        ExpandedArtPlaceholder.Visibility = hasArt ? Visibility.Collapsed : Visibility.Visible;

        // ---- 3-layer aurora palette + UI accent ----
        AuroraPalette palette = track is { Palette.Accent.A: > 0 } ? track.Palette : AuroraPalette.Default;
        ApplyPalette(palette, animate: true);

        // ---- Text ----
        if (track is null)
        {
            ExpandedTitle.Text = GetIdleText();
            ExpandedArtist.Text = string.Empty;
        }
        else
        {
            ExpandedTitle.Text = string.IsNullOrWhiteSpace(track.Title) ? Strings.UnknownTrack : track.Title;
            ExpandedArtist.Text = track.Artist ?? string.Empty;
        }

        // ---- Source label + session switcher ----
        string sourceLabel = track is not null
            ? (string.IsNullOrWhiteSpace(track.SourceAppName) ? MediaService.GetFriendlyAppName(track.SourceAppId) : track.SourceAppName)
            : GetIdleText();
        if (!string.Equals(SourceAppLabel.Text, sourceLabel, StringComparison.Ordinal))
        {
            SourceAppLabel.Text = sourceLabel;
        }
        UpdateSessionSwitcher(track);
        UpdateCollapsedSessionDots(track);

        UpdatePlayPauseGlyph();
        UpdateShuffleRepeatVisuals();

        // Decide up front whether we'll fetch lyrics for this track. While a fetch is in flight
        // and the card is expanded, keep it at full height instead of shrinking to the no-lyrics
        // size prematurely (it would otherwise get stuck there when the lyrics arrive).
        _lyricsLoading = track is not null
            && IsSpotifyTrack(track)
            && trackChanged
            && !string.IsNullOrWhiteSpace(track.Title);

        UpdateLyricsVisibility();
        UpdateCollapsedLabel(animate: true);

        UpdateLyricLines(force: true);
        UpdateProgress(force: true);
        UpdateSeekBarPlayingState();

        UpdatePlaybackTimer();
        ApplyEqualizerVisual(track?.IsPlaying == true);
        EvaluateAutoHideWhenPaused();

        // ---- Smooth One UI Now Bar switch animation when the session changed ----
        if (sessionSwitched && switchDirection != 0)
        {
            PlaySessionSwitchAnimation(switchDirection);
        }

        // ---- Kick off lyrics fetch for the new track ----
        // Lyrics are a Spotify-only feature: non-Spotify sessions (Disney+, Chrome, Edge, ...)
        // must never touch LyricsService (no disk/memory cache lookup, no network) and must
        // never inherit a previous track's lyrics.
        if (IsSpotifyTrack(track) && trackChanged && !string.IsNullOrWhiteSpace(track!.Title))
        {
            // Start from a clean cancellation token: the previous request was cancelled above.
            CancellationTokenSource cts = new();
            _lyricsCts = cts;
            string artist = track.Artist ?? string.Empty;
            string title = track.Title;
            string album = track.Album ?? string.Empty;
            TimeSpan duration = track.Duration;
            string requestedKey = _trackKey ?? string.Empty;
            _ = FetchLyricsAsync(artist, title, album, duration, requestedKey, cts);
        }
    }

    /// <summary>
    /// Only Spotify tracks are eligible for lyrics (fetching and display).
    /// </summary>
    private bool IsSpotifyTrack(TrackInfo? track) =>
        track is not null && MediaService.IsSpotifyAppId(track.SourceAppId);

    // =====================================================================
    //  Accent colour
    // =====================================================================

    private void ApplyPalette(AuroraPalette palette, bool animate)
    {
        _ = animate;
        _palette = palette;
        _accentColor = palette.Accent;

        SeekBar.Palette = palette;

        ApplyEqualizerColors();
        UpdateShuffleRepeatVisuals();
    }

    private void ApplyEqualizerColors()
    {
        MiniWave.Palette = _palette;
        MiniWave.Opacity = _track?.IsPlaying == true ? 0.98 : 0.72;
    }

    // =====================================================================
    //  Playback timer — strictly gated by IsPlaying
    // =====================================================================

    private void UpdatePlaybackTimer()
    {
        bool visuallyActive = !_isDockedHidden || _isPeeking;
        bool shouldRun = !_isDisposed && visuallyActive && _track?.IsPlaying == true;

        if (shouldRun)
        {
            if (_playbackTimer is null)
            {
                _playbackTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(TimerIntervalMs),
                };
                _playbackTimer.Tick += OnPlaybackTick;
            }

            if (!_playbackTimer.IsEnabled)
            {
                _playbackTimer.Start();
            }
        }
        else
        {
            if (_playbackTimer is not null && _playbackTimer.IsEnabled)
            {
                _playbackTimer.Stop();
            }
        }
    }

    private void StopAllTimers()
    {
        if (_expandTimer is not null)
        {
            _expandTimer.Stop();
            _expandTimer.Tick -= OnExpandTimerTick;
            _expandTimer = null;
        }

        if (_collapseTimer is not null)
        {
            _collapseTimer.Stop();
            _collapseTimer.Tick -= OnCollapseTimerTick;
            _collapseTimer = null;
        }

        if (_playbackTimer is not null)
        {
            _playbackTimer.Stop();
            _playbackTimer.Tick -= OnPlaybackTick;
            _playbackTimer = null;
        }

        if (_volumeHudTimer is not null)
        {
            _volumeHudTimer.Stop();
            _volumeHudTimer.Tick -= OnVolumeHudTimerTick;
            _volumeHudTimer = null;
        }
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        TrackInfo? track = _track;
        if (_isDisposed || track is null || !track.IsPlaying)
        {
            UpdatePlaybackTimer();
            return;
        }

        UpdateProgress(force: false);
        UpdateLyricLines(force: false);
        UpdateCollapsedLabel(animate: true);
        UpdatePlayPauseGlyph();
    }

    // =====================================================================
    //  Progress + seek bar
    // =====================================================================

    private double _lastSeekRatio = -1;
    private double _lastSeekDurationSeconds = -1;

    private void UpdateProgress(bool force)
    {
        TrackInfo? track = _track;
        if (track is null)
        {
            ElapsedLabel.Text = "0:00";
            DurationLabel.Text = "0:00";
            SetSeekVisual(0.0, 0.0);
            return;
        }

        TimeSpan duration = track.Duration;
        TimeSpan position = track.GetInterpolatedPosition();
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (position > duration && duration > TimeSpan.Zero)
        {
            position = duration;
        }

        double ratio = duration > TimeSpan.Zero ? Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0.0, 1.0) : 0.0;

        if (!_isSeeking && !SeekBar.IsDragging && (force || Math.Abs(ratio - _lastSeekRatio) >= 0.0005 || Math.Abs(duration.TotalSeconds - _lastSeekDurationSeconds) >= 0.05))
        {
            SetSeekVisual(ratio, duration.TotalSeconds);
        }

        if (!_isSeeking && !SeekBar.IsDragging)
        {
            ElapsedLabel.Text = FormatTime(position);
        }

        DurationLabel.Text = FormatTime(duration);
        UpdateSeekBarPlayingState();
    }

    private void SetSeekVisual(double ratio, double durationSeconds)
    {
        _lastSeekRatio = ratio;
        _lastSeekDurationSeconds = durationSeconds;
        SeekBar.Value = ratio;
    }

    private void UpdateSeekBarPlayingState()
    {
        SeekBar.IsPlaying = _track?.IsPlaying == true && _isExpanded;
    }

    private static string FormatTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        long totalSeconds = (long)value.TotalSeconds;
        long hours = totalSeconds / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        long seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }

    private void OnSeekBarPreview(double ratio)
    {
        if (_isDisposed)
        {
            return;
        }

        _isSeeking = true;
        CancelCollapseTimer();
        UpdateElapsedFromRatio(ratio);
    }

    private void OnSeekBarCommitted(double ratio)
    {
        if (_isDisposed)
        {
            return;
        }

        _isSeeking = false;
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        UpdateElapsedFromRatio(clamped);

        TrackInfo? track = _track;
        if (track is not null && track.Duration > TimeSpan.Zero)
        {
            TimeSpan target = TimeSpan.FromSeconds(track.Duration.TotalSeconds * clamped);
            _ = SeekSafelyAsync(target);
        }

        if (((_isExpanded && !_isExpandedPinned) || (!_isExpandedPinned && _settings.AutoHideWhenPaused && _track?.IsPlaying != true))
            && !_pointerInsidePill && !SeekBar.IsDragging)
        {
            DispatcherTimer timer = EnsureCollapseTimer();
            timer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMs);
            timer.Start();
        }
    }

    private void UpdateElapsedFromRatio(double ratio)
    {
        TrackInfo? track = _track;
        if (track is null)
        {
            return;
        }

        ElapsedLabel.Text = FormatTime(TimeSpan.FromSeconds(track.Duration.TotalSeconds * Math.Clamp(ratio, 0.0, 1.0)));
    }

    private async Task SeekSafelyAsync(TimeSpan target)
    {
        try
        {
            await _mediaService.SeekAsync(target);
        }
        catch
        {
            // Transport calls can fail transiently; ignore.
        }
    }

    // =====================================================================
    //  Transport buttons
    // =====================================================================

    private bool _transportBusy;

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _transportBusy)
        {
            return;
        }

        _ = TogglePlayPauseAsync();
    }

    private async Task TogglePlayPauseAsync()
    {
        TrackInfo? track = _track;
        if (track is null)
        {
            // Nothing is playing yet ("Medya bekleniyor..." / "Spotify bekleniyor..."):
            // start Spotify minimized in the background and ask it to play.
            _transportBusy = true;
            try
            {
                await _mediaService.LaunchSpotifyAndPlayAsync();
            }
            catch
            {
                // Launch failures are transient; stay on the idle state.
            }
            finally
            {
                _transportBusy = false;
            }

            return;
        }

        _transportBusy = true;
        bool wasPlaying = track.IsPlaying;

        // Optimistic visual feedback; the real state arrives via TrackChanged.
        track.IsPlaying = !wasPlaying;
        UpdatePlayPauseGlyph();
        ApplyEqualizerVisual(track.IsPlaying);
        UpdateSeekBarPlayingState();
        UpdatePlaybackTimer();

        try
        {
            await _mediaService.PlayPauseAsync();
        }
        catch
        {
            // Revert optimistic state if the request failed.
            track.IsPlaying = wasPlaying;
            UpdatePlayPauseGlyph();
            ApplyEqualizerVisual(wasPlaying);
            UpdateSeekBarPlayingState();
            UpdatePlaybackTimer();
        }
        finally
        {
            _transportBusy = false;
        }
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _transportBusy)
        {
            return;
        }

        _ = RunTransportAsync(() => _mediaService.PreviousTrackAsync(), 0);
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _transportBusy)
        {
            return;
        }

        _ = RunTransportAsync(() => _mediaService.NextTrackAsync(), 1);
    }

    private void OnShuffleClick(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _transportBusy || _track is null || !_track.CanShuffle)
        {
            return;
        }

        _track.IsShuffleActive = !_track.IsShuffleActive;
        UpdateShuffleRepeatVisuals();
        _ = RunTransportAsync(async () => { _ = await _mediaService.ToggleShuffleAsync(); }, 2);
    }

    private void OnRepeatClick(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _transportBusy || _track is null || !_track.CanRepeat)
        {
            return;
        }

        _track.RepeatMode = _track.RepeatMode switch
        {
            RepeatMode.None => RepeatMode.List,
            RepeatMode.List => RepeatMode.Track,
            _ => RepeatMode.None,
        };
        UpdateShuffleRepeatVisuals();
        _ = RunTransportAsync(async () => { _ = await _mediaService.CycleRepeatModeAsync(); }, 3);
    }

    private void UpdateShuffleRepeatVisuals()
    {
        TrackInfo? track = _track;
        SolidColorBrush accentBrush = CreateFrozenBrush(_accentColor);
        SolidColorBrush inactiveBrush = CreateFrozenBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        ShuffleButton.IsEnabled = track?.CanShuffle == true;
        bool shuffleOn = track?.IsShuffleActive == true;
        ShuffleButton.Foreground = shuffleOn ? accentBrush : inactiveBrush;
        ShuffleDot.Fill = accentBrush;
        ShuffleDot.Visibility = shuffleOn ? Visibility.Visible : Visibility.Hidden;

        RepeatButton.IsEnabled = track?.CanRepeat == true;
        RepeatMode repeat = track?.RepeatMode ?? RepeatMode.None;
        bool repeatOn = repeat != RepeatMode.None;
        RepeatButton.Foreground = repeatOn ? accentBrush : inactiveBrush;
        RepeatGlyph.Text = repeat == RepeatMode.Track ? "\uE8ED" : "\uE8EE";
        RepeatDot.Fill = accentBrush;
        RepeatDot.Visibility = repeatOn ? Visibility.Visible : Visibility.Hidden;

        UpdatePinToggleVisual();
    }

    private async Task RunTransportAsync(Func<Task> action, int kind)
    {
        _transportBusy = true;
        try
        {
            await action();
            _ = kind;
        }
        catch
        {
            // Transport calls can fail transiently; ignore.
        }
        finally
        {
            _transportBusy = false;
        }
    }

    private void UpdatePlayPauseGlyph()
    {
        bool isPlaying = _track?.IsPlaying == true;
        string desired = isPlaying ? "True" : "False";
        if (!Equals(PlayPauseButton.Tag, desired))
        {
            PlayPauseButton.Tag = desired;
        }
    }

    // =====================================================================
    //  Mini equalizer (only animates while IsPlaying)
    // =====================================================================

    private void ApplyEqualizerVisual(bool playing)
    {
        MiniWave.IsPlaying = playing && !_isExpanded && (!_isDockedHidden || _isPeeking);
    }

    // =====================================================================
    //  Device- / battery-aware performance (target FPS for both controls)
    // =====================================================================

    private void OnPerformanceChanged(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        void Apply()
        {
            ApplyPerformanceTargets();
            RefreshPosition();
        }

        if (Dispatcher.CheckAccess())
        {
            Apply();
        }
        else if (!Dispatcher.HasShutdownStarted)
        {
            try
            {
                _ = Dispatcher.BeginInvoke(new Action(Apply));
            }
            catch (TaskCanceledException)
            {
                // Dispatcher is shutting down.
            }
        }
    }

    /// <summary>
    /// Pushes the detected target FPS (30 / 60 / 120) to the audio-reactive controls.
    /// Safe to call repeatedly; setting the same value is a no-op.
    /// </summary>
    private void ApplyPerformanceTargets()
    {
        if (_isDisposed)
        {
            return;
        }

        int fps = _performanceService.TargetFps;
        try
        {
            MiniWave.TargetFps = fps;
            SeekBar.TargetFps = fps;
        }
        catch
        {
            // Controls may not be fully constructed during shutdown.
        }
    }

    private void DisposePerformanceService()
    {
        _performanceService.PerformanceChanged -= OnPerformanceChanged;
        _performanceService.Dispose();
    }

    // =====================================================================
    //  Small helpers
    // =====================================================================

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
