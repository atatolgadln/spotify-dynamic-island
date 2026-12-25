using System;
using System.Windows;
using System.Windows.Media;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Controls;

/// <summary>
/// Shared audio-reactive DSP smoothing, history ring buffer, and aurora
/// <see cref="StreamGeometry"/> builder used by <see cref="WavySeekBar"/>
/// and <see cref="MiniWaveEqualizer"/>.
/// </summary>
internal sealed class AuroraWaveEngine
{
    public const int DefaultFps = 60;
    public const int MinFps = 12;
    public const int MaxFps = 240;
    public const double SettledEnergyThreshold = 0.006;

    private readonly AudioMeterService _audioMeter;
    private readonly double[] _history;
    private readonly double _waveSampleStep;
    private readonly double _archExponent;
    private readonly double _historyBase;
    private readonly double _historyWeight;

    private int _historyHead;
    private double _envMin = 0.0;
    private double _envMax = 0.25;
    private double _avgLevel = 0.0;

    private double _phase;
    private double _energy; // 0..1 smoothed aurora energy (drives wave height)
    private double _swell;  // 0..1 smoothed slow swell modulation

    // Frame-rate independence: elapsed seconds since the previous tick, scaled to
    // the 60 FPS reference step all the tuned smoothing constants were authored against.
    private long _lastTickTicks;

    // Per-layer frequency drivers (Bass/Beat -> back, Mid/Level -> middle, High/Beat -> front)
    private double _driveBack;   // layer 1 (deep): bass + beat
    private double _driveMid;    // layer 2 (warm): mid + level
    private double _driveFront;  // layer 3 (highlight): high + beat

    public AuroraWaveEngine(
        int historySize,
        double waveSampleStep,
        double archExponent,
        double historyBase,
        double historyWeight,
        AudioMeterService? audioMeter = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(historySize, 2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(waveSampleStep, 0.0);

        _history = new double[historySize];
        _waveSampleStep = waveSampleStep;
        _archExponent = archExponent;
        _historyBase = historyBase;
        _historyWeight = historyWeight;
        _audioMeter = audioMeter ?? AudioMeterService.Shared;
    }

    public double Energy => _energy;
    public double DriveBack => _driveBack;
    public double DriveMid => _driveMid;
    public double DriveFront => _driveFront;
    public bool IsSettled => _energy < SettledEnergyThreshold;

    public void ResetClock()
    {
        _lastTickTicks = 0;
    }

    public void ResetEnergy(bool resetClock = true)
    {
        _energy = 0.0;
        _swell = 0.0;
        if (resetClock)
        {
            _lastTickTicks = 0;
        }
    }

    /// <summary>
    /// Advances the audio-reactive DSP state by one frame-rate independent tick.
    /// Returns <see langword="true"/> while animation should continue, or <see langword="false"/>
    /// once paused energy has smoothly collapsed to zero.
    /// </summary>
    public bool Step(bool isPlaying)
    {
        // Frame-rate independent time step: the timer may run at 30, 60 or 120 FPS.
        long nowTicks = Environment.TickCount64;
        double dt = _lastTickTicks == 0 ? 1.0 / 60.0 : Math.Clamp((nowTicks - _lastTickTicks) / 1000.0, 0.001, 0.1);
        _lastTickTicks = nowTicks;
        double dtScale = dt * 60.0;

        if (isPlaying)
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
                _envMax = Math.Max(0.10, _envMax * Math.Pow(0.96, dtScale));
                _envMin *= Math.Pow(0.92, dtScale);
                _avgLevel *= Math.Pow(0.85, dtScale);
            }
            else
            {
                // Adaptive loudness window (tracks both quiet and loud tracks without pinning).
                double rise = Ramp(0.15, dtScale);
                double fall = Math.Max(0.05, _envMax + (level - _envMax) * Ramp(0.015, dtScale));
                _envMax = level > _envMax ? _envMax + (level - _envMax) * rise : fall;
                _envMin = level < _envMin ? level : _envMin + (level - _envMin) * Ramp(0.03, dtScale);
                double span = Math.Max(0.03, _envMax - _envMin);
                double raw = Math.Clamp((level - _envMin) / span, 0.0, 1.0);
                // Soft log-like curve so quiet audio stays visible while loud audio keeps headroom.
                normalized = Math.Pow(raw, 0.72);
                _avgLevel += (level - _avgLevel) * Ramp(0.08, dtScale);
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
            double lerp = targetEnergy > _energy ? Ramp(0.55, dtScale) : Ramp(0.22, dtScale);
            _energy += (targetEnergy - _energy) * lerp;

            // Per-layer frequency drives with headroom (capped smoothly so layers stay distinct).
            double driveBase = level < 0.0025 ? 0.0 : 0.14;
            _driveBack += (Math.Clamp(driveBase + (0.42 * bass) + (0.55 * beat), 0.0, 1.0) - _driveBack) * lerp;
            _driveMid += (Math.Clamp(driveBase + (0.45 * mid) + (0.35 * normalized), 0.0, 1.0) - _driveMid) * lerp;
            _driveFront += (Math.Clamp(driveBase + (0.45 * high) + (0.50 * transient), 0.0, 1.0) - _driveFront) * lerp;

            // Slow swell modulation (0..1) for organic phase speed.
            _swell += (normalized - _swell) * Ramp(0.10, dtScale);

            _historyHead = (_historyHead + 1) % _history.Length;
            _history[_historyHead] = Math.Clamp(_energy, 0.0, 1.0);

            _phase += (0.052 + (_swell * 0.070)) * dtScale;
        }
        else
        {
            // Smooth energy collapse to a flat baseline when paused.
            _energy += (0.0 - _energy) * Ramp(0.14, dtScale);
            _swell += (0.0 - _swell) * Ramp(0.14, dtScale);
            _driveBack += (0.0 - _driveBack) * Ramp(0.20, dtScale);
            _driveMid += (0.0 - _driveMid) * Ramp(0.20, dtScale);
            _driveFront += (0.0 - _driveFront) * Ramp(0.20, dtScale);
            _historyHead = (_historyHead + 1) % _history.Length;
            _history[_historyHead] = Math.Clamp(_energy, 0.0, 1.0);
            _phase += 0.022 * dtScale;

            if (_energy < SettledEnergyThreshold)
            {
                _energy = 0.0;
                _swell = 0.0;
                Array.Clear(_history);
                return false;
            }
        }

        if (_phase > Math.PI * 400.0)
        {
            _phase %= Math.PI * 2.0;
        }

        return true;
    }

