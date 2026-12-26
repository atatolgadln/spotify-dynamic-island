using System;

namespace SpotifyDynamicIsland.Services.Audio;

/// <summary>
/// Pure Radix-2 FFT and frequency-band splitting math used by
/// <see cref="Services.AudioMeterService"/>.
///
/// Stateless: all scratch buffers are supplied by the caller so the capture thread can
/// reuse its own arrays. No COM, no P/Invoke, no state — just the transform and band
/// binning that the equalizer needs.
/// </summary>
internal static class FftProcessor
{
    /// <summary>In-place Cooley-Tukey radix-2 FFT. <paramref name="n"/> must be a power of two.</summary>
    public static void Transform(double[] real, double[] imag, int n)
    {
        BitReversalPermute(real, imag, n);

        for (int size = 2; size <= n; size <<= 1)
        {
            double ang = (2.0 * Math.PI) / size;
            double wRe = Math.Cos(ang);
            double wIm = Math.Sin(ang);
            int half = size >> 1;

            for (int start = 0; start < n; start += size)
            {
                double curRe = 1.0;
                double curIm = 0.0;

                for (int k = 0; k < half; k++)
                {
                    int even = start + k;
                    int odd = even + half;

                    double tr = (real[odd] * curRe) - (imag[odd] * curIm);
                    double ti = (real[odd] * curIm) + (imag[odd] * curRe);

                    real[odd] = real[even] - tr;
                    imag[odd] = imag[even] - ti;
                    real[even] += tr;
                    imag[even] += ti;

                    double nextRe = (curRe * wRe) - (curIm * wIm);
                    curIm = (curRe * wIm) + (curIm * wRe);
                    curRe = nextRe;
                }
            }
        }
    }

    /// <summary>Bit-reversal permutation in place (decimation-in-time prep).</summary>
    public static void BitReversalPermute(double[] re, double[] im, int n)
    {
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;

            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
    }

    /// <summary>
    /// Bins FFT magnitudes (bins 1..highEnd) into Bass / Mid / High energy means.
    /// Bass: up to ~220 Hz, Mid: up to ~2 kHz, High: up to ~10 kHz (Nyquist clamped).
    /// </summary>
    public static void BandEnergies(double[] real, double[] imag, int sampleRate, int n,
        out double bassMean, out double midMean, out double highMean)
    {
        double binWidth = sampleRate / (double)n;
        int bassEnd = Math.Max(2, (int)Math.Round(220.0 / binWidth));
        int midEnd = Math.Max(bassEnd + 1, (int)Math.Round(2000.0 / binWidth));
        int highEnd = Math.Min((n / 2) - 1, (int)Math.Round(10000.0 / binWidth));

        double bassSum = 0, midSum = 0, highSum = 0;
        int bassCount = 0, midCount = 0, highCount = 0;
        double norm = 2.0 / n;

        for (int b = 1; b <= highEnd; b++)
        {
            double mag = Math.Sqrt((real[b] * real[b]) + (imag[b] * imag[b])) * norm;
            if (b <= bassEnd)
            {
                bassSum += mag;
                bassCount++;
            }
            else if (b <= midEnd)
            {
                midSum += mag;
                midCount++;
            }
            else
            {
                highSum += mag;
                highCount++;
            }
        }

        bassMean = bassCount > 0 ? bassSum / bassCount : 0.0;
        midMean = midCount > 0 ? midSum / midCount : 0.0;
        highMean = highCount > 0 ? highSum / highCount : 0.0;
    }

    /// <summary>Per-band adaptive auto-gain so bands stay vivid at any volume.</summary>
    public static float NormalizeBand(float val, ref float env, float minFloor)
    {
        if (val < minFloor * 0.15f)
        {
            env = Math.Max(minFloor, env * 0.985f);
            return 0f;
        }

        env = val > env ? env + (val - env) * 0.35f : Math.Max(minFloor, env * 0.992f);
        float norm = Math.Clamp(val / Math.Max(minFloor, env), 0f, 1f);
        return MathF.Pow(norm, 1.25f);
    }

    /// <summary>RMS level across a mono block.</summary>
    public static float ComputeRms(float[] mono)
    {
        double sum = 0;
        for (int i = 0; i < mono.Length; i++)
        {
            sum += (double)mono[i] * mono[i];
        }
        return mono.Length == 0 ? 0f : (float)Math.Sqrt(sum / mono.Length);
    }
}
