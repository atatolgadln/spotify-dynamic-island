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
/// stroke pen, a 16ms (60fps) DispatcherTimer, and a smooth energy collapse to a flat pill on pause.
/// Designed for ~24x14 DIPs with 1-2 smooth aurora hills.
/// </summary>
public sealed class MiniWaveEqualizer : FrameworkElement
{
    // Compact geometry for the ~24x14 DIP mini strip.
    private const double PadX = 1.0;
    private const double BottomInset = 1.4;
    private const double TrackRadius = 1.15;
    private const double TrackHeight = TrackRadius * 2.0;
    private const double MaxWaveHeight = 9.8;
    private const double WaveSampleStep = 1.0;
    private const double MinCrestY = 1.0;
    private const double WaveAmpThreshold = 0.22;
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

    // Compatibility shim: callers may assign an AuroraPalette; it only rebinds the brushes.
    public AuroraPalette Palette
    {
        get => AuroraPalette.Default;
        set
        {
            (_waveLayer1Brush, _waveLayer2Brush, _waveLayer3Brush, _playedBaseBrush) =
                value.CreateWaveBrushes();
            InvalidateVisual();
        }
    }

    public MiniWaveEqualizer()
    {
        SnapsToDevicePixels = false;
        Width = 24;
        Height = 14;

        (_waveLayer1Brush, _waveLayer2Brush, _waveLayer3Brush, _playedBaseBrush) =
            AuroraPalette.Default.CreateWaveBrushes();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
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

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    // Compatibility shim: the timer stays pinned to the 16ms (60fps) standard.
    public int TargetFps
    {
        get => AuroraWaveEngine.DefaultFps;
        set { }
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

        // Baseline pill tucked to the bottom of the ~24x14 DIP strip.
        double baselineBottomY = Math.Max(TrackHeight, height - BottomInset);
        double baselineTopY = baselineBottomY - TrackHeight;

        double startX = PadX;
        double endX = Math.Max(startX + 1.0, width - PadX);
        double playedLen = endX - startX;

        // Reserve headroom so crests never clip the top edge on tiny controls.
        double maxWaveAmp = Math.Max(0.0, Math.Min(MaxWaveHeight, baselineTopY - MinCrestY));
        double waveAmp = Math.Clamp(_waveEngine.Energy, 0.0, 1.0) * maxWaveAmp;

        if (waveAmp > WaveAmpThreshold && playedLen > 1.0)
        {
            DrawAuroraLayers(dc, startX, endX, playedLen, baselineTopY, waveAmp, maxWaveAmp);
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
        DrawingContext dc,
        double x0,
        double x1,
        double len,
        double baselineTopY,
        double waveAmp,
        double maxWaveAmp)
    {
        double baseAmp = Math.Clamp(waveAmp, 0.0, maxWaveAmp);

        // Layer 1 (back, deep): driven by Bass + BeatPunch.
        double ampBack = baseAmp * Math.Clamp(0.62 + (0.68 * _waveEngine.DriveBack), 0.0, 1.30);
        StreamGeometry back = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampBack,
            phaseOffset: 0.0, phaseSpeed: 0.65, cyclesA: 0.55, cyclesB: 0.95, swellBias: 0.20);
        dc.DrawGeometry(_waveLayer1Brush, null, back);

        // Layer 2 (mid, warm): driven by Mid + Level.
        double ampMid = baseAmp * Math.Clamp(0.52 + (0.62 * _waveEngine.DriveMid), 0.0, 1.15);
        StreamGeometry mid = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampMid,
            phaseOffset: 1.75, phaseSpeed: 0.95, cyclesA: 0.75, cyclesB: 1.15, swellBias: 0.35);
        dc.DrawGeometry(_waveLayer2Brush, null, mid);

        // Layer 3 (front, highlight): driven by High + BeatPunch.
        double ampFront = baseAmp * Math.Clamp(0.40 + (0.58 * _waveEngine.DriveFront), 0.0, 1.00);
        StreamGeometry front = _waveEngine.BuildAuroraGeometry(
            x0, x1, len, baselineTopY, ampFront,
            phaseOffset: 3.35, phaseSpeed: 1.30, cyclesA: 0.90, cyclesB: 1.35, swellBias: 0.50);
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
            // Keep animating the smooth collapse back to a flat pill after pausing.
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
}
