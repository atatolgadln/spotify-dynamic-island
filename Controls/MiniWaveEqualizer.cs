using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Controls;

/// <summary>
/// Compact audio-reactive luminous aurora wave equalizer for the collapsed pill.
/// Matches the exact 3-layer HSL luminous aurora wave visual design of WavySeekBar:
/// deep/warm(+22)/highlight(+8) vertical gradient layers under a smooth arch + SmoothStep
/// envelope pinched at both ends, 3 layered aurora swells drifting at different speeds/phases,
/// a solid vivid played pill along the bottom baseline drawn over the wave foot, NO hard crest
/// stroke pen, a dynamically re-timed DispatcherTimer (30/60/120 FPS via TargetFps, with
/// frame-rate independent phase and smoothing), and a smooth energy collapse to a flat pill on pause.
/// Designed for ~24x14 DIPs with 1-2 smooth aurora hills.
/// </summary>
public sealed class MiniWaveEqualizer : FrameworkElement
{
    // Scaled constants for a ~30x16 DIP strip.
    private const double TrackHeight = 2.2;
    private const double TrackRadius = TrackHeight * 0.5;
    private const double MaxWaveHeight = 15.0;
    private const double WaveSampleStep = 1.0;
    private const int HistorySize = 32;

    private static readonly Brush DefaultAccentBrush = AuroraWaveEngine.CreateFrozenBrush(255, 0x1D, 0xB9, 0x54);
    private static readonly Color DefaultAccentColor = Color.FromRgb(0x1D, 0xB9, 0x54);

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(MiniWaveEqualizer),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(MiniWaveEqualizer),
        new FrameworkPropertyMetadata(
            DefaultAccentBrush,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnAccentBrushChanged));

    public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        nameof(Palette),
        typeof(AuroraPalette),
        typeof(MiniWaveEqualizer),
        new FrameworkPropertyMetadata(
            AuroraPalette.Default,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnPaletteChanged));

    /// <summary>
    /// Target animation frame rate. Set by <see cref="Services.PerformanceService"/> based on
    /// power source and GPU capability. Defaults to 60 FPS.
    /// </summary>
    public static readonly DependencyProperty TargetFpsProperty = DependencyProperty.Register(
        nameof(TargetFps),
        typeof(int),
        typeof(MiniWaveEqualizer),
        new FrameworkPropertyMetadata(
            AuroraWaveEngine.DefaultFps,
            FrameworkPropertyMetadataOptions.None,
            OnTargetFpsChanged,
            CoerceTargetFps));

    private readonly DispatcherTimer _timer;
    private readonly AuroraWaveEngine _waveEngine = new(
        historySize: HistorySize,
        waveSampleStep: WaveSampleStep,
        archExponent: 0.90,
        historyBase: 0.62,
        historyWeight: 0.38);


    // Aurora palette / brushes derived from AccentBrush
    private Brush _waveLayer1Brush;
    private Brush _waveLayer2Brush;
    private Brush _waveLayer3Brush;
    private Brush _playedBaseBrush;

    public MiniWaveEqualizer()
    {
        SnapsToDevicePixels = false;
        Width = 30;
        Height = 16;

        (_waveLayer1Brush, _waveLayer2Brush, _waveLayer3Brush, _playedBaseBrush) =
            AuroraPalette.Default.CreateWaveBrushes();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = AuroraWaveEngine.FpsToInterval(AuroraWaveEngine.DefaultFps)
        };
        _timer.Tick += OnTimerTick;

        IsVisibleChanged += OnIsVisibleChanged;
        Unloaded += OnUnloaded;
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    /// <summary>
    /// Target animation frame rate (clamped 12..240, default 60).
    /// Changing it re-times the DispatcherTimer without resetting animation phase.
    /// </summary>
    public int TargetFps
    {
        get => (int)GetValue(TargetFpsProperty);
        set => SetValue(TargetFpsProperty, value);
    }

    private static object CoerceTargetFps(DependencyObject d, object baseValue)
    {
        return AuroraWaveEngine.CoerceFps((int)baseValue);
    }

    private static void OnTargetFpsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var eq = (MiniWaveEqualizer)d;
        eq._timer.Interval = AuroraWaveEngine.FpsToInterval((int)e.NewValue);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public AuroraPalette Palette
    {
        get => (AuroraPalette)GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Transparent hit-test surface covering the whole strip.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        // Scaled layout for ~24x14 DIPs.
        double baselineTopY = Math.Max(TrackRadius, height - 2.6);
        double padX = 1.0;
        double startX = padX;
        double endX = Math.Max(startX + 1.0, width - padX);
        double playedLen = endX - startX;

        double waveAmp = Math.Clamp(_waveEngine.Energy, 0.0, 1.0) * MaxWaveHeight;

        if (waveAmp > 0.35)
        {
            DrawAuroraLayers(dc, startX, endX, playedLen, baselineTopY, waveAmp);
        }

        // Solid vivid played base pill on the baseline (drawn over the wave foot for a crisp floor).
        dc.DrawRoundedRectangle(
            _playedBaseBrush,
            null,
            new Rect(startX, baselineTopY, playedLen, TrackHeight),
            TrackRadius,
            TrackRadius);
    }

    private void DrawAuroraLayers(
        DrawingContext dc, double x0, double x1, double len, double baselineTopY, double waveAmp)
    {
        double baseAmp = Math.Clamp(waveAmp, 0.0, MaxWaveHeight);

        // Layer 1 (back, deep): driven by Bass + BeatPunch.
        double ampBack = baseAmp * Math.Clamp(0.68 + (0.68 * _waveEngine.DriveBack), 0.0, 1.35);
        StreamGeometry back = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampBack,
            phaseOffset: 0.0, phaseSpeed: 0.65, cyclesA: 1.10, cyclesB: 1.80, swellBias: 0.20);
        dc.DrawGeometry(_waveLayer1Brush, null, back);

        // Layer 2 (mid, warm): driven by Mid + Level.
        double ampMid = baseAmp * Math.Clamp(0.58 + (0.62 * _waveEngine.DriveMid), 0.0, 1.20);
        StreamGeometry mid = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampMid,
            phaseOffset: 1.75, phaseSpeed: 0.95, cyclesA: 1.50, cyclesB: 2.25, swellBias: 0.35);
        dc.DrawGeometry(_waveLayer2Brush, null, mid);

        // Layer 3 (front, highlight): driven by High + BeatPunch.
        double ampFront = baseAmp * Math.Clamp(0.46 + (0.58 * _waveEngine.DriveFront), 0.0, 1.05);
        StreamGeometry front = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampFront,
            phaseOffset: 3.35, phaseSpeed: 1.30, cyclesA: 1.80, cyclesB: 2.60, swellBias: 0.50);
        dc.DrawGeometry(_waveLayer3Brush, null, front);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _waveEngine.ResetEnergy();
            _timer.Stop();
            return;
        }

        if (!_waveEngine.Step(IsPlaying))
        {
            _timer.Stop();
        }

        InvalidateVisual();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            _waveEngine.ResetEnergy();
            _timer.Stop();
            return;
        }

        UpdateAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _waveEngine.ResetEnergy();
        _timer.Stop();
    }

    private void UpdateAnimationState()
    {
        if (!IsVisible)
        {
            _waveEngine.ResetEnergy(resetClock: false);
            _timer.Stop();
            return;
        }

        if (IsPlaying)
        {
            if (!_timer.IsEnabled)
            {
                _waveEngine.ResetClock();
                _timer.Start();
            }
        }
        else if (_waveEngine.IsSettled)
        {
            _waveEngine.ResetEnergy(resetClock: false);
            _timer.Stop();
            InvalidateVisual();
        }
        else if (!_timer.IsEnabled)
        {
            // Keep animating the smooth collapse back to a flat baseline after pausing.
            _waveEngine.ResetClock();
            _timer.Start();
        }
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((MiniWaveEqualizer)d).UpdateAnimationState();
    }

    private static void OnAccentBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var eq = (MiniWaveEqualizer)d;
        Brush brush = (e.NewValue as Brush) ?? DefaultAccentBrush;
        AuroraPalette palette = AuroraPalette.FromSingleAccent(AuroraWaveEngine.ResolveColor(brush, DefaultAccentColor));
        (eq._waveLayer1Brush, eq._waveLayer2Brush, eq._waveLayer3Brush, eq._playedBaseBrush) =
            palette.CreateWaveBrushes();
        eq.InvalidateVisual();
    }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var eq = (MiniWaveEqualizer)d;
        AuroraPalette palette = (AuroraPalette)e.NewValue;
        (eq._waveLayer1Brush, eq._waveLayer2Brush, eq._waveLayer3Brush, eq._playedBaseBrush) =
            palette.CreateWaveBrushes();
        eq.InvalidateVisual();
    }
}
