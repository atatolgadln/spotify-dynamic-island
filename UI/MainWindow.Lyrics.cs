using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland;

public partial class MainWindow
{
    // =====================================================================
    //  Lyrics visibility + CurrentLyricA/B swap + collapsed label
    // =====================================================================

    private const double UpcomingLyricOpacity = 0.5;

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
        ApplySingleLyricCrossfade(force: true, string.Empty, 1.0);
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
            result = await _lyricsService.GetLyricsAsync(artist, title, album, duration, cts.Token, _settings.UseNetEaseFallback);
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
            // A newer request owns the loading state for the current track; don't touch it.
            if (!ReferenceEquals(_lyricsCts, cts))
            {
                return;
            }

            // This request is current: loading for the current track is concluding.
            _lyricsLoading = false;

            if (cts.IsCancellationRequested || _isDisposed)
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
        LyricsToggle.ToolTip = _lyricsEnabledForView ? Strings.TooltipHideLyrics : Strings.TooltipShowLyrics;

        if (_isExpanded)
        {
            AnimatePillHeight(GetExpandedHeightTarget(), ExpandDuration);
        }
    }

    /// <summary>
    /// Target expanded-card height. While lyrics are loading for the current track, keep the
    /// card at full height so it never shrinks to the no-lyrics size prematurely (and get stuck
    /// there when the lyrics finish loading).
    /// </summary>
    private double GetExpandedHeightTarget()
    {
        return _lyricsLoading ? ExpandedHeight : GetTargetExpandedHeight();
    }

    private void OnLyricsToggleClick(object sender, RoutedEventArgs e)
    {
        _lyricsEnabledForView = LyricsToggle.IsChecked != false;
        _settings.ShowLyricsInExpanded = _lyricsEnabledForView;
        _settingsService.Save(_settings);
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

        bool isUpcomingIntro = index < 0 && !string.IsNullOrWhiteSpace(next);
        string displayText = isUpcomingIntro ? next : current;
        double targetOpacity = isUpcomingIntro ? UpcomingLyricOpacity : 1.0;
        ApplySingleLyricCrossfade(force, displayText, targetOpacity);
    }

    private void ApplySingleLyricCrossfade(bool force, string current, double targetOpacity = 1.0)
    {
        TextBlock active = _lyricSlotShowsA ? CurrentLyricA : CurrentLyricB;
        if (!force && string.Equals(active.Text, current, StringComparison.Ordinal))
        {
            if (Math.Abs(_renderedLyricOpacity - targetOpacity) < 0.001)
            {
                return;
            }

            _renderedLyricOpacity = targetOpacity;
            double fromOpacity = active.Opacity;
            active.BeginAnimation(OpacityProperty, null);
            DoubleAnimation opacityAnim = new(fromOpacity, targetOpacity, LyricFadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            active.BeginAnimation(OpacityProperty, opacityAnim);
            return;
        }

        _renderedLyricOpacity = targetOpacity;

        if (force)
        {
            CurrentLyricA.BeginAnimation(OpacityProperty, null);
            CurrentLyricB.BeginAnimation(OpacityProperty, null);
            CurrentLyricA.Text = current;
            CurrentLyricA.Opacity = string.IsNullOrEmpty(current) ? 0 : targetOpacity;
            CurrentLyricB.Text = string.Empty;
            CurrentLyricB.Opacity = 0;
            _lyricSlotShowsA = true;
            return;
        }

        TextBlock outgoing = active;
        TextBlock incoming = _lyricSlotShowsA ? CurrentLyricB : CurrentLyricA;
        _lyricSlotShowsA = !_lyricSlotShowsA;

        double outgoingOpacity = outgoing.Opacity;
        outgoing.BeginAnimation(OpacityProperty, null);
        incoming.BeginAnimation(OpacityProperty, null);
        incoming.Text = current;
        incoming.Opacity = 0;

        if (string.IsNullOrEmpty(outgoing.Text) || outgoingOpacity < 0.01)
        {
            outgoing.Opacity = 0;
        }
        else
        {
            DoubleAnimation fadeOut = new(outgoingOpacity, 0.0, LyricFadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            outgoing.BeginAnimation(OpacityProperty, fadeOut);
        }

        if (string.IsNullOrEmpty(current))
        {
            incoming.Opacity = 0;
        }
        else
        {
            DoubleAnimation fadeIn = new(0.0, targetOpacity, LyricFadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            incoming.BeginAnimation(OpacityProperty, fadeIn);
        }
    }

    // =====================================================================
    //  Collapsed label (crossfading lyric / "Title — Artist" / idle text)
    // =====================================================================

    private string ComputeCollapsedText() => ComputeCollapsedLabel().Text;

    private (string Text, double Opacity) ComputeCollapsedLabel()
    {
        if (_track is null)
        {
            return (GetIdleText(), 1.0);
        }

        if (IsSpotifyTrack(_track) && _lyrics.HasSyncedLyrics && _settings.ShowLyricsInCollapsed && _lyricsEnabledForView)
        {
            string current = _lyricLines.Current;
            if (!string.IsNullOrWhiteSpace(current))
            {
                return (current, 1.0);
            }
            if (!string.IsNullOrWhiteSpace(_lyricLines.Next))
            {
                return (_lyricLines.Next, UpcomingLyricOpacity);
            }
            return (_lyricLines.Prev, 1.0);
        }

        string title = _track.Title ?? string.Empty;
        string artist = _track.Artist ?? string.Empty;
        if (title.Length == 0 && artist.Length == 0)
        {
            return (_track.SourceAppName ?? GetIdleText(), 1.0);
        }

        if (title.Length == 0)
        {
            return (artist, 1.0);
        }

        return (artist.Length == 0 ? title : $"{title} — {artist}", 1.0);
    }

    private void UpdateCollapsedLabel(bool animate)
    {
        (string text, double targetOpacity) = ComputeCollapsedLabel();
        if (string.Equals(text, _lastCollapsedText, StringComparison.Ordinal) &&
            Math.Abs(targetOpacity - _lastCollapsedOpacity) < 0.001)
        {
            return;
        }

        ApplyCollapsedText(text, targetOpacity, animate);
    }

    private void ApplyCollapsedText(string text, double targetOpacity, bool animate)
    {
        StackPanel activeSlot = _collapsedSlotShowsA ? CollapsedTextSlotA : CollapsedTextSlotB;
        TextBlock activeText = _collapsedSlotShowsA ? CollapsedTextA : CollapsedTextB;

        if (string.Equals(text, _lastCollapsedText, StringComparison.Ordinal) &&
            string.Equals(activeText.Text, text, StringComparison.Ordinal))
        {
            if (Math.Abs(targetOpacity - _lastCollapsedOpacity) < 0.001)
            {
                return;
            }

            _lastCollapsedOpacity = targetOpacity;
            double fromOpacity = activeSlot.Opacity;
            activeSlot.BeginAnimation(OpacityProperty, null);

            if (!animate)
            {
                activeSlot.Opacity = targetOpacity;
                return;
            }

            DoubleAnimation opacityAnim = new(fromOpacity, targetOpacity, CollapsedTextFade)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            activeSlot.BeginAnimation(OpacityProperty, opacityAnim);
            return;
        }

        _lastCollapsedText = text;
        _lastCollapsedOpacity = targetOpacity;
        _collapsedSlotShowsA = !_collapsedSlotShowsA;

        StackPanel outgoingSlot = _collapsedSlotShowsA ? CollapsedTextSlotB : CollapsedTextSlotA;
        StackPanel incomingSlot = _collapsedSlotShowsA ? CollapsedTextSlotA : CollapsedTextSlotB;
        TextBlock outgoing = _collapsedSlotShowsA ? CollapsedTextB : CollapsedTextA;
        TextBlock incoming = _collapsedSlotShowsA ? CollapsedTextA : CollapsedTextB;

        double outgoingOpacity = outgoingSlot.Opacity;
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
            incomingSlot.Opacity = targetOpacity;

            if (!_isExpanded)
            {
                Pill.BeginAnimation(WidthProperty, null);
                Pill.Width = GetTargetCollapsedWidth(text);
            }
            return;
        }

        if (string.IsNullOrEmpty(outgoing.Text) || outgoingOpacity < 0.01)
        {
            StopCollapsedMarquee(outgoingSlot);
            outgoingSlot.Opacity = 0;
        }
        else
        {
            DoubleAnimation fadeOut = new(outgoingOpacity, 0.0, CollapsedTextFade)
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

        DoubleAnimation fadeIn = new(0.0, targetOpacity, CollapsedTextFade)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        incomingSlot.BeginAnimation(OpacityProperty, fadeIn);

        if (!_isExpanded)
        {
            AnimateCollapsedPillWidth(GetTargetCollapsedWidth(text));
        }
    }

    private void StopCollapsedMarquee(StackPanel slot)
    {
        if (slot.RenderTransform is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = 0;
        }

        slot.HorizontalAlignment = HorizontalAlignment.Center;
    }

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

    private double GetTargetExpandedHeight()
    {
        return IsSpotifyTrack(_track) && _lyrics.HasSyncedLyrics && _lyricsEnabledForView
            ? ExpandedHeight
            : ExpandedHeightCompact;
    }
}
