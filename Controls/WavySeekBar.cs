using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Controls;

/// <summary>
/// Hardware-accelerated Android / One UI animated wavy timeline seek bar.
/// </summary>
public sealed class WavySeekBar : FrameworkElement
{
    private const double WaveFrequency = 0.34;
    private const double WavePhaseStep = 0.14;
    private const double WaveSampleStep = 2.5;
    private const double TrackThickness = 3.0;
    private const double TrackPadding = 3.0;
    private const double ThumbGap = 5.0;
    private const double ThumbWidth = 3.5;
    private const double ThumbHeight = 13.0;
    private const double ThumbRadius = 1.75;
    private const int HistorySize = 128;

    private static readonly Brush DefaultAccentBrush = CreateFrozenBrush(255, 0x1D, 0xB9, 0x54);
    private static readonly Brush DefaultTrackBrush = CreateFrozenBrush(0x38, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DefaultThumbBrush = CreateFrozenBrush(255, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ThumbShadowBrush = CreateFrozenBrush(0x30, 0x00, 0x00, 0x00);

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
            FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DispatcherTimer _timer;
    private readonly AudioMeterService _audioMeter = new();
    private readonly double[] _history = new double[HistorySize];
    private int _historyHead;
    private double _envMin = 0.0;
    private double _envMax = 0.25;
    private Pen _accentPen;
    private Pen _crestHighlightPen;
    private Brush _waveFillBrush;
    private Brush _waveBackFillBrush;
    private Pen _trackPen;
    private double _phase;
    private double _amplitude;

    public WavySeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = false;
        Height = 18;

        _accentPen = CreateTrackPen(DefaultAccentBrush);
        _trackPen = CreateTrackPen(DefaultTrackBrush);
        (_waveFillBrush, _waveBackFillBrush, _crestHighlightPen) = CreateGlassWaveResources(DefaultAccentBrush);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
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

        // Full-bounds transparent hit-test target so clicking anywhere in the 18px strip works.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        double bottomY = height - 2.5;
        double baseTopY = bottomY - 3.5;
        double startX = TrackPadding;
        double endX = Math.Max(startX, width - TrackPadding);
        double thumbX = startX + Value * (endX - startX);

        // Unplayed track: sleek flat translucent glass pill aligned with the ocean wave floor
        double unplayedStart = thumbX + ThumbGap;
        if (unplayedStart < endX)
        {
            dc.DrawRoundedRectangle(
                TrackBrush ?? DefaultTrackBrush,
                null,
                new Rect(unplayedStart, baseTopY, endX - unplayedStart, 3.5),
                1.75,
                1.75);
        }

        // Played ocean wave: flat bottom baseline + audio-reactive liquid glass wave crest
        double playedEnd = Math.Max(startX, thumbX - ThumbGap);
        if (playedEnd > startX + 1.0)
        {
            double playedLen = playedEnd - startX;
            bool hasWave = _amplitude >= 0.05 || IsPlaying;

            if (!hasWave)
            {
                dc.DrawRoundedRectangle(
                    _waveFillBrush,
                    null,
                    new Rect(startX, baseTopY, playedLen, 3.5),
                    1.75,
                    1.75);
                dc.DrawLine(_crestHighlightPen, new Point(startX + 1.5, baseTopY + 0.5), new Point(playedEnd - 1.5, baseTopY + 0.5));
            }
            else
            {
                // Back secondary translucent wave for liquid-glass depth
                StreamGeometry backWave = BuildOceanFillGeometry(startX, playedEnd, playedLen, bottomY, baseTopY, phaseOffset: 1.45, freqScale: 0.78, ampScale: 0.85);
                dc.DrawGeometry(_waveBackFillBrush, null, backWave);

                // Front primary colored-glass ocean wave body (flat bottom, wavy top)
                StreamGeometry frontWave = BuildOceanFillGeometry(startX, playedEnd, playedLen, bottomY, baseTopY, phaseOffset: 0.0, freqScale: 1.0, ampScale: 1.0);
                dc.DrawGeometry(_waveFillBrush, null, frontWave);

                // Specular glass highlight along the top wave crest
                StreamGeometry crestLine = BuildOceanCrestGeometry(startX, playedEnd, playedLen, baseTopY);
                dc.DrawGeometry(null, _crestHighlightPen, crestLine);
            }
        }

        double thumbLeft = thumbX - (ThumbWidth / 2.0);
        double thumbTop = Math.Max(1.0, bottomY - ThumbHeight + 1.0);
        dc.DrawRoundedRectangle(
            ThumbShadowBrush,
            null,
            new Rect(thumbLeft - 0.5, thumbTop + 0.5, ThumbWidth + 1.0, ThumbHeight),
            ThumbRadius + 0.5,
            ThumbRadius);
        dc.DrawRoundedRectangle(
            ThumbBrush ?? DefaultThumbBrush,
            null,
            new Rect(thumbLeft, thumbTop, ThumbWidth, ThumbHeight),
            ThumbRadius,
            ThumbRadius);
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

        double edgeTaper = 1.0;
        if (playedLen > 12.0)
        {
            double fromStart = Math.Clamp((x - startX) / 10.0, 0.0, 1.0);
            double fromEnd = Math.Clamp((playedEnd - x) / 8.0, 0.0, 1.0);
            edgeTaper = Math.Min(fromStart, fromEnd);
        }

        // Organic ocean swell: rises upward (0..1) from the flat baseline using two gentle harmonics
        double swell1 = (Math.Sin((x * 0.16 * freqScale) - _phase + phaseOffset) + 1.0) * 0.5;
        double swell2 = (Math.Sin((x * 0.29 * freqScale) - (_phase * 1.45) + phaseOffset * 1.7) + 1.0) * 0.5;
        double swell = (swell1 * 0.65) + (swell2 * 0.35);

        double lift = (1.2 + localAmp * 2.2) * swell * ampScale * edgeTaper;
        return Math.Max(1.0, baseTopY - lift);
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
            _phase += WavePhaseStep * 0.4;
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
        bar._accentPen = CreateTrackPen(brush);
        (bar._waveFillBrush, bar._waveBackFillBrush, bar._crestHighlightPen) = CreateGlassWaveResources(brush);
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

        var crestPen = new Pen(crestBrush, 1.45)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        crestPen.Freeze();

        return (front, back, crestPen);
    }

    private static void OnTrackBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (WavySeekBar)d;
        bar._trackPen = CreateTrackPen((e.NewValue as Brush) ?? DefaultTrackBrush);
    }

    private static Pen CreateTrackPen(Brush brush)
    {
        var pen = new Pen(brush, TrackThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        if (brush.IsFrozen)
        {
            pen.Freeze();
        }
        return pen;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
