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

namespace SpotifyDynamicIsland
{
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

        private const double ExpandedWidth = 396;
        private const double ExpandedHeight = 190;
        private const double ExpandedHeightCompact = 152;
        private const double ExpandedCorner = 28;

        // ---- Sizes of the fixed 428px wide content frame ---------------------
        private const double ArtFrameWidth = 428;
        private const double CollapsedLeftClip = (ArtFrameWidth - CollapsedWidth) / 2.0; // 59 — no side margin in collapsed mode
        private const double ExpandedSideMargin = 16;
        private const double CollapsedArtMarginLeft = 9;
        private const double CollapsedArtMarginTop = 7;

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

        // ---- Collapsed label marquee (only when a lyric still exceeds the max pill) ----
        private const double CollapsedTextSafetyMargin = 4.0;
        private const double MarqueeOverflowThreshold = 1.5;
        private const double MarqueeEndGap = 8.0;
        private const double MarqueeScrollPixelsPerSecond = 42.0;
        private static readonly TimeSpan MarqueeStartHold = TimeSpan.FromSeconds(0.65);
        private static readonly TimeSpan MarqueeMinScroll = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan MarqueeMaxScroll = TimeSpan.FromSeconds(8.0);
        private static readonly TimeSpan MarqueeEndHold = TimeSpan.FromSeconds(0.9);
        private static readonly TimeSpan MarqueeReturnDuration = TimeSpan.FromSeconds(0.6);

        // ---- Performance: polling timer runs ONLY while playing ---------------
        private const double TimerIntervalMs = 150;

        private static readonly Color SpotifyGreen = Color.FromRgb(29, 185, 84);
        private static readonly Color InactiveGreen = Color.FromRgb(46, 60, 50);
        private static readonly SolidColorBrush WhiteBrush = CreateFrozenBrush(Colors.White);

        private readonly MediaService _mediaService;
        private readonly LyricsService _lyricsService;
        private readonly SettingsService _settingsService;
        private readonly PerformanceService _performanceService;
        private AppSettings _settings;

        // ---- State -----------------------------------------------------------
        private TrackInfo? _track;
        private string? _trackKey;
        private LyricsResult _lyrics = new();
        private (string Prev, string Current, string Next) _lyricLines = (string.Empty, string.Empty, string.Empty);
        private int _activeLyricIndex = -1;
        private int _renderedLyricIndex = int.MinValue;

        private string _lastCollapsedText = string.Empty;
        private bool _collapsedSlotShowsA = true;
        private bool _lyricSlotShowsA = true;

        private bool _isExpanded;
        private bool _pointerInsidePill;
        private bool _pointerOnTopEdge;
        private bool _isDockedHidden;
        private bool _isPeeking;
        private bool _autoHiddenByPause;
        private bool _isSeeking;

        public bool IsDockedVisible => !_isDockedHidden;
        private bool _isDisposed;
        private bool _lyricsEnabledForView = true;

        // ---- Session switching (multi-media) ---------------------------------
        // -1 = prev/up, +1 = next/down, 0 = no explicit request (auto / same source).
        private int _pendingSwitchDirection;
        private long _lastSessionWheelTick = long.MinValue;
        private int _renderedSessionCount = -1;
        private int _renderedSessionIndex = -1;

        private DispatcherTimer? _expandTimer;
        private DispatcherTimer? _collapseTimer;
        private DispatcherTimer? _playbackTimer;
        private CancellationTokenSource? _lyricsCts;

        private Color _accentColor = SpotifyGreen;



        private sealed class AnimatableFace
        {
            public FrameworkElement Element { get; }
            public double FromWidth { get; }
            public double FromHeight { get; }
            public double FromCorner { get; }
            public bool EnteringCollapsed { get; }

            private bool _isCollapsed;

            public AnimatableFace(FrameworkElement element, double fromWidth, double fromHeight, double fromCorner, bool enteringCollapsed)
            {
                Element = element;
                FromWidth = fromWidth;
                FromHeight = fromHeight;
                FromCorner = fromCorner;
                EnteringCollapsed = enteringCollapsed;
                _isCollapsed = enteringCollapsed;
            }

            public void ApplyCollapsed(bool collapsed)
            {
                _isCollapsed = collapsed;
                Element.Opacity = collapsed ? 1 : 0;
                Element.IsHitTestVisible = collapsed;
            }
        }

        public MainWindow(MediaService mediaService, LyricsService lyricsService, SettingsService settingsService)
        {
            ArgumentNullException.ThrowIfNull(mediaService);
            ArgumentNullException.ThrowIfNull(lyricsService);
            ArgumentNullException.ThrowIfNull(settingsService);

            _mediaService = mediaService;
            _lyricsService = lyricsService;
            _settingsService = settingsService;
            _settings = settingsService.Load();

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

            ApplyAccent(_accentColor, animate: false);
            ApplyEqualizerVisual(false);
            ApplyCollapsedText(ComputeCollapsedText(), animate: false);
            UpdateSeekBarPlayingState();
            UpdatePlaybackTimer();
            UpdateLyricLines(force: true);

            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WndProc);
                WindowInterop.RegisterToggleHotkey(this);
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

        public void HideToTopEdge()
        {
            if (_isDisposed) return;

            CancelExpandTimer();
            CancelCollapseTimer();
            _isDockedHidden = true;
            _isPeeking = false;
            _autoHiddenByPause = false;

            if (_isExpanded)
            {
                CollapsePill();
            }

            StopCollapsedMarquee(CollapsedTextSlotA);
            StopCollapsedMarquee(CollapsedTextSlotB);
            TopEdgeTrigger.Visibility = Visibility.Visible;
            Pill.IsHitTestVisible = false;
            AnimatePillDock(show: false);
            UpdatePlaybackTimer();
            UpdateSeekBarPlayingState();
            ApplyEqualizerVisual(false);
        }

