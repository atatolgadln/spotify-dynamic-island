using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Controls;

/// <summary>
/// Compact audio-reactive liquid glass ocean wave equalizer for the collapsed pill.
/// Matches the exact "flat bottom baseline + liquid glass ocean wave on top" visual design of WavySeekBar.
/// Designed for ~24x14 DIPs with ~1.5-2 organic wave crests visible across the mini strip.
/// </summary>
public sealed class MiniWaveEqualizer : FrameworkElement
{
    private const double WaveSampleStep = 1.0;
    private const int HistorySize = 32;

    private static readonly Brush DefaultAccentBrush = CreateFrozenBrush(255, 0x1D, 0xB9, 0x54);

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
    private readonly AudioMeterService _audioMeter = new();
    private readonly double[] _history = new double[HistorySize];
    private int _historyHead;
    private double _envMin = 0.0;
    private double _envMax = 0.25;
    private Brush _waveFillBrush;
    private Brush _waveBackFillBrush;
    private Pen _crestHighlightPen;
    private double _phase;
    private double _amplitude;

    public MiniWaveEqualizer()
    {
        SnapsToDevicePixels = false;
        Width = 24;
        Height = 14;

        (_waveFillBrush, _waveBackFillBrush, _crestHighlightPen) = CreateGlassWaveResources(DefaultAccentBrush);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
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

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Compact bounds for ~24x14 DIPs
        double bottomY = height - 1.5;
        double baseTopY = bottomY - 2.5;
        double padX = 1.0;
        double startX = padX;
        double endX = Math.Max(startX + 1.0, width - padX);
        double playedLen = endX - startX;

        // Calm flat rounded glass pill when paused/quiet
        bool hasWave = _amplitude >= 0.05 || IsPlaying;

        if (!hasWave)
        {
            dc.DrawRoundedRectangle(
                _waveFillBrush,
                null,
                new Rect(startX, baseTopY, playedLen, 2.5),
                1.25,
                1.25);

            // Subtle specular highlight along the top edge
            dc.DrawLine(_crestHighlightPen, new Point(startX + 1.5, baseTopY + 0.4), new Point(endX - 1.5, baseTopY + 0.4));
        }
        else
        {
            // Back secondary translucent wave for liquid-glass depth
            StreamGeometry backWave = BuildOceanFillGeometry(startX, endX, playedLen, bottomY, baseTopY, phaseOffset: 1.5, freqScale: 0.80, ampScale: 0.82);
            dc.DrawGeometry(_waveBackFillBrush, null, backWave);

            // Front primary colored-glass ocean wave body (flat bottom, wavy top)
            StreamGeometry frontWave = BuildOceanFillGeometry(startX, endX, playedLen, bottomY, baseTopY, phaseOffset: 0.0, freqScale: 1.0, ampScale: 1.0);
            dc.DrawGeometry(_waveFillBrush, null, frontWave);

            // Specular glass highlight along the top wave crest
            StreamGeometry crestLine = BuildOceanCrestGeometry(startX, endX, playedLen, baseTopY);
            dc.DrawGeometry(null, _crestHighlightPen, crestLine);
        }
    }

