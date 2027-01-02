using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland;

public partial class MainWindow
{
    // =====================================================================
    //  Expand / collapse (pill only — the OS window never moves)
    // =====================================================================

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
            GetExpandedHeightTarget(),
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

        CollapsedArtFrame.Opacity = 0;
        CollapsedArtFrame.Visibility = Visibility.Collapsed;
    }

    private void ApplyCollapsedChrome()
    {
        UpdateClipRegions();

        CollapsedArtFrame.Visibility = Visibility.Visible;
        CollapsedArtFrame.Opacity = 1;

        // Hide the collapsed label/equalizer while the 428px content is clipped to 310.
        CollapsedArtFrame.IsHitTestVisible = true;
        ExpandedLayer.IsHitTestVisible = false;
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
        double fromHeight = double.IsNaN(Pill.Height) ? GetExpandedHeightTarget() : Pill.Height;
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

            ExpandedArtClip.RadiusX = 8;
            ExpandedArtClip.RadiusY = 8;
            ExpandedArtClip.Rect = new Rect(0, 0, ExpandedArtFrame.Width, ExpandedArtFrame.Height);
        }
        catch
        {
            // Optional: clip geometry may not exist yet before the first layout pass.
        }
    }

    // =====================================================================
    //  Pill hover + expand/collapse timers
    // =====================================================================

    private void OnPillMouseEnter(object sender, MouseEventArgs e)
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

    private void OnPinExpandedToggleClick(object sender, RoutedEventArgs e)
    {
        _isExpandedPinned = PinExpandedToggle.IsChecked == true;
        _settings.PinExpanded = _isExpandedPinned;
        _settingsService.Save(_settings);
        UpdatePinToggleVisual();

        if (_isExpandedPinned)
        {
            CancelCollapseTimer();
            if (_isDockedHidden && _isPeeking)
            {
                PinNotch();
            }
            if (!_isExpanded)
            {
                ExpandPill();
            }
        }
        else
        {
            CancelExpandTimer();
            CancelCollapseTimer();
            if (_isExpanded)
            {
                CollapsePill();
            }
        }

        e.Handled = true;
    }

    private void UpdatePinToggleVisual()
    {
        if (PinExpandedToggle is null)
        {
            return;
        }

        PinExpandedToggle.IsChecked = _isExpandedPinned;
        PinExpandedToggle.Foreground = _isExpandedPinned
            ? CreateFrozenBrush(_accentColor)
            : CreateFrozenBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
        PinExpandedToggle.ToolTip = _isExpandedPinned
            ? Strings.TooltipUnpinExpanded
            : Strings.TooltipPinExpanded;
    }

    private void OnPillMouseLeave(object sender, MouseEventArgs e)
    {
        _pointerInsidePill = false;
        CancelExpandTimer();

        if (_isSeeking || SeekBar.IsDragging)
        {
            return;
        }

        if ((_isExpanded && !_isExpandedPinned)
            || (_isDockedHidden && _isPeeking)
            || (!_isExpandedPinned && _settings.AutoHideWhenPaused && _track?.IsPlaying != true))
        {
            DispatcherTimer timer = EnsureCollapseTimer();
            timer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMs);
            timer.Start();
        }
    }

    private void OnPillMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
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

        if (_isExpanded && !_isExpandedPinned)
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
}