        public void PinNotch()
        {
            if (_isDisposed) return;

            CancelCollapseTimer();
            _isDockedHidden = false;
            _isPeeking = false;
            _autoHiddenByPause = false;
            ResumeCollapsedMarquee();
            TopEdgeTrigger.Visibility = Visibility.Collapsed;
            Pill.IsHitTestVisible = true;

            if (!IsVisible)
            {
                Show();
            }

            RefreshPosition();
            AnimatePillDock(show: true);
            UpdateProgress(force: true);
            UpdateLyricLines(force: true);
            UpdateCollapsedLabel(animate: false);
            UpdatePlaybackTimer();
            UpdateSeekBarPlayingState();
            ApplyEqualizerVisual(_track?.IsPlaying == true);
        }

        private void EnterPeekMode()
        {
            if (_isDisposed || !_isDockedHidden || _isPeeking) return;

            CancelCollapseTimer();
            _isPeeking = true;
            ResumeCollapsedMarquee();
            Pill.IsHitTestVisible = true;
            AnimatePillDock(show: true);
            UpdateProgress(force: true);
            UpdateLyricLines(force: true);
            UpdateCollapsedLabel(animate: false);
            UpdatePlaybackTimer();
            UpdateSeekBarPlayingState();
            ApplyEqualizerVisual(_track?.IsPlaying == true);
        }

