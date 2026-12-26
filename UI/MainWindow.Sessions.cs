using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland;

public partial class MainWindow
{
    private static readonly SolidColorBrush ActiveSessionDotBrush = CreateFrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush InactiveSessionDotBrush = CreateFrozenBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush InactiveCollapsedDotBrush = CreateFrozenBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));

    // =====================================================================
    //  Multi-media session switcher (One UI Now Bar pills + collapsed dots)
    // =====================================================================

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
                Cursor = Cursors.Hand,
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

    private void OnSessionDotClick(object sender, MouseButtonEventArgs e)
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

    private void OnPillPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isDisposed || e.Delta == 0)
        {
            return;
        }

        // Ctrl + mouse wheel adjusts the active media app's per-session volume in 5% steps.
        // Plain wheel (no Ctrl) keeps switching media sessions as before.
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (_track is null)
            {
                return;
            }

            int direction = e.Delta > 0 ? +5 : -5;
            bool adjusted = _volumeService.AdjustVolume(_track.SourceAppName, direction);
            e.Handled = adjusted;
            return;
        }

        if ((_track?.SessionCount ?? 0) <= 1)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_lastSessionWheelTick != long.MinValue && now - _lastSessionWheelTick < SessionWheelDebounceMs)
        {
            e.Handled = true;
            return;
        }

        int switchDirection = e.Delta < 0 ? +1 : -1;
        _pendingSwitchDirection = switchDirection;
        if (_mediaService.SwitchSession(switchDirection))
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
}
