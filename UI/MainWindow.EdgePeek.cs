using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SpotifyDynamicIsland;

public partial class MainWindow
{
    // =====================================================================
    //  Top-edge peek / pin / auto-hide
    // =====================================================================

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

        if (_isExpandedPinned && !_isExpanded)
        {
            ExpandPill();
        }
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

        if (_isExpandedPinned && !_isExpanded)
        {
            ExpandPill();
        }
    }

    private void AnimatePillDock(bool show)
    {
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(180);
        double targetOpacity = show ? Math.Clamp(_pillOpacity, 0.70, 1.0) : 0.0;

        PillSlideTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(show ? 0.0 : -56.0, dur) { EasingFunction = ease });
        Pill.BeginAnimation(OpacityProperty,
            new DoubleAnimation(Pill.Opacity, targetOpacity, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        Pill.Opacity = targetOpacity;
    }

    private void OnTopEdgeMouseEnter(object sender, MouseEventArgs e)
    {
        _pointerOnTopEdge = true;
        CancelCollapseTimer();
        if (_isDockedHidden && !_isPeeking)
        {
            EnterPeekMode();
        }
    }

    private void OnTopEdgeMouseLeave(object sender, MouseEventArgs e)
    {
        _pointerOnTopEdge = false;
        if (_isDockedHidden && _isPeeking && !_pointerInsidePill && !_isSeeking && !SeekBar.IsDragging)
        {
            DispatcherTimer timer = EnsureCollapseTimer();
            timer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMs);
            timer.Start();
        }
    }

    private void EvaluateAutoHideWhenPaused()
    {
        if (_isDisposed)
        {
            return;
        }

        // A pinned expanded card is never auto-hidden or collapsed.
        if (_isExpandedPinned)
        {
            if (_autoHiddenByPause && _isDockedHidden)
            {
                PinNotch();
            }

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
}