        private void AnimatePillDock(bool show)
        {
            var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(180);

            PillSlideTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(show ? 0.0 : -56.0, dur) { EasingFunction = ease });
            Pill.BeginAnimation(OpacityProperty,
                new DoubleAnimation(show ? 1.0 : 0.0, dur) { EasingFunction = ease });
        }

        private void OnTopEdgeMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _pointerOnTopEdge = true;
            CancelCollapseTimer();
            if (_isDockedHidden && !_isPeeking)
            {
                EnterPeekMode();
            }
        }

        private void OnTopEdgeMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _pointerOnTopEdge = false;
            if (_isDockedHidden && _isPeeking && !_pointerInsidePill && !_isSeeking && !SeekBar.IsDragging)
            {
                DispatcherTimer timer = EnsureCollapseTimer();
                timer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMs);
                timer.Start();
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            RefreshPosition();
            UpdateClipRegions();
            ApplyPerformanceTargets();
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

            try
            {
                Pill.BeginAnimation(WidthProperty, null);
                Pill.BeginAnimation(HeightProperty, null);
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
            RefreshPosition();
            ApplyEqualizerColors();
            UpdateCollapsedLabel(animate: true);
            UpdateLyricLines(force: true);
            UpdateLyricsVisibility();
            UpdatePlaybackTimer();
            EvaluateAutoHideWhenPaused();
        }

        private void EvaluateAutoHideWhenPaused()
        {
            if (_isDisposed)
            {
                return;
            }

            bool isPlaying = _track?.IsPlaying == true;

            if (_settings.AutoHideWhenPaused)
            {
                if (!isPlaying)
                {
                    if (!_isDockedHidden && !_pointerInsidePill && !_pointerOnTopEdge && !_isSeeking && !SeekBar.IsDragging)
                    {
                        HideToTopEdge();
                        _autoHiddenByPause = true;
                    }
                }
                else if (_autoHiddenByPause && _isDockedHidden)
                {
                    PinNotch();
                }
            }
            else if (_autoHiddenByPause && _isDockedHidden)
            {
                PinNotch();
            }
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

            // ---- Accent colour (glow + seek fill + equalizer) ----
            Color accent = track is not null ? track.AccentColor : SpotifyGreen;
            if (accent.A == 0)
            {
                accent = SpotifyGreen;
            }

            ApplyAccent(accent, animate: true);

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

        /// <summary>
        /// Cancels any in-flight lyrics request and clears every piece of lyric state.
        /// Must be called on the UI thread. The rendered lyric slots are emptied immediately
        /// so no stale line can linger (e.g. while the LyricsArea is already collapsed).
        /// </summary>
        private void ResetLyricsState()
        {
            CancelLyricsRequest();
            _lyrics = new LyricsResult();
            _lyricLines = (string.Empty, string.Empty, string.Empty);
            _activeLyricIndex = -1;
            ClearRenderedLyricLine();
        }

        private void ClearRenderedLyricLine()
        {
            if (_renderedLyricIndex == int.MinValue &&
                CurrentLyricA.Text.Length == 0 &&
                CurrentLyricB.Text.Length == 0)
            {
                return;
            }

            _renderedLyricIndex = int.MinValue;
            _lyricLines = (string.Empty, string.Empty, string.Empty);
            ApplySingleLyricCrossfade(force: true, string.Empty);
        }

        private async Task FetchLyricsAsync(
            string artist,
            string title,
            string album,
            TimeSpan duration,
            string requestedKey,
            CancellationTokenSource cts)
        {
            // Defensive gate: never hit LyricsService (cache or network) for a non-Spotify track,
            // even if a fetch was somehow scheduled without going through the ApplyTrack check.
            TrackInfo? requestedTrack = _track;
            if (!IsSpotifyTrack(requestedTrack) || !string.Equals(requestedTrack!.TrackKey, requestedKey, StringComparison.Ordinal))
            {
                return;
            }

            LyricsResult result = new();
            try
            {
                result = await _lyricsService.GetLyricsAsync(artist, title, album, duration, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                result = new LyricsResult();
            }

            if (cts.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            void Apply()
            {
                if (cts.IsCancellationRequested || _isDisposed)
                {
                    return;
                }

                if (!ReferenceEquals(_lyricsCts, cts))
                {
                    return;
                }

                if (!string.Equals(_trackKey, requestedKey, StringComparison.Ordinal))
                {
                    return;
                }

                // The active track may have changed to a non-Spotify session while the request was in flight.
                if (!IsSpotifyTrack(_track))
                {
                    return;
                }

                _lyrics = result ?? new LyricsResult();
                _activeLyricIndex = -1;
                _renderedLyricIndex = int.MinValue;

                UpdateLyricsVisibility();
                UpdateLyricLines(force: true);
                UpdateCollapsedLabel(animate: true);
                UpdateProgress(force: true);
            }

            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                Apply();
            }
            else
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

        private void CancelLyricsRequest()
        {
            CancellationTokenSource? cts = _lyricsCts;
            _lyricsCts = null;
            if (cts is null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation races.
            }
            finally
            {
                cts.Dispose();
            }
        }

        // =====================================================================
        //  Lyrics visibility
        // =====================================================================

        private void UpdateLyricsVisibility()
        {
            bool lyricsEnabled = IsSpotifyTrack(_track) && _lyrics.HasSyncedLyrics && _lyricsEnabledForView;

            LyricsArea.Visibility = lyricsEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (!lyricsEnabled)
            {
                // Never leave a stale line in the (possibly hidden) lyric slots.
                ClearRenderedLyricLine();
            }

            LyricsToggle.IsChecked = _lyricsEnabledForView;

            if (_isExpanded)
            {
                AnimatePillHeight(GetTargetExpandedHeight(), ExpandDuration);
            }
        }

        private void OnLyricsToggleClick(object sender, RoutedEventArgs e)
        {
            _lyricsEnabledForView = LyricsToggle.IsChecked != false;
            UpdateLyricsVisibility();
            UpdateLyricLines(force: true);
            UpdateCollapsedLabel(animate: true);
        }

        private void UpdateLyricLines(bool force)
        {
            TrackInfo? track = _track;
            if (!IsSpotifyTrack(track) || !_lyrics.HasSyncedLyrics || !_lyricsEnabledForView)
            {
                if (force || _renderedLyricIndex != int.MinValue)
                {
                    ClearRenderedLyricLine();
                }

                return;
            }

            IReadOnlyList<LyricLine> lines = _lyrics.Lines;
            TimeSpan position = track!.GetInterpolatedPosition();
            int index = LyricsService.FindActiveLineIndex(lines, position, _settings.LyricsOffsetMs);

            // Don't fire the fade/fade-in every tick when nothing changed.
            if (!force && index == _activeLyricIndex)
            {
                return;
            }

            _activeLyricIndex = index;

            string prev = index > 0 ? lines[index - 1].Text : string.Empty;
            string current = index >= 0 && index < lines.Count ? lines[index].Text : string.Empty;
            string next = index + 1 >= 0 && index + 1 < lines.Count ? lines[index + 1].Text : string.Empty;

            _lyricLines = (prev, current, next);
            _renderedLyricIndex = index;
            ApplySingleLyricCrossfade(force, current);
        }

        private void ApplySingleLyricCrossfade(bool force, string current)
        {
            TextBlock active = _lyricSlotShowsA ? CurrentLyricA : CurrentLyricB;
            if (!force && string.Equals(active.Text, current, StringComparison.Ordinal))
            {
                return;
            }

            if (force)
            {
                CurrentLyricA.BeginAnimation(OpacityProperty, null);
                CurrentLyricB.BeginAnimation(OpacityProperty, null);
                CurrentLyricA.Text = current;
                CurrentLyricA.Opacity = 1;
                CurrentLyricB.Text = string.Empty;
                CurrentLyricB.Opacity = 0;
                _lyricSlotShowsA = true;
                return;
            }

            TextBlock outgoing = active;
            TextBlock incoming = _lyricSlotShowsA ? CurrentLyricB : CurrentLyricA;
            _lyricSlotShowsA = !_lyricSlotShowsA;

            outgoing.BeginAnimation(OpacityProperty, null);
            incoming.BeginAnimation(OpacityProperty, null);
            incoming.Text = current;
            incoming.Opacity = 0;

            if (string.IsNullOrEmpty(outgoing.Text))
            {
                outgoing.Opacity = 0;
            }
            else
            {
                DoubleAnimation fadeOut = new(1.0, 0.0, LyricFadeDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
                };
                outgoing.BeginAnimation(OpacityProperty, fadeOut);
            }

            DoubleAnimation fadeIn = new(0.0, 1.0, LyricFadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            incoming.BeginAnimation(OpacityProperty, fadeIn);
        }

        // =====================================================================
        //  Collapsed label (crossfading lyric / "Title — Artist" / idle text)
        // =====================================================================

        private string ComputeCollapsedText()
        {
            if (_track is null)
            {
                return GetIdleText();
            }

            if (IsSpotifyTrack(_track) && _lyrics.HasSyncedLyrics && _settings.ShowLyricsInCollapsed && _lyricsEnabledForView)
            {
                string current = _lyricLines.Current;
                if (!string.IsNullOrWhiteSpace(current))
                {
                    return current;
                }
                if (!string.IsNullOrWhiteSpace(_lyricLines.Next))
                {
                    return _lyricLines.Next;
                }
                return _lyricLines.Prev;
            }

            string title = _track.Title ?? string.Empty;
            string artist = _track.Artist ?? string.Empty;
            if (title.Length == 0 && artist.Length == 0)
            {
                return _track.SourceAppName ?? GetIdleText();
            }

            if (title.Length == 0)
            {
                return artist;
            }

            return artist.Length == 0 ? title : $"{title} — {artist}";
        }

        private void UpdateCollapsedLabel(bool animate)
        {
            string text = ComputeCollapsedText();
            if (string.Equals(text, _lastCollapsedText, StringComparison.Ordinal))
            {
                return;
            }

            ApplyCollapsedText(text, animate);
        }

        private void ApplyCollapsedText(string text, bool animate)
        {
            if (string.Equals(text, _lastCollapsedText, StringComparison.Ordinal) && (CollapsedTextA.Text == text || CollapsedTextB.Text == text))
            {
                return;
            }

            _lastCollapsedText = text;
            _collapsedSlotShowsA = !_collapsedSlotShowsA;

            StackPanel outgoingSlot = _collapsedSlotShowsA ? CollapsedTextSlotB : CollapsedTextSlotA;
            StackPanel incomingSlot = _collapsedSlotShowsA ? CollapsedTextSlotA : CollapsedTextSlotB;
            TextBlock outgoing = _collapsedSlotShowsA ? CollapsedTextB : CollapsedTextA;
            TextBlock incoming = _collapsedSlotShowsA ? CollapsedTextA : CollapsedTextB;

            outgoingSlot.BeginAnimation(OpacityProperty, null);
            incomingSlot.BeginAnimation(OpacityProperty, null);

            incoming.Text = text;
            PrepareCollapsedSlot(incomingSlot, text);
            incomingSlot.Opacity = 0;

            if (!animate)
            {
                StopCollapsedMarquee(outgoingSlot);
                outgoingSlot.Opacity = 0;
                outgoing.Text = string.Empty;
                incomingSlot.Opacity = 1;

                if (!_isExpanded)
                {
                    Pill.BeginAnimation(WidthProperty, null);
                    Pill.Width = GetTargetCollapsedWidth(text);
                }
                return;
            }

            if (string.IsNullOrEmpty(outgoing.Text))
            {
                StopCollapsedMarquee(outgoingSlot);
                outgoingSlot.Opacity = 0;
            }
            else
            {
                DoubleAnimation fadeOut = new(1.0, 0.0, CollapsedTextFade)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
                };
                fadeOut.Completed += (_, _) =>
                {
                    if (outgoingSlot.Opacity < 0.01)
                    {
                        StopCollapsedMarquee(outgoingSlot);
                    }
                };
                outgoingSlot.BeginAnimation(OpacityProperty, fadeOut);
            }

            DoubleAnimation fadeIn = new(0.0, 1.0, CollapsedTextFade)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            incomingSlot.BeginAnimation(OpacityProperty, fadeIn);

            if (!_isExpanded)
            {
                AnimateCollapsedPillWidth(GetTargetCollapsedWidth(text));
            }
        }

        /// <summary>
        /// Restores a collapsed text slot to its resting (non-marquee) state: no X animation,
        /// X = 0 and horizontally centred.
        /// </summary>
        private void StopCollapsedMarquee(StackPanel slot)
        {
            if (slot.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.X = 0;
            }

            slot.HorizontalAlignment = HorizontalAlignment.Center;
        }

        /// <summary>
        /// (Re)starts the marquee for the collapsed slot currently showing text. No-op when
        /// expanded or when the label already fits.
        /// </summary>
        private void ResumeCollapsedMarquee()
        {
            if (_isDisposed || _isExpanded)
            {
                return;
            }

            StackPanel visibleSlot = _collapsedSlotShowsA ? CollapsedTextSlotA : CollapsedTextSlotB;
            TextBlock visibleText = _collapsedSlotShowsA ? CollapsedTextA : CollapsedTextB;
            if (!string.IsNullOrEmpty(visibleText.Text))
            {
                PrepareCollapsedSlot(visibleSlot, visibleText.Text);
            }
        }

        /// <summary>
        /// Resets a slot for new content and (when the lyric would still be clipped inside the
        /// widest pill) starts a smooth horizontal marquee scroll that loops forever.
        /// </summary>
        private void PrepareCollapsedSlot(StackPanel slot, string text)
        {
            StopCollapsedMarquee(slot);

            if (_isExpanded || (_isDockedHidden && !_isPeeking))
            {
                return;
            }

            double overflow = GetCollapsedTextOverflow(text);
            if (overflow <= MarqueeOverflowThreshold || slot.RenderTransform is not TranslateTransform translate)
            {
                return;
            }

            // Full natural width is measured inside the horizontally scrolling StackPanel, so
            // left-aligning the slot exposes the entire lyric while CollapsedTextBoxHost clips it.
            slot.HorizontalAlignment = HorizontalAlignment.Left;

            double distance = overflow + MarqueeEndGap;
            double scrollSeconds = Math.Clamp(distance / MarqueeScrollPixelsPerSecond, MarqueeMinScroll.TotalSeconds, MarqueeMaxScroll.TotalSeconds);

            double scrollBegin = MarqueeStartHold.TotalSeconds;
            double scrollEnd = scrollBegin + scrollSeconds;
            double holdEnd = scrollEnd + MarqueeEndHold.TotalSeconds;
            double loopEnd = holdEnd + MarqueeReturnDuration.TotalSeconds;

            var timeline = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(loopEnd),
                RepeatBehavior = RepeatBehavior.Forever,
            };
            timeline.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            timeline.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(MarqueeStartHold)));
            timeline.KeyFrames.Add(new EasingDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(scrollEnd)))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
            timeline.KeyFrames.Add(new DiscreteDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdEnd))));
            timeline.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(loopEnd)))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });

            translate.X = 0;
            translate.BeginAnimation(TranslateTransform.XProperty, timeline);
        }

        private void AnimateCollapsedPillWidth(double targetWidth)
        {
            double fromWidth = double.IsNaN(Pill.Width) ? CollapsedWidth : Pill.Width;
            if (Math.Abs(fromWidth - targetWidth) < 0.5)
            {
                return;
            }

            DoubleAnimation widthAnim = new(fromWidth, targetWidth, CollapsedWidthAnimDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Pill.BeginAnimation(WidthProperty, widthAnim);
        }

        // =====================================================================
        //  Accent colour
        // =====================================================================

        private void ApplyAccent(Color accent, bool animate)
        {
            _ = animate;
            _accentColor = accent;

            SolidColorBrush seekBrush = CreateFrozenBrush(accent);
            SeekBar.AccentBrush = seekBrush;

            ApplyEqualizerColors();
            UpdateShuffleRepeatVisuals();
        }

        private void ApplyEqualizerColors()
        {
            MiniWave.AccentBrush = CreateFrozenBrush(_accentColor);
            MiniWave.Opacity = _track?.IsPlaying == true ? 0.98 : 0.72;
        }

        // =====================================================================
        //  Expand / collapse (pill only — the OS window never moves)
        // =====================================================================

        private double MeasureCollapsedTextWidth(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            FontFamily fontFamily = CollapsedTextA?.FontFamily ?? FontFamily;
            Typeface typeface = new(fontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (pixelsPerDip <= 0)
            {
                pixelsPerDip = 1.0;
            }

            // Match TextOptions.TextFormattingMode="Display" on the window so measured
            // widths equal the rendered (layout-rounded) widths.
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                11.5,
                WhiteBrush,
                null,
                TextFormattingMode.Display,
                pixelsPerDip);
            return formatted.Width;
        }

        private double GetTargetCollapsedWidth()
        {
            return GetTargetCollapsedWidth(ComputeCollapsedText());
        }

        private double GetTargetCollapsedWidth(string text)
        {
            double textWidth = MeasureCollapsedTextWidth(text);
            double extra = (_track?.SessionCount ?? 0) > 1 ? MultiSessionWidthBonus : 0.0;
            return Math.Clamp(Math.Ceiling(textWidth + CollapsedTextSafetyMargin) + BaseCollapsedWidth + extra, CollapsedMinWidth, CollapsedMaxWidth);
        }

        /// <summary>
        /// How far (in DIPs) the text would still be clipped inside the widest collapsed pill.
        /// Positive only when the lyric does not fit at <see cref="CollapsedMaxWidth"/>.
        /// </summary>
        private double GetCollapsedTextOverflow(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            double textWidth = Math.Ceiling(MeasureCollapsedTextWidth(text) + CollapsedTextSafetyMargin);
            double extra = (_track?.SessionCount ?? 0) > 1 ? MultiSessionWidthBonus : 0.0;
            double unclampedPillWidth = Math.Max(CollapsedMinWidth, textWidth + BaseCollapsedWidth + extra);
            if (unclampedPillWidth <= CollapsedMaxWidth)
            {
                return 0;
            }

            // Width available to the text column inside the widest pill (680px pill minus the
            // fixed horizontal chrome): CollapsedLayer Margin="6,0,9,0" (15), art frame 18 + 7
            // margin (25), text column Margin="0,0,7,0" (7), mini equalizer 30, pill border 1+1
            // = 80, which is exactly BaseCollapsedWidth.
            double widestTextBoxWidth = CollapsedMaxWidth - BaseCollapsedWidth - extra;
            return textWidth - widestTextBoxWidth;
        }

        // =====================================================================
        //  Multi-media session switcher (One UI Now Bar pills + collapsed dots)
        // =====================================================================

        private static readonly SolidColorBrush ActiveSessionDotBrush = CreateFrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush InactiveSessionDotBrush = CreateFrozenBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush InactiveCollapsedDotBrush = CreateFrozenBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));

        private void UpdateSessionSwitcher(TrackInfo? track)
        {
            int count = track?.SessionCount ?? 0;
            int activeIndex = track?.ActiveSessionIndex ?? 0;

            if (count > 1)
            {
                SessionSwitcherBar.Visibility = Visibility.Visible;
            }
            else
            {
                SessionSwitcherBar.Visibility = Visibility.Collapsed;
            }

            if (count == _renderedSessionCount && activeIndex == _renderedSessionIndex)
            {
                return;
            }

            _renderedSessionCount = count;
            _renderedSessionIndex = activeIndex;

            SessionDotsHost.Children.Clear();
            if (count <= 1)
            {
                return;
            }

            for (int i = 0; i < count; i++)
            {
                bool isActive = i == activeIndex;
                Border dot = new()
                {
                    Width = isActive ? 12 : 4,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = isActive ? ActiveSessionDotBrush : InactiveSessionDotBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, i == count - 1 ? 0 : 4, 0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Tag = i,
                };
                dot.MouseLeftButtonUp += OnSessionDotClick;
                SessionDotsHost.Children.Add(dot);
            }
        }

        private void UpdateCollapsedSessionDots(TrackInfo? track)
        {
            int count = track?.SessionCount ?? 0;
            int activeIndex = track?.ActiveSessionIndex ?? 0;

            CollapsedSessionDots.Children.Clear();
            if (count <= 1)
            {
                CollapsedSessionDots.Visibility = Visibility.Collapsed;
                return;
            }

            CollapsedSessionDots.Visibility = Visibility.Visible;

            int shown = Math.Min(count, 3);
            // Keep the active dot within the visible window when there are more than 3 sessions.
            int start = 0;
            if (count > shown)
            {
                start = Math.Clamp(activeIndex - (shown / 2), 0, count - shown);
            }

            for (int i = 0; i < shown; i++)
            {
                int index = start + i;
                bool isActive = index == activeIndex;
                CollapsedSessionDots.Children.Add(new Border
                {
                    Width = 3,
                    Height = 3,
                    CornerRadius = new CornerRadius(1.5),
                    Background = isActive ? ActiveSessionDotBrush : InactiveCollapsedDotBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, i == 0 ? 0 : 1.5, 0, 0),
                });
            }
        }

        private void OnPrevSessionClick(object sender, RoutedEventArgs e)
        {
            RequestSessionSwitch(-1);
            e.Handled = true;
        }

        private void OnNextSessionClick(object sender, RoutedEventArgs e)
        {
            RequestSessionSwitch(+1);
            e.Handled = true;
        }

        private void OnSessionDotClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isDisposed || sender is not FrameworkElement element || element.Tag is not int index)
            {
                return;
            }

            int count = _track?.SessionCount ?? 0;
            if (count <= 1 || index < 0 || index >= count)
            {
                return;
            }

            int current = _track?.ActiveSessionIndex ?? 0;
            if (index == current)
            {
                e.Handled = true;
                return;
            }

            _pendingSwitchDirection = index > current ? +1 : -1;
            if (_mediaService.SelectSessionByIndex(index))
            {
                e.Handled = true;
            }
            else
            {
                _pendingSwitchDirection = 0;
            }
        }

        private void OnPillPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (_isDisposed || (_track?.SessionCount ?? 0) <= 1 || e.Delta == 0)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (_lastSessionWheelTick != long.MinValue && now - _lastSessionWheelTick < SessionWheelDebounceMs)
            {
                e.Handled = true;
                return;
            }

            int direction = e.Delta < 0 ? +1 : -1;
            _pendingSwitchDirection = direction;
            if (_mediaService.SwitchSession(direction))
            {
                _lastSessionWheelTick = now;
            }
            else
            {
                _pendingSwitchDirection = 0;
            }

            e.Handled = true;
        }

        private void RequestSessionSwitch(int delta)
        {
            if (_isDisposed || delta == 0 || (_track?.SessionCount ?? 0) <= 1)
            {
                return;
            }

            _pendingSwitchDirection = delta;
            if (!_mediaService.SwitchSession(delta))
            {
                _pendingSwitchDirection = 0;
            }
        }

        private void PlaySessionSwitchAnimation(int direction)
        {
            if (_isDisposed)
            {
                return;
            }

            // Exaggerated slide for the two-session case so the wrap-around reads clearly.
            double factor = (_track?.SessionCount ?? 0) == 2 ? 1.6 : 1.0;
            double dir = direction < 0 ? -1.0 : 1.0;

            // ---- Expanded card: slide/scale/fade rows 1-4 underneath the anchored header ----
            CubicEase slideEase = new() { EasingMode = EasingMode.EaseOut };
            CubicEase scaleEase = new() { EasingMode = EasingMode.EaseOut };
            QuadraticEase fadeEase = new() { EasingMode = EasingMode.EaseOut };

            ExpandedSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ExpandedSwitchTranslate.X = dir * ExpandedSwitchSlideDistance * factor;
            ExpandedSwitchTranslate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(dir * ExpandedSwitchSlideDistance * factor, 0.0, SessionSwitchSlideDuration)
                {
                    EasingFunction = slideEase,
                });

            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ExpandedSwitchScale.ScaleX = 0.96;
            ExpandedSwitchScale.ScaleY = 0.96;
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.96, 1.0, SessionSwitchScaleDuration) { EasingFunction = scaleEase });
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.96, 1.0, SessionSwitchScaleDuration) { EasingFunction = scaleEase });

            ExpandedSwitchContainer.BeginAnimation(OpacityProperty, null);
            ExpandedSwitchContainer.Opacity = 0.18;
            ExpandedSwitchContainer.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.18, 1.0, SessionSwitchFadeDuration) { EasingFunction = fadeEase });

            // Blurred backdrop pulse so artwork transitions smoothly between sources.
            CardBackdropArt.BeginAnimation(OpacityProperty, null);
            CardBackdropArt.Opacity = 0.25;
            CardBackdropArt.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.25, 0.82, SessionSwitchBackdropDuration) { EasingFunction = fadeEase });

            // Header source label pulse (kept outside the slide transform so the header stays anchored).
            SourceAppLabel.BeginAnimation(OpacityProperty, null);
            SourceAppLabel.Opacity = 0.35;
            SourceAppLabel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.35, 1.0, SessionSwitchLabelDuration) { EasingFunction = fadeEase });

            // ---- Collapsed pill: vertical slide + fade ----
            if (!_isExpanded)
            {
                CubicEase collapseSlideEase = new() { EasingMode = EasingMode.EaseOut };
                QuadraticEase collapseFadeEase = new() { EasingMode = EasingMode.EaseOut };

                CollapsedSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                CollapsedSwitchTranslate.Y = dir * CollapsedSwitchSlideDistance * factor;
                CollapsedSwitchTranslate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(dir * CollapsedSwitchSlideDistance * factor, 0.0, CollapsedSwitchSlideDuration)
                    {
                        EasingFunction = collapseSlideEase,
                    });

                CollapsedLayer.BeginAnimation(OpacityProperty, null);
                CollapsedLayer.Opacity = 0.25;
                CollapsedLayer.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.25, 1.0, CollapsedSwitchFadeDuration) { EasingFunction = collapseFadeEase });
            }
        }

        private double GetTargetExpandedHeight()
        {
            return IsSpotifyTrack(_track) && _lyrics.HasSyncedLyrics && _lyricsEnabledForView
                ? ExpandedHeight
                : ExpandedHeightCompact;
        }

        private void OnPillMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _pointerInsidePill = true;
            CancelCollapseTimer();

            if (_isExpanded)
            {
                return;
            }

            DispatcherTimer timer = EnsureExpandTimer();
            timer.Interval = TimeSpan.FromMilliseconds(ExpandDelayMs);
            timer.Start();
        }

        private void OnPillMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _pointerInsidePill = false;
            CancelExpandTimer();

            if (_isSeeking || SeekBar.IsDragging)
            {
                return;
            }

            if (_isExpanded || (_isDockedHidden && _isPeeking))
            {
                DispatcherTimer timer = EnsureCollapseTimer();
                timer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMs);
                timer.Start();
            }
        }

        private void OnPillMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isDockedHidden && _isPeeking)
            {
                // Clicking while in top-edge peek mode pins the notch permanently on screen.
                PinNotch();
            }

            if (!_isExpanded)
            {
                CancelExpandTimer();
                ExpandPill();
                e.Handled = true;
            }
        }

        private DispatcherTimer EnsureExpandTimer()
        {
            if (_expandTimer is null)
            {
                _expandTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
                _expandTimer.Tick += OnExpandTimerTick;
            }

            return _expandTimer;
        }

        private void CancelExpandTimer()
        {
            _expandTimer?.Stop();
        }

        private void OnExpandTimerTick(object? sender, EventArgs e)
        {
            _expandTimer?.Stop();
            if (_pointerInsidePill && !_isExpanded)
            {
                ExpandPill();
            }
        }

        private DispatcherTimer EnsureCollapseTimer()
        {
            if (_collapseTimer is null)
            {
                _collapseTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
                _collapseTimer.Tick += OnCollapseTimerTick;
            }

            return _collapseTimer;
        }

        private void CancelCollapseTimer()
        {
            _collapseTimer?.Stop();
        }

        private void OnCollapseTimerTick(object? sender, EventArgs e)
        {
            _collapseTimer?.Stop();

            if (_pointerInsidePill || _pointerOnTopEdge || _isSeeking || SeekBar.IsDragging)
            {
                return;
            }

            if (_isExpanded)
            {
                CollapsePill();
            }

            if (_isDockedHidden && _isPeeking)
            {
                HideToTopEdge();
            }
            else
            {
                EvaluateAutoHideWhenPaused();
            }
        }

        private void ExpandPill()
        {
            if (_isExpanded || _isDisposed)
            {
                return;
            }

            // Ensure lyrics visibility is decided before _isExpanded flips so we don't double-animate height.
            UpdateLyricsVisibility();

            _isExpanded = true;
            StopCollapsedMarquee(CollapsedTextSlotA);
            StopCollapsedMarquee(CollapsedTextSlotB);
            UpdateSeekBarPlayingState();
            ApplyEqualizerVisual(false); // Stop mini wave while expanded

            UpdateClipRegions();
            ApplyExpandedChrome();

            // Ensure lyrics are current the moment the expanded content becomes visible.
            UpdateLyricLines(force: true);

            AnimatePill(
                ExpandedWidth,
                GetTargetExpandedHeight(),
                ExpandedCorner,
                ExpandDuration,
                enteringCollapsed: false);

            Fade(ExpandedLayer, 0.0, 1.0, TimeSpan.FromMilliseconds(180));
            Fade(CollapsedLayer, 1.0, 0.0, TimeSpan.FromMilliseconds(120), () =>
            {
                if (_isExpanded)
                {
                    CollapsedLayer.Visibility = Visibility.Collapsed;
                    CollapsedLayer.Opacity = 0;
                }
            });
        }

        private void CollapsePill()
        {
            if (!_isExpanded || _isDisposed)
            {
                return;
            }

            _isExpanded = false;
            _pendingSwitchDirection = 0;
            UpdateSeekBarPlayingState();
            ApplyEqualizerVisual(_track?.IsPlaying == true); // Resume mini wave when collapsed

            CollapsedLayer.Visibility = Visibility.Visible;
            CollapsedArtFrame.Visibility = Visibility.Visible;
            CollapsedArtFrame.Opacity = 1;

            // Resume the marquee only for the slot that is actually showing the current lyric.
            ResumeCollapsedMarquee();

            Fade(CollapsedLayer, 0.0, 1.0, TimeSpan.FromMilliseconds(180));
            Fade(ExpandedLayer, 1.0, 0.0, TimeSpan.FromMilliseconds(140), () =>
            {
                if (!_isExpanded)
                {
                    ExpandedLayer.Visibility = Visibility.Collapsed;
                    ExpandedLayer.Opacity = 0;
                    ApplyCollapsedChrome();
                }
            });
            // Snap any lingering session-switch transforms to their resting state while the
            // collapsed layer fades back in, so the pill never looks tilted.
            CollapsedSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            CollapsedSwitchTranslate.Y = 0;
            ExpandedSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ExpandedSwitchTranslate.X = 0;
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ExpandedSwitchScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ExpandedSwitchScale.ScaleX = 1;
            ExpandedSwitchScale.ScaleY = 1;
            ExpandedSwitchContainer.BeginAnimation(OpacityProperty, null);
            ExpandedSwitchContainer.Opacity = 1;

            AnimatePill(
                GetTargetCollapsedWidth(),
                CollapsedHeight,
                CollapsedCorner,
                CollapseDuration,
                enteringCollapsed: true);
        }

        private void ApplyExpandedChrome()
        {
            UpdateClipRegions();

            ExpandedLayer.Visibility = Visibility.Visible;
            ExpandedLayer.IsHitTestVisible = true;

            ArtFrameTransform(expanded: true);
            CollapsedArtFrame.Opacity = 0;
            CollapsedArtFrame.Visibility = Visibility.Collapsed;

            UpdateCoreExpandedVisuals();
        }

        private void ApplyCollapsedChrome()
        {
            UpdateClipRegions();

            ArtFrameTransform(expanded: false);
            CollapsedArtFrame.Visibility = Visibility.Visible;
            CollapsedArtFrame.Opacity = 1;

            // Hide the collapsed label/equalizer while the 428px content is clipped to 310.
            CollapsedArtFrame.IsHitTestVisible = true;
            ExpandedLayer.IsHitTestVisible = false;
        }

        private void UpdateCoreExpandedVisuals()
        {
            UpdateClipRegions();

            // Restore the collapsed row visibility (it stays in the visual tree, just hidden in expanded state).
            CollapsedLayer.Visibility = CollapsedLayer.Visibility; // no-op; visibility driven by the fade helpers
        }

        private void ArtFrameTransform(bool expanded)
        {
            // The album art is the same 24x24 element in collapsed mode; the 56x56 art lives
            // inside ExpandedLayer. Nothing to interpolate here beyond the art placeholder.
            if (expanded)
            {
                CollapsedArtFrame.Visibility = Visibility.Collapsed;
            }
        }

        private void AnimatePill(double toWidth, double toHeight, double toCorner, TimeSpan duration, bool enteringCollapsed)
        {
            double fromWidth = double.IsNaN(Pill.Width) ? CollapsedWidth : Pill.Width;
            double fromHeight = double.IsNaN(Pill.Height) ? CollapsedHeight : Pill.Height;
            double fromCorner = Pill.CornerRadius.TopLeft;

            CubicEase zoomEase = new() { EasingMode = EasingMode.EaseOut };
            CubicEase smoothEase = new() { EasingMode = EasingMode.EaseInOut };

            DoubleAnimation widthAnim = new(fromWidth, toWidth, duration)
            {
                EasingFunction = smoothEase,
            };
            DoubleAnimation heightAnim = new(fromHeight, toHeight, duration)
            {
                EasingFunction = smoothEase,
            };

            Pill.BeginAnimation(WidthProperty, widthAnim);
            Pill.BeginAnimation(HeightProperty, heightAnim);

            // CornerRadius is animated directly on the rectangle instead of interpolating via a converter.
            AnimateCornerRadius(fromCorner, toCorner, duration, smoothEase);
        }

        private void AnimatePillHeight(double toHeight, TimeSpan duration)
        {
            double fromHeight = double.IsNaN(Pill.Height) ? GetTargetExpandedHeight() : Pill.Height;
            if (Math.Abs(fromHeight - toHeight) < 0.5)
            {
                return;
            }

            DoubleAnimation heightAnim = new(fromHeight, toHeight, duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            };
            Pill.BeginAnimation(HeightProperty, heightAnim);
        }

        private void OnBackdropSizeChanged(object sender, SizeChangedEventArgs e)
        {
            double radius = Math.Max(0, Pill.CornerRadius.TopLeft - 1);
            BackdropClip.RadiusX = radius;
            BackdropClip.RadiusY = radius;
            BackdropClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        }

        private void AnimateCornerRadius(double from, double to, TimeSpan duration, IEasingFunction easing)
        {
            // A tiny custom animation-less approach: corner radius is derived from the
            // animated Height at the end of the animation for crispness, and during the
            // animation we interpolate with the same timing curve via DispatcherTimer-free
            // WPF animations on the rounded Borders (Sheen uses a separate radius below).
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                {
                    return;
                }

                CornerRadius targetPill = new(to);
                // Pill.CornerRadius is not a DependencyProperty that accepts animations on all
                // frameworks, so it is set instantly while Width/Height ease smoothly.
                Pill.CornerRadius = targetPill;

                double innerRadius = Math.Max(0, to - 1);
                BackdropClip.RadiusX = innerRadius;
                BackdropClip.RadiusY = innerRadius;
            }));
        }

        private void Fade(UIElement element, double from, double to, TimeSpan duration, Action? completed = null)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = from;

            DoubleAnimation animation = new(from, to, duration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };

            if (completed is not null)
            {
                animation.Completed += (_, _) => completed();
            }

            element.BeginAnimation(OpacityProperty, animation);
        }

        // =====================================================================
        //  Clipping: the 428px content frame is clipped by Pill (CornerRadius),
        //  never by the fixed canvas, so nothing is cut off mid-animation.
        // =====================================================================

        private void UpdateClipRegions()
        {
            try
            {
                CollapsedArtClip.RadiusX = 5;
                CollapsedArtClip.RadiusY = 5;
                CollapsedArtClip.Rect = new Rect(0, 0, CollapsedArtFrame.Width, CollapsedArtFrame.Height);

                ExpandedArtClip.RadiusX = 5;
                ExpandedArtClip.RadiusY = 5;
                ExpandedArtClip.Rect = new Rect(0, 0, ExpandedArtFrame.Width, ExpandedArtFrame.Height);
            }
            catch
            {
                // Optional: clip geometry may not exist yet before the first layout pass.
            }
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
        }

        private void OnPlaybackTick(object? sender, EventArgs e)
        {
            TrackInfo? track = _track;
            if (_isDisposed || track is null || !track.IsPlaying)
            {
                UpdatePlaybackTimer();
                return;
            }

            if (_settings.AutoHideWhenPaused && IsVisible)
            {
                // Nothing to do while playing.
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
            return $"{totalSeconds / 60}:{totalSeconds % 60:00}";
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

            if (_isExpanded && !_pointerInsidePill && !SeekBar.IsDragging)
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
            if (_isDisposed || _transportBusy || _track is null)
            {
                return;
            }

            _track.IsShuffleActive = !_track.IsShuffleActive;
            UpdateShuffleRepeatVisuals();
            _ = RunTransportAsync(async () => { _ = await _mediaService.ToggleShuffleAsync(); }, 2);
        }

        private void OnRepeatClick(object sender, RoutedEventArgs e)
        {
            if (_isDisposed || _transportBusy || _track is null)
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

            bool shuffleOn = track?.IsShuffleActive == true;
            ShuffleButton.Foreground = shuffleOn ? accentBrush : inactiveBrush;
            ShuffleDot.Fill = accentBrush;
            ShuffleDot.Visibility = shuffleOn ? Visibility.Visible : Visibility.Hidden;

            RepeatMode repeat = track?.RepeatMode ?? RepeatMode.None;
            bool repeatOn = repeat != RepeatMode.None;
            RepeatButton.Foreground = repeatOn ? accentBrush : inactiveBrush;
            RepeatGlyph.Text = repeat == RepeatMode.Track ? "\uE8ED" : "\uE8EE";
            RepeatDot.Fill = accentBrush;
            RepeatDot.Visibility = repeatOn ? Visibility.Visible : Visibility.Hidden;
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

            if (Dispatcher.CheckAccess())
            {
                ApplyPerformanceTargets();
            }
            else if (!Dispatcher.HasShutdownStarted)
            {
                try
                {
                    _ = Dispatcher.BeginInvoke(new Action(ApplyPerformanceTargets));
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

        private static Color Blend(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            return Color.FromRgb(
                (byte)(a.R + (b.R - a.R) * t),
                (byte)(a.G + (b.G - a.G) * t),
                (byte)(a.B + (b.B - a.B) * t));
        }
    }
}
