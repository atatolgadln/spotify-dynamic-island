using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SpotifyDynamicIsland.Services;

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

    private static readonly Brush DefaultAccentBrush = CreateFrozenBrush(255, 0x1D, 0xB9, 0x54);
    private static readonly Brush DefaultTrackBrush = CreateFrozenBrush(0x3A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DefaultThumbBrush = CreateFrozenBrush(255, 0xFF, 0xFF, 0xFF);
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
            DefaultFps,
            FrameworkPropertyMetadataOptions.None,
            OnTargetFpsChanged,
            CoerceTargetFps));

    private const int DefaultFps = 60;
    private const int MinFps = 12;
    private const int MaxFps = 240;

    private readonly DispatcherTimer _timer;
    private readonly AudioMeterService _audioMeter = AudioMeterService.Shared;
    private readonly double[] _history = new double[HistorySize];
    private int _historyHead;
    private double _envMin = 0.0;
    private double _envMax = 0.25;
    private double _avgLevel = 0.0;

    private double _phase;
    private double _energy;      // 0..1 smoothed aurora energy (drives wave height)
    private double _swell;       // 0..1 smoothed slow swell modulation

    // Frame-rate independence: elapsed seconds since the previous tick, and its ratio to
    // the 60 FPS reference step all the tuned smoothing constants were authored against.
    private long _lastTickTicks;
    private double _dtScale = 1.0;

    // Per-layer frequency drivers (Bass/Beat -> back, Mid/Level -> middle, High/Beat -> front)
    private double _driveBack;   // layer 1 (deep): bass + beat
    private double _driveMid;    // layer 2 (warm): mid + level
    private double _driveFront;  // layer 3 (highlight): high + beat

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
            CreateAuroraResources(DefaultAccentBrush);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = FpsToInterval(DefaultFps)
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
        int fps = (int)baseValue;
        if (fps <= 0)
        {
            fps = DefaultFps;
        }
        return Math.Clamp(fps, MinFps, MaxFps);
    }

    private static void OnTargetFpsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (WavySeekBar)d;
        bar._timer.Interval = FpsToInterval((int)e.NewValue);
    }

    private static TimeSpan FpsToInterval(int fps)
    {
        if (fps <= 0)
        {
            fps = DefaultFps;
        }
        // Round to the nearest millisecond; minimum 1 ms.
        int ms = Math.Clamp((int)Math.Round(1000.0 / fps), 1, 1000);
        return TimeSpan.FromMilliseconds(ms);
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
            double waveAmp = Math.Clamp(_energy, 0.0, 1.0) * MaxWaveHeight;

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
        double ampBack = baseAmp * Math.Clamp(0.62 + (0.68 * _driveBack), 0.0, 1.30);
        StreamGeometry back = BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampBack,
            phaseOffset: 0.0, phaseSpeed: 0.65, cyclesA: 1.15, cyclesB: 1.85, swellBias: 0.20);
        dc.DrawGeometry(_waveLayer1Brush, null, back);

        // Layer 2 (mid, warm): driven by Mid + Level.
        double ampMid = baseAmp * Math.Clamp(0.52 + (0.62 * _driveMid), 0.0, 1.15);
        StreamGeometry mid = BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampMid,
            phaseOffset: 1.75, phaseSpeed: 0.95, cyclesA: 1.55, cyclesB: 2.35, swellBias: 0.35);
        dc.DrawGeometry(_waveLayer2Brush, null, mid);

        // Layer 3 (front, highlight): driven by High + BeatPunch.
        double ampFront = baseAmp * Math.Clamp(0.40 + (0.58 * _driveFront), 0.0, 1.00);
        StreamGeometry front = BuildAuroraGeometry(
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

    private StreamGeometry BuildAuroraGeometry(
        double x0,
        double x1,
        double len,
        double baselineTopY,
        double amp,
        double phaseOffset,
        double phaseSpeed,
        double cyclesA,
        double cyclesB,
        double swellBias)
    {
        double baseY = baselineTopY + 0.5;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x0, baseY), isFilled: true, isClosed: true);

            double yStart = SampleAuroraCrest(0.0, baselineTopY, amp, phaseOffset, phaseSpeed, cyclesA, cyclesB, swellBias);
            ctx.LineTo(new Point(x0, yStart), isStroked: false, isSmoothJoin: false);

            for (double x = x0 + WaveSampleStep; x < x1; x += WaveSampleStep)
            {
                double t = (x - x0) / len;
                double y = SampleAuroraCrest(t, baselineTopY, amp, phaseOffset, phaseSpeed, cyclesA, cyclesB, swellBias);
                ctx.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: true);
            }

            double yEnd = SampleAuroraCrest(1.0, baselineTopY, amp, phaseOffset, phaseSpeed, cyclesA, cyclesB, swellBias);
            ctx.LineTo(new Point(x1, yEnd), isStroked: false, isSmoothJoin: true);
            ctx.LineTo(new Point(x1, baseY), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// Computes the aurora crest Y at normalized position <paramref name="t"/> (0..1 across the played bar).
    /// Broad low-frequency swells under a smooth arch envelope pinched to zero at both ends.
    /// </summary>
    private double SampleAuroraCrest(
        double t,
        double baselineTopY,
        double amp,
        double phaseOffset,
        double phaseSpeed,
        double cyclesA,
        double cyclesB,
        double swellBias)
    {
        double tc = Math.Clamp(t, 0.0, 1.0);

        // Smooth arch/bell envelope: 0 at both endpoints, broad luminous belly in the interior.
        double arch = Math.Pow(Math.Sin(Math.PI * tc), 0.95);
        // Mild endpoint taper so the very tips stay smooth even on very short bars.
        double edge = SmoothStep(0.0, 0.06, tc) * SmoothStep(0.0, 0.06, 1.0 - tc);
        double envelope = arch * (0.55 + 0.45 * edge);

        // Traveling low-frequency swell: only ~1.5-3 broad hills across the played width.
        double waveAAngle = (tc * Math.PI * 2.0 * cyclesA) - (_phase * phaseSpeed) + phaseOffset;
        double waveBAngle = (tc * Math.PI * 2.0 * cyclesB) - (_phase * phaseSpeed * 1.27) + (phaseOffset * 1.6);
        double swell = 0.68 + 0.32 * ((0.64 * Math.Sin(waveAAngle)) + (0.36 * Math.Sin(waveBAngle)));

        // Gentle spatial breathing so the wave never freezes into a static ripple.
        double breathing = 0.92 + (0.08 * Math.Sin((_phase * 0.8) + (tc * Math.PI * 2.0) + (swellBias * 3.0)));

        // Per-position audio history modulation so the aurora shape visibly carries the song's rhythm.
        double historyMod = 0.60 + (0.40 * SampleHistory(tc));

        double lift = amp * envelope * Math.Max(0.20, swell) * breathing * historyMod;
        if (lift < 0.0)
        {
            lift = 0.0;
        }

        const double minY = 0.5;
        return Math.Max(minY, baselineTopY - lift);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0)
        {
            return x <= edge0 ? 0.0 : 1.0;
        }
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>
    /// Frame-rate independent equivalent of a per-frame lerp factor: <paramref name="stepAt60"/>
    /// is the fraction closed per 16.67 ms tick. At <paramref name="scale"/> = 1 this returns
    /// <paramref name="stepAt60"/> unchanged, so 60 FPS behaviour is bit-identical to before.
    /// </summary>
    private static double Ramp(double stepAt60, double scale)
    {
        if (scale <= 0.0)
        {
            return 0.0;
        }

        return 1.0 - Math.Pow(1.0 - Math.Clamp(stepAt60, 0.0, 0.999999), scale);
    }

    private double SampleHistory(double t)
    {
        // Reads the smoothed energy history from the thumb end backwards, spatially keyed by t.
        double age = (1.0 - t) * (HistorySize - 1);
        int idx0 = (int)age;
        if (idx0 >= HistorySize - 1)
        {
            idx0 = HistorySize - 2;
        }
        double frac = age - idx0;
        int ring0 = (_historyHead - idx0 + HistorySize * 2) % HistorySize;
        int ring1 = (_historyHead - (idx0 + 1) + HistorySize * 2) % HistorySize;
        return _history[ring0] + (_history[ring1] - _history[ring0]) * frac;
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
            _energy = 0.0;
            _lastTickTicks = 0;
            _timer.Stop();
            return;
        }

        // Frame-rate independent time step: the timer may run at 30, 60 or 120 FPS.
        long nowTicks = Environment.TickCount64;
        double dt = _lastTickTicks == 0 ? 1.0 / 60.0 : Math.Clamp((nowTicks - _lastTickTicks) / 1000.0, 0.001, 0.1);
        _lastTickTicks = nowTicks;
        _dtScale = dt * 60.0;

        if (IsPlaying)
        {
            AudioMeterService.AudioFrame frame = _audioMeter.GetAudioFrame();
            bool processLoopback = frame.IsProcessLoopback;

            double level, bass, mid, high, beat;
            if (processLoopback)
            {
                level = frame.Level;
                bass = frame.Bass;
                mid = frame.Mid;
                high = frame.High;
                beat = frame.BeatPunch;
            }
            else
            {
                // Fallback tiers expose no spectrum; drive everything from the overall level.
                level = bass = mid = high = frame.Level;
                beat = frame.Level;
            }

            double normalized;
            if (level < 0.0025)
            {
                // Real silence -> flat/calm.
                normalized = 0.0;
                _envMax = Math.Max(0.10, _envMax * Math.Pow(0.96, _dtScale));
                _envMin *= Math.Pow(0.92, _dtScale);
                _avgLevel *= Math.Pow(0.85, _dtScale);
            }
            else
            {
                // Adaptive loudness window (tracks both quiet and loud tracks without pinning).
                double rise = Ramp(0.15, _dtScale);
                double fall = Math.Max(0.05, _envMax + (level - _envMax) * Ramp(0.015, _dtScale));
                _envMax = level > _envMax ? _envMax + (level - _envMax) * rise : fall;
                _envMin = level < _envMin ? level : _envMin + (level - _envMin) * Ramp(0.03, _dtScale);
                double span = Math.Max(0.03, _envMax - _envMin);
                double raw = Math.Clamp((level - _envMin) / span, 0.0, 1.0);
                // Soft log-like curve so quiet audio stays visible while loud audio keeps headroom.
                normalized = Math.Pow(raw, 0.72);
                _avgLevel += (level - _avgLevel) * Ramp(0.08, _dtScale);
            }

            // Dynamic headroom split:
            // - Sustained body caps around ~0.58 even at loud volume so it never pins at the ceiling.
            // - Real transients (level spikes above rolling average + bass beat onset) use the top ~0.42 headroom.
            double levelFlux = _avgLevel > 0.001 ? Math.Clamp((level - _avgLevel) / Math.Max(0.03, _avgLevel * 0.65), 0.0, 1.0) : 0.0;
            double transient = Math.Clamp(Math.Max(beat * 0.95, levelFlux * 0.85), 0.0, 1.0);

            double targetEnergy;
            if (level < 0.0025)
            {
                targetEnergy = 0.0;
            }
            else
            {
                double minVisible = 0.16 + (0.04 * (0.5 + (0.5 * Math.Sin(_phase * 0.45))));
                double sustainedBody = minVisible + (normalized * 0.40); // max ~0.60
                targetEnergy = Math.Clamp(sustainedBody + (transient * 0.42), 0.0, 1.0);
            }

            // Fast attack on beats, natural release so peaks visibly bounce back down.
            double lerp = targetEnergy > _energy ? Ramp(0.55, _dtScale) : Ramp(0.22, _dtScale);
            _energy += (targetEnergy - _energy) * lerp;

            // Per-layer frequency drives with headroom (capped smoothly so layers stay distinct).
            double driveBase = level < 0.0025 ? 0.0 : 0.14;
            _driveBack += (Math.Clamp(driveBase + (0.42 * bass) + (0.55 * beat), 0.0, 1.0) - _driveBack) * lerp;
            _driveMid += (Math.Clamp(driveBase + (0.45 * mid) + (0.35 * normalized), 0.0, 1.0) - _driveMid) * lerp;
            _driveFront += (Math.Clamp(driveBase + (0.45 * high) + (0.50 * transient), 0.0, 1.0) - _driveFront) * lerp;

            // Slow swell modulation (0..1) for organic phase speed.
            _swell += (normalized - _swell) * Ramp(0.10, _dtScale);

            _historyHead = (_historyHead + 1) % HistorySize;
            _history[_historyHead] = Math.Clamp(_energy, 0.0, 1.0);

            _phase += (0.052 + (_swell * 0.070)) * _dtScale;
        }
        else
        {
            // Smooth energy collapse to a flat baseline when paused.
            _energy += (0.0 - _energy) * Ramp(0.14, _dtScale);
            _swell += (0.0 - _swell) * Ramp(0.14, _dtScale);
            _driveBack += (0.0 - _driveBack) * Ramp(0.20, _dtScale);
            _driveMid += (0.0 - _driveMid) * Ramp(0.20, _dtScale);
            _driveFront += (0.0 - _driveFront) * Ramp(0.20, _dtScale);
            _historyHead = (_historyHead + 1) % HistorySize;
            _history[_historyHead] = Math.Clamp(_energy, 0.0, 1.0);
            _phase += 0.022 * _dtScale;

            if (_energy < 0.006)
            {
                _energy = 0.0;
                _swell = 0.0;
                Array.Clear(_history);
                _timer.Stop();
                InvalidateVisual();
                return;
            }
        }

        if (_phase > Math.PI * 400.0)
        {
            _phase %= Math.PI * 2.0;
        }

        InvalidateVisual();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            _energy = 0.0;
            _swell = 0.0;
            _lastTickTicks = 0;
            _timer.Stop();
            return;
        }

        UpdateAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _energy = 0.0;
        _swell = 0.0;
        _lastTickTicks = 0;
        _timer.Stop();
    }

    private void UpdateAnimationState()
    {
        if (!IsVisible)
        {
            _energy = 0.0;
            _swell = 0.0;
            _timer.Stop();
            return;
        }

        if (IsPlaying)
        {
            if (!_timer.IsEnabled)
            {
                _lastTickTicks = 0;
                _timer.Start();
            }
        }
        else if (_energy < 0.006)
        {
            _energy = 0.0;
            _swell = 0.0;
            _timer.Stop();
            InvalidateVisual();
        }
        else if (!_timer.IsEnabled)
        {
            // Keep animating the smooth collapse back to a flat baseline after pausing.
            _lastTickTicks = 0;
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
        (bar._waveLayer1Brush, bar._waveLayer2Brush, bar._waveLayer3Brush, bar._playedBaseBrush, bar._thumbRingBrush, bar._thumbCoreBrush, bar._thumbGlowBrush) =
            CreateAuroraResources(brush);
    }

    private static void OnTrackBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // TrackBrush is used directly during render; AffectsRender on the DP handles invalidation.
    }

    private static void OnThumbBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // ThumbBrush is used directly during render; AffectsRender on the DP handles invalidation.
    }

    /// <summary>
    /// Derives the 3-tone luminous aurora palette from the accent brush using HSL conversion:
    /// Layer 1 = deep saturated accent, Layer 2 = hue-shifted warm-bright, Layer 3 = pastel highlight.
    /// </summary>
    private static (Brush layer1, Brush layer2, Brush layer3, Brush playedBase, Brush ring, Brush core, Brush glow) CreateAuroraResources(Brush accentBrush)
    {
        Color c = ResolveColor(accentBrush);

        RgbToHsl(c, out double h, out double s, out double l);

        // Layer 1: deep, saturated accent.
        Color deep = HslToRgb(h, Math.Clamp(s * 1.18, 0.0, 1.0), Math.Clamp(l * 0.90, 0.0, 1.0));

        // Layer 2: hue-shifted (~+22 deg toward warm gold / analogous bright), lightened.
        Color warm = HslToRgb(h + 22.0, Math.Clamp(s * 1.08, 0.0, 1.0), Math.Clamp(l + 0.14, 0.0, 0.82));

        // Layer 3: strongly lightened pastel-white highlight.
        Color highlight = HslToRgb(h + 8.0, Math.Clamp(s * 0.72, 0.0, 1.0), Math.Clamp(l + 0.34, 0.0, 0.93));

        Brush layer1 = CreateVerticalGradient(
            Color.FromArgb(0xD0, deep.R, deep.G, deep.B),
            Color.FromArgb(0x86, deep.R, deep.G, deep.B),
            Color.FromArgb(0x45, deep.R, deep.G, deep.B));

        Brush layer2 = CreateVerticalGradient(
            Color.FromArgb(0xD6, warm.R, warm.G, warm.B),
            Color.FromArgb(0x7C, warm.R, warm.G, warm.B),
            Color.FromArgb(0x30, warm.R, warm.G, warm.B));

        Brush layer3 = CreateVerticalGradient(
            Color.FromArgb(0xB0, highlight.R, highlight.G, highlight.B),
            Color.FromArgb(0x4E, highlight.R, highlight.G, highlight.B),
            Color.FromArgb(0x12, highlight.R, highlight.G, highlight.B));

        Brush playedBase = CreateFrozenBrush(0xFF, deep.R, deep.G, deep.B);
        Brush ring = CreateFrozenBrush(0xFF, 0xFF, 0xFF, 0xFF);
        Brush core = CreateFrozenBrush(0xFF, c.R, c.G, c.B);
        Brush glow = CreateFrozenBrush(0x3A, warm.R, warm.G, warm.B);

        return (layer1, layer2, layer3, playedBase, ring, core, glow);
    }

    private static Color ResolveColor(Brush brush)
    {
        if (brush is SolidColorBrush scb)
        {
            return scb.Color;
        }
        if (brush is GradientBrush gb && gb.GradientStops.Count > 0)
        {
            return gb.GradientStops[gb.GradientStops.Count / 2].Color;
        }
        return DefaultAccentColor;
    }

    private static LinearGradientBrush CreateVerticalGradient(Color top, Color mid, Color bottom)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(top, 0.0),
                new GradientStop(mid, 0.52),
                new GradientStop(bottom, 1.0),
            },
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0;
        double g = c.G / 255.0;
        double b = c.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        l = (max + min) * 0.5;

        if (delta < 1e-6)
        {
            h = 0.0;
            s = 0.0;
            return;
        }

        s = delta / (1.0 - Math.Abs((2.0 * l) - 1.0));

        if (max == r)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (h < 0.0)
        {
            h += 360.0;
        }
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        double c = (1.0 - Math.Abs((2.0 * l) - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = l - (c * 0.5);

        double r, g, b;
        if (h < 60.0) { r = c; g = x; b = 0.0; }
        else if (h < 120.0) { r = x; g = c; b = 0.0; }
        else if (h < 180.0) { r = 0.0; g = c; b = x; }
        else if (h < 240.0) { r = 0.0; g = x; b = c; }
        else if (h < 300.0) { r = x; g = 0.0; b = c; }
        else { r = c; g = 0.0; b = x; }

        return Color.FromRgb(
            (byte)Math.Round(Math.Clamp(r + m, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(g + m, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(b + m, 0.0, 1.0) * 255.0));
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