    private StreamGeometry BuildOceanFillGeometry(
        double startX,
        double playedEnd,
        double playedLen,
        double bottomY,
        double baseTopY,
        double phaseOffset,
        double freqScale,
        double ampScale)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(startX, bottomY), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(startX, SampleOceanCrestY(startX, startX, playedEnd, playedLen, baseTopY, phaseOffset, freqScale, ampScale)), isStroked: false, isSmoothJoin: false);

            for (double x = startX + WaveSampleStep; x < playedEnd; x += WaveSampleStep)
            {
                double y = SampleOceanCrestY(x, startX, playedEnd, playedLen, baseTopY, phaseOffset, freqScale, ampScale);
                ctx.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: true);
            }

            ctx.LineTo(new Point(playedEnd, SampleOceanCrestY(playedEnd, startX, playedEnd, playedLen, baseTopY, phaseOffset, freqScale, ampScale)), isStroked: false, isSmoothJoin: true);
            ctx.LineTo(new Point(playedEnd, bottomY), isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private StreamGeometry BuildOceanCrestGeometry(double startX, double playedEnd, double playedLen, double baseTopY)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(startX, SampleOceanCrestY(startX, startX, playedEnd, playedLen, baseTopY, 0.0, 1.0, 1.0)), isFilled: false, isClosed: false);

            for (double x = startX + WaveSampleStep; x < playedEnd; x += WaveSampleStep)
            {
                double y = SampleOceanCrestY(x, startX, playedEnd, playedLen, baseTopY, 0.0, 1.0, 1.0);
                ctx.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: true);
            }

            ctx.LineTo(new Point(playedEnd, SampleOceanCrestY(playedEnd, startX, playedEnd, playedLen, baseTopY, 0.0, 1.0, 1.0)), isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        return geometry;
    }

    private double SampleOceanCrestY(
        double x,
        double startX,
        double playedEnd,
        double playedLen,
        double baseTopY,
        double phaseOffset,
        double freqScale,
        double ampScale)
    {
        double distFromThumb = playedEnd - x;
        double age = distFromThumb / 5.5;
        int idx0 = (int)age;
        if (idx0 >= HistorySize - 1)
        {
            idx0 = HistorySize - 2;
        }
        double frac = Math.Clamp(age - idx0, 0.0, 1.0);

        int ring0 = (_historyHead - idx0 + HistorySize * 2) % HistorySize;
        int ring1 = (_historyHead - (idx0 + 1) + HistorySize * 2) % HistorySize;
        double localAmp = _history[ring0] + (_history[ring1] - _history[ring0]) * frac;

        // Gentle horizontal edge taper so the wave rises smoothly out of the flat baseline at both ends
        double edgeTaper = 1.0;
        if (playedLen > 8.0)
        {
            double fromStart = Math.Clamp((x - startX) / 3.5, 0.0, 1.0);
            double fromEnd = Math.Clamp((playedEnd - x) / 3.5, 0.0, 1.0);
            edgeTaper = Math.Min(fromStart, fromEnd);
        }

        // Organic ocean swell: rises upward (0..1) from the flat baseline using two gentle harmonics
        // Tuned for 24px width so ~1.5-2 organic wave crests are clearly visible
        double swell1 = (Math.Sin((x * 0.32 * freqScale) - _phase + phaseOffset) + 1.0) * 0.5;
        double swell2 = (Math.Sin((x * 0.58 * freqScale) - (_phase * 1.45) + phaseOffset * 1.7) + 1.0) * 0.5;
        double swell = (swell1 * 0.65) + (swell2 * 0.35);

        double lift = (1.0 + localAmp * 1.85) * swell * ampScale * edgeTaper;
        return Math.Max(1.0, baseTopY - lift);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _amplitude = 0.0;
            _timer.Stop();
            return;
        }

        if (IsPlaying)
        {
            double peak = _audioMeter.GetPeakLevel();
            double normalized;

            if (peak < 0.002)
            {
                normalized = 0.0;
                _envMax = Math.Max(0.12, _envMax * 0.96);
                _envMin *= 0.92;
            }
            else
            {
                // Auto-gain envelope: adapts to any system volume or mastered loudness
                // so beat kicks and quiet moments create strong, organic contrast.
                _envMax = peak > _envMax ? peak : _envMax + (peak - _envMax) * 0.025;
                _envMin = peak < _envMin ? peak : _envMin + (peak - _envMin) * 0.04;
                double span = Math.Max(0.06, _envMax - _envMin);
                double raw = Math.Clamp((peak - _envMin) / span, 0.0, 1.0);
                // Punchy curve: quiet parts stay low, beats pop cleanly
                normalized = Math.Pow(raw, 1.35);
            }

            double target = normalized * 4.4;
            double lerp = target > _amplitude ? 0.55 : 0.22;
            _amplitude += (target - _amplitude) * lerp;

            _historyHead = (_historyHead + 1) % HistorySize;
            _history[_historyHead] = _amplitude;

            _phase += 0.11 + (normalized * 0.14);
        }
        else
        {
            _amplitude += (0.0 - _amplitude) * 0.22;
            _historyHead = (_historyHead + 1) % HistorySize;
            _history[_historyHead] = _amplitude;
            _phase += 0.056; // WavePhaseStep * 0.4 equivalent
        }

        if (_phase > Math.PI * 200.0)
        {
            _phase %= Math.PI * 2.0;
        }

        if (!IsPlaying && _amplitude < 0.05)
        {
            _amplitude = 0.0;
            Array.Clear(_history);
            _timer.Stop();
        }

        InvalidateVisual();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            _amplitude = 0.0;
            _timer.Stop();
            return;
        }

        UpdateAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _amplitude = 0.0;
        _timer.Stop();
        _audioMeter.Dispose();
    }

    private void UpdateAnimationState()
    {
        if (IsPlaying && IsVisible)
        {
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
        }
        else if (!IsVisible || _amplitude < 0.05)
        {
            _amplitude = 0.0;
            _timer.Stop();
            InvalidateVisual();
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
        (eq._waveFillBrush, eq._waveBackFillBrush, eq._crestHighlightPen) = CreateGlassWaveResources(brush);
        eq.InvalidateVisual();
    }

    private static (Brush frontFill, Brush backFill, Pen crestPen) CreateGlassWaveResources(Brush accentBrush)
    {
        Color c = accentBrush is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x1D, 0xB9, 0x54);

        var front = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0xCC, c.R, c.G, c.B), 0.0),
                new GradientStop(Color.FromArgb(0x66, c.R, c.G, c.B), 0.58),
                new GradientStop(Color.FromArgb(0x2E, c.R, c.G, c.B), 1.0),
            },
            new Point(0, 0),
            new Point(0, 1));
        front.Freeze();

        var back = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x52, c.R, c.G, c.B), 0.0),
                new GradientStop(Color.FromArgb(0x16, c.R, c.G, c.B), 1.0),
            },
            new Point(0, 0),
            new Point(0, 1));
        back.Freeze();

        // Brightened specular glass edge along the wave crest
        Color crestColor = Color.FromArgb(
            0xEB,
            (byte)Math.Min(255, c.R + 70),
            (byte)Math.Min(255, c.G + 70),
            (byte)Math.Min(255, c.B + 70));
        var crestBrush = new SolidColorBrush(crestColor);
        crestBrush.Freeze();

        var crestPen = new Pen(crestBrush, 1.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        crestPen.Freeze();

        return (front, back, crestPen);
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}