    public StreamGeometry BuildAuroraGeometry(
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

            for (double x = x0 + _waveSampleStep; x < x1; x += _waveSampleStep)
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
    public double SampleAuroraCrest(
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
        double arch = Math.Pow(Math.Sin(Math.PI * tc), _archExponent);
        // Mild endpoint taper so the very tips stay smooth even on very short bars.
        double edge = SmoothStep(0.0, 0.06, tc) * SmoothStep(0.0, 0.06, 1.0 - tc);
        double envelope = arch * (0.55 + 0.45 * edge);

        // Traveling low-frequency swell: only ~1-3 broad hills across the played width.
        double waveAAngle = (tc * Math.PI * 2.0 * cyclesA) - (_phase * phaseSpeed) + phaseOffset;
        double waveBAngle = (tc * Math.PI * 2.0 * cyclesB) - (_phase * phaseSpeed * 1.27) + (phaseOffset * 1.6);
        double swell = 0.68 + 0.32 * ((0.64 * Math.Sin(waveAAngle)) + (0.36 * Math.Sin(waveBAngle)));

        // Gentle spatial breathing so the wave never freezes into a static ripple.
        double breathing = 0.92 + (0.08 * Math.Sin((_phase * 0.8) + (tc * Math.PI * 2.0) + (swellBias * 3.0)));

        // Per-position audio history modulation so the aurora shape visibly carries the song's rhythm.
        double historyMod = _historyBase + (_historyWeight * SampleHistory(tc));

        double lift = amp * envelope * Math.Max(0.20, swell) * breathing * historyMod;
        if (lift < 0.0)
        {
            lift = 0.0;
        }

        const double minY = 0.5;
        return Math.Max(minY, baselineTopY - lift);
    }

    public double SampleHistory(double t)
    {
        // Reads the smoothed energy history from the thumb end backwards, spatially keyed by t.
        int size = _history.Length;
        double age = (1.0 - t) * (size - 1);
        int idx0 = (int)age;
        if (idx0 >= size - 1)
        {
            idx0 = size - 2;
        }
        double frac = age - idx0;
        int ring0 = (_historyHead - idx0 + size * 2) % size;
        int ring1 = (_historyHead - (idx0 + 1) + size * 2) % size;
        return _history[ring0] + (_history[ring1] - _history[ring0]) * frac;
    }

    public static double SmoothStep(double edge0, double edge1, double x)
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
    public static double Ramp(double stepAt60, double scale)
    {
        if (scale <= 0.0)
        {
            return 0.0;
        }

        return 1.0 - Math.Pow(1.0 - Math.Clamp(stepAt60, 0.0, 0.999999), scale);
    }

    public static int CoerceFps(int fps)
    {
        if (fps <= 0)
        {
            fps = DefaultFps;
        }
        return Math.Clamp(fps, MinFps, MaxFps);
    }

    public static TimeSpan FpsToInterval(int fps)
    {
        if (fps <= 0)
        {
            fps = DefaultFps;
        }
        // Round to the nearest millisecond; minimum 1 ms.
        int ms = Math.Clamp((int)Math.Round(1000.0 / fps), 1, 1000);
        return TimeSpan.FromMilliseconds(ms);
    }

    public static Color ResolveColor(Brush brush, Color fallback)
    {
        if (brush is SolidColorBrush scb)
        {
            return scb.Color;
        }
        if (brush is GradientBrush gb && gb.GradientStops.Count > 0)
        {
            return gb.GradientStops[gb.GradientStops.Count / 2].Color;
        }
        return fallback;
    }

    public static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
