using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Controls;

/// <summary>
/// Hardware-accelerated Samsung One UI 7/8 Now Bar style luminous aurora wave seek bar.
/// Draws a sleek pill track, a multi-layered translucent aurora swell above the played
/// segment and a circular ring thumb, reacting organically to real-time audio amplitude.
/// </summary>
public sealed class WavySeekBar : FrameworkElement
{
    private const double ControlHeight = 24.0;
    private const double BaselineOffset = 7.0;
    private const double TrackRadius = 1.9;
    private const double TrackHeight = TrackRadius * 2.0;
    private const double TrackPadding = 6.0;
    private const double WaveSampleStep = 2.0;

    // Circular ring thumb geometry (fits inside the 24px control at baselineCenterY = height - 7)
    private const double ThumbOuterRadius = 6.0;
    private const double ThumbInnerRadius = 4.0;

    // Maximum aurora crest height above the baseline (in DIPs)
    private const double MaxWaveHeight = 19.5;
    private const int HistorySize = 64;

    private static readonly Brush DefaultAccentBrush = AuroraWaveEngine.CreateFrozenBrush(255, 0x1D, 0xB9, 0x54);
    private static readonly Brush DefaultTrackBrush = AuroraWaveEngine.CreateFrozenBrush(0x3A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DefaultThumbBrush = AuroraWaveEngine.CreateFrozenBrush(255, 0xFF, 0xFF, 0xFF);
    private static readonly Color DefaultAccentColor = Color.FromRgb(0x1D, 0xB9, 0x54);

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender,
            null,
            CoerceValue));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            DefaultAccentBrush,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnAccentBrushChanged));

    public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        nameof(Palette),
        typeof(AuroraPalette),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            AuroraPalette.Default,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnPaletteChanged));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            DefaultTrackBrush,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnTrackBrushChanged));

    public static readonly DependencyProperty ThumbBrushProperty = DependencyProperty.Register(
        nameof(ThumbBrush),
        typeof(Brush),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            DefaultThumbBrush,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnThumbBrushChanged));

    /// <summary>
    /// Target animation frame rate. Set by <see cref="Services.PerformanceService"/> based on
    /// power source and GPU capability. Defaults to 60 FPS.
    /// </summary>
    public static readonly DependencyProperty TargetFpsProperty = DependencyProperty.Register(
        nameof(TargetFps),
        typeof(int),
        typeof(WavySeekBar),
        new FrameworkPropertyMetadata(
            AuroraWaveEngine.DefaultFps,
            FrameworkPropertyMetadataOptions.None,
            OnTargetFpsChanged,
            CoerceTargetFps));

    private readonly DispatcherTimer _timer;
    private readonly AuroraWaveEngine _waveEngine = new(
        historySize: HistorySize,
        waveSampleStep: WaveSampleStep,
        archExponent: 0.95,
        historyBase: 0.60,
        historyWeight: 0.40);

    // Aurora palette / brushes derived from AccentBrush
    private Brush _waveLayer1Brush;
    private Brush _waveLayer2Brush;
    private Brush _waveLayer3Brush;
    private Brush _playedBaseBrush;
    private Brush _thumbRingBrush;
    private Brush _thumbCoreBrush;
    private Brush _thumbGlowBrush;

    public WavySeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = false;
        Height = ControlHeight;

        (_waveLayer1Brush, _waveLayer2Brush, _waveLayer3Brush, _playedBaseBrush, _thumbRingBrush, _thumbCoreBrush, _thumbGlowBrush) =
            CreateAuroraResources(AuroraPalette.Default);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = AuroraWaveEngine.FpsToInterval(AuroraWaveEngine.DefaultFps)
        };
        _timer.Tick += OnTimerTick;

        IsVisibleChanged += OnIsVisibleChanged;
        Unloaded += OnUnloaded;
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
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
        var bar = (WavySeekBar)d;
        bar._timer.Interval = AuroraWaveEngine.FpsToInterval((int)e.NewValue);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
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

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush ThumbBrush
    {
        get => (Brush)GetValue(ThumbBrushProperty);
        set => SetValue(ThumbBrushProperty, value);
    }

    public bool IsDragging { get; private set; }

    public event Action<double>? SeekPreview;

    public event Action<double>? SeekCommitted;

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

        double baselineCenterY = Math.Max(TrackRadius + 1.0, height - BaselineOffset);
        double baselineTopY = baselineCenterY - (TrackHeight * 0.5);

        double startX = TrackPadding;
        double endX = Math.Max(startX, width - TrackPadding);
        double thumbX = startX + Math.Clamp(Value, 0.0, 1.0) * (endX - startX);

        // Unplayed track: sleek translucent rounded pill between the thumb edge and the end.
        double unplayedStart = thumbX + ThumbOuterRadius;
        if (unplayedStart < endX)
        {
            dc.DrawRoundedRectangle(
                TrackBrush ?? DefaultTrackBrush,
                null,
                new Rect(unplayedStart, baselineTopY, endX - unplayedStart, TrackHeight),
                TrackRadius,
                TrackRadius);
        }

        // Played segment: anchors the aurora + a vivid accent pill along the baseline.
        double playedEnd = thumbX - ThumbOuterRadius;
        double playedLen = playedEnd - startX;
        if (playedLen > 1.0)
        {
            double waveAmp = Math.Clamp(_waveEngine.Energy, 0.0, 1.0) * MaxWaveHeight;

            if (waveAmp > 0.35)
            {
                DrawAuroraLayers(dc, startX, playedEnd, playedLen, baselineTopY, waveAmp);
            }

            // Solid vivid played base pill on the baseline (drawn over the wave foot for a crisp floor).
            dc.DrawRoundedRectangle(
                _playedBaseBrush,
                null,
                new Rect(startX, baselineTopY, playedLen, TrackHeight),
                TrackRadius,
                TrackRadius);
        }

        DrawRingThumb(dc, thumbX, baselineCenterY);
    }

    private void DrawAuroraLayers(
        DrawingContext dc, double x0, double x1, double len, double baselineTopY, double waveAmp)
    {
        double baseAmp = Math.Clamp(waveAmp, 0.0, MaxWaveHeight);

        // Layer 1 (back, deep): driven by Bass + BeatPunch.
        double ampBack = baseAmp * Math.Clamp(0.62 + (0.68 * _waveEngine.DriveBack), 0.0, 1.30);
        StreamGeometry back = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampBack,
            phaseOffset: 0.0, phaseSpeed: 0.65, cyclesA: 1.15, cyclesB: 1.85, swellBias: 0.20);
        dc.DrawGeometry(_waveLayer1Brush, null, back);

        // Layer 2 (mid, warm): driven by Mid + Level.
        double ampMid = baseAmp * Math.Clamp(0.52 + (0.62 * _waveEngine.DriveMid), 0.0, 1.15);
        StreamGeometry mid = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampMid,
            phaseOffset: 1.75, phaseSpeed: 0.95, cyclesA: 1.55, cyclesB: 2.35, swellBias: 0.35);
        dc.DrawGeometry(_waveLayer2Brush, null, mid);

        // Layer 3 (front, highlight): driven by High + BeatPunch.
        double ampFront = baseAmp * Math.Clamp(0.40 + (0.58 * _waveEngine.DriveFront), 0.0, 1.00);
        StreamGeometry front = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampFront,
            phaseOffset: 3.35, phaseSpeed: 1.30, cyclesA: 1.85, cyclesB: 2.70, swellBias: 0.50);
        dc.DrawGeometry(_waveLayer3Brush, null, front);
    }

    private void DrawRingThumb(DrawingContext dc, double cx, double cy)
    {
        // Soft outer glow / shadow halo behind the thumb.
        dc.DrawEllipse(_thumbGlowBrush, null, new Point(cx, cy), ThumbOuterRadius + 1.6, ThumbOuterRadius + 1.6);

        // Outer crisp white circle (ThumbBrush tints the ring if overridden).
        dc.DrawEllipse(ThumbBrush ?? _thumbRingBrush, null, new Point(cx, cy), ThumbOuterRadius, ThumbOuterRadius);

        // Accent-filled inner circle, leaving a ~2px white ring.
        dc.DrawEllipse(_thumbCoreBrush, null, new Point(cx, cy), ThumbInnerRadius, ThumbInnerRadius);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        IsDragging = true;
        CaptureMouse();
        UpdateValueFromPoint(e.GetPosition(this).X);
        SeekPreview?.Invoke(Value);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsDragging)
        {
            return;
        }

        UpdateValueFromPoint(e.GetPosition(this).X);
        SeekPreview?.Invoke(Value);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsDragging)
        {
            return;
        }

        UpdateValueFromPoint(e.GetPosition(this).X);
        FinishDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsDragging)
        {
            return;
        }

        FinishDrag();
    }

    private void FinishDrag()
    {
        IsDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
        SeekCommitted?.Invoke(Value);
    }

    private void UpdateValueFromPoint(double x)
    {
        double usable = Math.Max(1.0, ActualWidth - (TrackPadding * 2.0));
        Value = Math.Clamp((x - TrackPadding) / usable, 0.0, 1.0);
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

    private static object CoerceValue(DependencyObject d, object baseValue)
    {
        double v = (double)baseValue;
        return double.IsNaN(v) ? 0.0 : Math.Clamp(v, 0.0, 1.0);
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((WavySeekBar)d).UpdateAnimationState();
    }

    private static void OnAccentBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (WavySeekBar)d;
        Brush brush = (e.NewValue as Brush) ?? DefaultAccentBrush;
        AuroraPalette palette = AuroraPalette.FromSingleAccent(AuroraWaveEngine.ResolveColor(brush, DefaultAccentColor));
        (bar._waveLayer1Brush, bar._waveLayer2Brush, bar._waveLayer3Brush, bar._playedBaseBrush, bar._thumbRingBrush, bar._thumbCoreBrush, bar._thumbGlowBrush) =
            CreateAuroraResources(palette);
    }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (WavySeekBar)d;
        AuroraPalette palette = (AuroraPalette)e.NewValue;
        (bar._waveLayer1Brush, bar._waveLayer2Brush, bar._waveLayer3Brush, bar._playedBaseBrush, bar._thumbRingBrush, bar._thumbCoreBrush, bar._thumbGlowBrush) =
            CreateAuroraResources(palette);
    }

    private static void OnTrackBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // TrackBrush is used directly during render; AffectsRender on the DP handles invalidation.
    }

    private static void OnThumbBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // ThumbBrush is used directly during render; AffectsRender on the DP handles invalidation.
    }

    private static (Brush layer1, Brush layer2, Brush layer3, Brush playedBase, Brush ring, Brush core, Brush glow) CreateAuroraResources(AuroraPalette palette)
    {
        (Brush layer1, Brush layer2, Brush layer3, Brush playedBase) = palette.CreateWaveBrushes();

        Color coreColor = palette.GetThumbCoreColor();
        Color glowColor = palette.GetThumbGlowColor();

        Brush ring = AuroraWaveEngine.CreateFrozenBrush(0xFF, 0xFF, 0xFF, 0xFF);
        Brush core = AuroraWaveEngine.CreateFrozenBrush(0xFF, coreColor.R, coreColor.G, coreColor.B);
        Brush glow = AuroraWaveEngine.CreateFrozenBrush(0x3A, glowColor.R, glowColor.G, glowColor.B);

        return (layer1, layer2, layer3, playedBase, ring, core, glow);
    }
}
