using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Storage.Streams;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Services;

public sealed partial class MediaService
{
    private readonly record struct ColorCluster(
        int Bin,
        double Score,
        double Share,
        double R,
        double G,
        double B,
        double DarkR,
        double DarkG,
        double DarkB,
        double DarkWeight,
        double BrightR,
        double BrightG,
        double BrightB,
        double BrightWeight);

    private static async Task<(BitmapImage? image, AuroraPalette palette)> LoadAlbumArtAsync(IRandomAccessStreamReference source)
    {
        using var stream = await source.OpenReadAsync();
        if (stream.Size > MaxArtworkBytes)
        {
            return (null, AuroraPalette.Default);
        }

        using var memory = new MemoryStream();
        using var readStream = stream.AsStreamForRead();
        var chunk = new byte[16 * 1024];
        int totalRead = 0;
        int read;
        while ((read = await readStream.ReadAsync(chunk)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxArtworkBytes)
            {
                return (null, AuroraPalette.Default);
            }
            memory.Write(chunk, 0, read);
        }
        memory.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 256;
        image.StreamSource = memory;
        image.EndInit();
        image.Freeze();

        var palette = ExtractAuroraPalette(image);
        return (image, palette);
    }

    /// <summary>
    /// Extracts a 3-layer aurora palette + readable UI accent directly from the album art.
    /// Uses true chroma (<c>max - min</c>) and 1-pixel spatial coherence so tiny focal accents
    /// (e.g. red eyes on a black-and-white cover) survive while JPEG chroma noise is rejected,
    /// and black-and-white / dark-dominated covers get an obsidian-carve 3-wave contrast palette.
    /// </summary>
    private static AuroraPalette ExtractAuroraPalette(BitmapImage image)
    {
        try
        {
            BitmapSource source = (image.Format == PixelFormats.Bgra32 ||
                                   image.Format == PixelFormats.Pbgra32 ||
                                   image.Format == PixelFormats.Bgr32)
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return AuroraPalette.Default;
            }

            int stride = width * 4;
            var pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);

            const int HueBins = 36; // 10 degrees per bin
            var binScore = new double[HueBins];
            var binCount = new int[HueBins];
            var binR = new double[HueBins];
            var binG = new double[HueBins];
            var binB = new double[HueBins];
            var darkSubW = new double[HueBins];
            var darkSubR = new double[HueBins];
            var darkSubG = new double[HueBins];
            var darkSubB = new double[HueBins];
            var brightSubW = new double[HueBins];
            var brightSubR = new double[HueBins];
            var brightSubG = new double[HueBins];
            var brightSubB = new double[HueBins];

            var mutedScore = new double[HueBins];
            var mutedCountArr = new int[HueBins];
            var mutedR = new double[HueBins];
            var mutedG = new double[HueBins];
            var mutedB = new double[HueBins];

            var vividScore = new double[HueBins];
            var vividCountArr = new int[HueBins];
            var vividR = new double[HueBins];
            var vividG = new double[HueBins];
            var vividB = new double[HueBins];

            int opaqueCount = 0;
            int darkCount = 0;
            int lightCount = 0;
            int mutedTotalCount = 0;

            double avgR = 0.0, avgG = 0.0, avgB = 0.0;
            double darkW = 0.0, darkR = 0.0, darkG = 0.0, darkB = 0.0;
            double lightW = 0.0, lightR = 0.0, lightG = 0.0, lightB = 0.0;

            // 2D 128x128 grid scan (step 2 in both axes avoids 1D stride vertical aliasing).
            for (int y = 0; y < height; y += 2)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < width; x += 2)
                {
                    int idx = rowOffset + (x * 4);
                    if (pixels[idx + 3] < 128)
                    {
                        continue;
                    }

                    double r = pixels[idx + 2] / 255.0;
                    double g = pixels[idx + 1] / 255.0;
                    double b = pixels[idx] / 255.0;

                    opaqueCount++;
                    avgR += r;
                    avgG += g;
                    avgB += b;

                    double max = Math.Max(r, Math.Max(g, b));
                    double min = Math.Min(r, Math.Min(g, b));
                    double chroma = max - min;
                    double v = max;
                    double s = max > 1e-4 ? chroma / max : 0.0;
                    double lum = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);

                    // 1) Dark / Obsidian neutral bucket
                    if (lum < 0.16 || v < 0.18)
                    {
                        darkCount++;
                        double dw = lum >= 0.03 ? 1.5 : 0.6;
                        darkW += dw;
                        darkR += r * dw;
                        darkG += g * dw;
                        darkB += b * dw;
                    }

                    // 2) Light / Chalk neutral bucket
                    if ((chroma < 0.12 && v >= 0.60) || (s < 0.15 && v >= 0.75))
                    {
                        lightCount++;
                        double lw = v * v;
                        lightW += lw;
                        lightR += r * lw;
                        lightG += g * lw;
                        lightB += b * lw;
                    }

                    if (chroma < 0.045)
                    {
                        continue;
                    }

                    double hue = ComputeHue(r, g, b, max, chroma);
                    int bin = (int)(hue / 10.0) % HueBins;

                    // 3) Standard chromatic pass (gated on true chroma, not HSV S alone)
                    if (v >= 0.16 && chroma >= 0.10 && s >= 0.16 && !(v > 0.94 && s < 0.18))
                    {
                        double lumFactor = 1.0 - (Math.Abs((2.0 * lum) - 1.03) * 0.55);
                        double w = Math.Pow(chroma, 1.15) * (0.35 + (0.65 * Math.Clamp(lumFactor, 0.0, 1.0)));

                        binScore[bin] += w;
                        binCount[bin]++;
                        binR[bin] += r * w;
                        binG[bin] += g * w;
                        binB[bin] += b * w;

                        if (lum < 0.48)
                        {
                            darkSubW[bin] += w;
                            darkSubR[bin] += r * w;
                            darkSubG[bin] += g * w;
                            darkSubB[bin] += b * w;
                        }
                        else
                        {
                            brightSubW[bin] += w;
                            brightSubR[bin] += r * w;
                            brightSubG[bin] += g * w;
                            brightSubB[bin] += b * w;
                        }
                    }
                    else if (chroma >= 0.045 && v >= 0.22)
                    {
                        double w = chroma * (0.30 + (0.70 * v));
                        mutedScore[bin] += w;
                        mutedCountArr[bin]++;
                        mutedR[bin] += r * w;
                        mutedG[bin] += g * w;
                        mutedB[bin] += b * w;
                        mutedTotalCount++;
                    }

                    // 4) Coherent micro-accent detector (catches ~0.10%-1.5% focal accents like red eyes)
                    if (chroma >= 0.34 && s >= 0.48 && v >= 0.30)
                    {
                        bool coherent = false;
                        if (x + 1 < width)
                        {
                            int nIdx = idx + 4;
                            if (pixels[nIdx + 3] >= 128 && PixelChroma(pixels, nIdx) >= 0.25)
                            {
                                coherent = true;
                            }
                        }
                        if (!coherent && y + 1 < height)
                        {
                            int nIdx = idx + stride;
                            if (pixels[nIdx + 3] >= 128 && PixelChroma(pixels, nIdx) >= 0.25)
                            {
                                coherent = true;
                            }
                        }

                        if (coherent)
                        {
                            double vw = (chroma * chroma) * (0.40 + (0.60 * v));
                            vividScore[bin] += vw;
                            vividCountArr[bin]++;
                            vividR[bin] += r * vw;
                            vividG[bin] += g * vw;
                            vividB[bin] += b * vw;
                        }
                    }
                }
            }

            if (opaqueCount == 0)
            {
                return AuroraPalette.Default;
            }

            double darkRatio = darkCount / (double)opaqueCount;
            double lightRatio = lightCount / (double)opaqueCount;

            // ---- Step B: Circular 3-bin peak extraction with ±30° non-maximum suppression ----
            var clusters = new List<ColorCluster>(3);
            var suppressed = new bool[HueBins];

            int minStdPixels = Math.Max(8, (int)(opaqueCount * 0.012));
            double primaryScore = 0.0;

            for (int pick = 0; pick < 3; pick++)
            {
                if (!TryFindBestHueCluster(
                    binScore, binCount, binR, binG, binB,
                    darkSubW, darkSubR, darkSubG, darkSubB,
                    brightSubW, brightSubR, brightSubG, brightSubB,
                    suppressed, opaqueCount, minStdPixels,
                    pick == 0 ? 0.0 : primaryScore * 0.07,
                    out ColorCluster cluster))
                {
                    break;
                }

                if (pick == 0)
                {
                    primaryScore = cluster.Score;
                }

                clusters.Add(cluster);
                SuppressAround(suppressed, cluster.Bin, radius: 3);
            }

            // Promote a coherent micro-accent (e.g. red eyes on For All The Dogs) if not already picked.
            if (clusters.Count < 3)
            {
                double totalVividScore = 0.0;
                for (int i = 0; i < HueBins; i++)
                {
                    totalVividScore += vividScore[i];
                }

                int minVividPixels = Math.Max(14, (int)(opaqueCount * 0.0010));
                if (totalVividScore > 0.0 &&
                    TryFindBestHueCluster(
                        vividScore, vividCountArr, vividR, vividG, vividB,
                        null, null, null, null, null, null, null, null,
                        suppressed, opaqueCount, minVividPixels, 0.0,
                        out ColorCluster micro))
                {
                    // Confirm the vivid pixels form a concentrated focal feature (>= 55% of all vivid score).
                    if (micro.Score >= totalVividScore * 0.55)
                    {
                        clusters.Add(micro);
                        SuppressAround(suppressed, micro.Bin, radius: 3);
                    }
                }
            }

            // Muted / pastel fallback when no vivid/standard chromatic clusters exist at all.
            bool fromMuted = false;
            if (clusters.Count == 0 && mutedTotalCount >= Math.Max(24, (int)(opaqueCount * 0.06)))
            {
                var mutedSuppressed = new bool[HueBins];
                int minMutedPixels = Math.Max(16, (int)(opaqueCount * 0.025));
                if (TryFindBestHueCluster(
                    mutedScore, mutedCountArr, mutedR, mutedG, mutedB,
                    null, null, null, null, null, null, null, null,
                    mutedSuppressed, opaqueCount, minMutedPixels, 0.0,
                    out ColorCluster mutedCluster))
                {
                    clusters.Add(mutedCluster);
                    fromMuted = true;
                }
            }

            // ---- Step C: Map extracted clusters + neutrals into 3 wave roles ----
            avgR /= opaqueCount;
            avgG /= opaqueCount;
            avgB /= opaqueCount;
            AuroraPalette.RgbToHsl(avgR, avgG, avgB, out double avgH, out double avgS, out _);

            Color lightNeutral = lightW > 0.0
                ? NormalizeNeutralLight(lightR / lightW, lightG / lightW, lightB / lightW)
                : AuroraPalette.HslToRgb(avgH, Math.Min(avgS, 0.08), 0.84);

            Color darkNeutral = darkW > 0.0
                ? NormalizeNeutralDark(darkR / darkW, darkG / darkW, darkB / darkW)
                : AuroraPalette.HslToRgb(avgH, Math.Min(avgS, 0.06), 0.11);

            // Case 1: Pure Monochrome / B&W cover (e.g. Push Ups)
            if (clusters.Count == 0)
            {
                double tintS = Math.Min(avgS, 0.09);
                Color backSilver = AuroraPalette.HslToRgb(avgH, tintS, 0.74);
                Color midObsidian = AuroraPalette.HslToRgb(avgH, Math.Min(tintS, 0.06), 0.10);
                Color frontWhite = AuroraPalette.HslToRgb(avgH, tintS * 0.30, 0.96);
                Color accentSilver = AuroraPalette.HslToRgb(avgH, tintS * 0.40, 0.90);
                return new AuroraPalette(accentSilver, backSilver, midObsidian, frontWhite, HasDarkMidLayer: true);
            }

            // Case 2: Dark / B&W dominated cover + single vivid accent (e.g. For All The Dogs)
            if (clusters.Count == 1 && !fromMuted &&
                (darkRatio >= 0.38 || (darkRatio >= 0.15 && (darkRatio + lightRatio) >= 0.75 && clusters[0].Share < 0.18)))
            {
                Color vivid = BoostVivid(clusters[0].R, clusters[0].G, clusters[0].B, minS: 0.60, minL: 0.52, maxL: 0.64);
                AuroraPalette.RgbToHsl(vivid, out double vh, out double vs, out _);

                if (lightRatio >= 0.04)
                {
                    // Has white/cream artwork (e.g. FATD chalk sketch + black backdrop + red eyes)
                    return new AuroraPalette(
                        Accent: vivid,
                        Layer1: lightNeutral,
                        Layer2: darkNeutral,
                        Layer3: vivid,
                        HasDarkMidLayer: true);
                }

                // Pure black + neon/vivid logo without white
                Color deepBack = AuroraPalette.HslToRgb(vh, Math.Clamp(vs * 1.05, 0.55, 1.0), 0.46);
                Color tintedObsidian = AuroraPalette.HslToRgb(vh, 0.18, 0.10);
                Color brightFront = AuroraPalette.HslToRgb(vh, Math.Clamp(vs * 0.85, 0.45, 0.95), 0.74);
                return new AuroraPalette(
                    Accent: vivid,
                    Layer1: deepBack,
                    Layer2: tintedObsidian,
                    Layer3: brightFront,
                    HasDarkMidLayer: true);
            }

            // Case 3: Rich Multi-Color cover (2 or 3 distinct chromatic clusters)
            if (clusters.Count >= 2)
            {
                // Pick UI Accent: best combination of prominence and saturation.
                ColorCluster accentCluster = clusters[0];
                double bestAccentMetric = -1.0;
                foreach (var cl in clusters)
                {
                    AuroraPalette.RgbToHsl(cl.R, cl.G, cl.B, out _, out double cs, out _);
                    double metric = cl.Score * (0.45 + (0.55 * cs));
                    if (metric > bestAccentMetric)
                    {
                        bestAccentMetric = metric;
                        accentCluster = cl;
                    }
                }

                Color uiAccent = NormalizeChromatic(accentCluster.R, accentCluster.G, accentCluster.B, 0.45, 1.0, 0.50, 0.72);

                // Majority black cover + 2 smaller accents -> Obsidian-Carve with both cover accents.
                if (clusters.Count == 2 && darkRatio >= 0.52 && lightRatio < 0.07)
                {
                    Color c0 = NormalizeChromatic(clusters[0].R, clusters[0].G, clusters[0].B, 0.48, 1.0, 0.52, 0.74);
                    Color c1 = NormalizeChromatic(clusters[1].R, clusters[1].G, clusters[1].B, 0.52, 1.0, 0.54, 0.78);
                    AuroraPalette.RgbToHsl(c0, out _, out _, out double l0);
                    AuroraPalette.RgbToHsl(c1, out _, out _, out double l1);
                    Color backC = l0 >= l1 ? c0 : c1;
                    Color frontC = l0 >= l1 ? c1 : c0;
                    return new AuroraPalette(uiAccent, backC, darkNeutral, frontC, HasDarkMidLayer: true);
                }

                Color colA = ColorFromUnitRgb(clusters[0].R, clusters[0].G, clusters[0].B);
                Color colB = ColorFromUnitRgb(clusters[1].R, clusters[1].G, clusters[1].B);
                Color colC;

                if (clusters.Count >= 3)
                {
                    colC = ColorFromUnitRgb(clusters[2].R, clusters[2].G, clusters[2].B);
                }
                else if (lightRatio >= 0.07)
                {
                    colC = NormalizeNeutralLight(
                        lightW > 0 ? lightR / lightW : avgR,
                        lightW > 0 ? lightG / lightW : avgG,
                        lightW > 0 ? lightB / lightW : avgB,
                        minL: 0.84, maxL: 0.93);
                }
                else
                {
                    // Derive highlight from the brighter cluster's bright sub-bucket (no arbitrary hue shift).
                    AuroraPalette.RgbToHsl(colA, out _, out _, out double la);
                    AuroraPalette.RgbToHsl(colB, out _, out _, out double lb);
                    ColorCluster brighter = la >= lb ? clusters[0] : clusters[1];
                    if (brighter.BrightWeight > 0.0)
                    {
                        colC = NormalizeChromatic(
                            brighter.BrightR / brighter.BrightWeight,
                            brighter.BrightG / brighter.BrightWeight,
                            brighter.BrightB / brighter.BrightWeight,
                            0.35, 0.85, 0.74, 0.90);
                    }
                    else
                    {
                        AuroraPalette.RgbToHsl(brighter.R, brighter.G, brighter.B, out double bh, out double bs, out _);
                        colC = AuroraPalette.HslToRgb(bh, Math.Clamp(bs * 0.80, 0.25, 0.85), 0.82);
                    }
                }

                // Sort the 3 colors by lightness ascending: deepest back -> mid -> brightest front.
                var trio = new[] { colA, colB, colC };
                Array.Sort(trio, (a, b) =>
                {
                    AuroraPalette.RgbToHsl(a, out _, out _, out double la);
                    AuroraPalette.RgbToHsl(b, out _, out _, out double lb);
                    return la.CompareTo(lb);
                });

                Color layer1 = NormalizeLayer(trio[0], satScale: 1.08, minL: 0.38, maxL: 0.60);
                Color layer2 = NormalizeLayer(trio[1], satScale: 1.05, minL: 0.50, maxL: 0.74);
                Color layer3 = NormalizeLayer(trio[2], satScale: 0.95, minL: 0.68, maxL: 0.93);

                return new AuroraPalette(uiAccent, layer1, layer2, layer3, HasDarkMidLayer: false);
            }

            // Case 4: Single-Hue Chromatic or Pastel Cover
            ColorCluster single = clusters[0];
            AuroraPalette.RgbToHsl(single.R, single.G, single.B, out double sh, out double ss, out double sl);

            if (fromMuted)
            {
                double mutS = Math.Clamp(ss * 1.35, 0.18, 0.45);
                Color accent = AuroraPalette.HslToRgb(sh, mutS, Math.Clamp(sl, 0.58, 0.76));
                Color l1 = AuroraPalette.HslToRgb(sh, Math.Clamp(mutS * 1.10, 0.18, 0.50), 0.46);
                Color l2 = AuroraPalette.HslToRgb(sh + 10.0, mutS, 0.64);
                Color l3 = lightRatio >= 0.12
                    ? lightNeutral
                    : AuroraPalette.HslToRgb(sh + 5.0, Math.Clamp(mutS * 0.70, 0.10, 0.35), 0.84);
                return new AuroraPalette(accent, l1, l2, l3, HasDarkMidLayer: false);
            }

            Color singleAccent = NormalizeChromatic(single.R, single.G, single.B, 0.45, 1.0, 0.52, 0.72);
            bool hasDistinctTones = single.DarkWeight > 0.0 && single.BrightWeight > 0.0;

            Color sLayer1 = single.DarkWeight > 0.0
                ? NormalizeChromatic(
                    single.DarkR / single.DarkWeight,
                    single.DarkG / single.DarkWeight,
                    single.DarkB / single.DarkWeight,
                    0.45, 1.0, 0.38, 0.54)
                : AuroraPalette.HslToRgb(sh, Math.Clamp(ss * 1.12, 0.45, 1.0), 0.44);

            Color sLayer2;
            if (hasDistinctTones)
            {
                sLayer2 = NormalizeChromatic(
                    single.BrightR / single.BrightWeight,
                    single.BrightG / single.BrightWeight,
                    single.BrightB / single.BrightWeight,
                    0.45, 1.0, 0.55, 0.72);
            }
            else
            {
                // Flat single-color cover (e.g. solid green): subtle +12 deg analogous lift.
                sLayer2 = AuroraPalette.HslToRgb(sh + 12.0, Math.Clamp(ss * 1.05, 0.45, 1.0), 0.64);
            }

            Color sLayer3 = lightRatio >= 0.12
                ? lightNeutral
                : AuroraPalette.HslToRgb(sh + 6.0, Math.Clamp(ss * 0.72, 0.30, 0.85), 0.84);

            return new AuroraPalette(singleAccent, sLayer1, sLayer2, sLayer3, HasDarkMidLayer: false);
        }
        catch
        {
            return AuroraPalette.Default;
        }
    }

    private static double PixelChroma(byte[] pixels, int idx)
    {
        double r = pixels[idx + 2] / 255.0;
        double g = pixels[idx + 1] / 255.0;
        double b = pixels[idx] / 255.0;
        return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
    }

    private static double ComputeHue(double r, double g, double b, double max, double chroma)
    {
        if (chroma <= 1e-5)
        {
            return 0.0;
        }

        double h;
        if (max == r)
        {
            h = 60.0 * (((g - b) / chroma) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / chroma) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / chroma) + 4.0);
        }

        if (h < 0.0) h += 360.0;
        if (h >= 360.0) h -= 360.0;
        return h;
    }

    private static bool TryFindBestHueCluster(
        double[] scores,
        int[] counts,
        double[] rSum,
        double[] gSum,
        double[] bSum,
        double[]? darkSubW,
        double[]? darkSubR,
        double[]? darkSubG,
        double[]? darkSubB,
        double[]? brightSubW,
        double[]? brightSubR,
        double[]? brightSubG,
        double[]? brightSubB,
        bool[] suppressed,
        int opaqueCount,
        int minPixels,
        double minScore,
        out ColorCluster cluster)
    {
        int bins = scores.Length;
        int bestBin = -1;
        double bestSmoothed = 0.0;

        for (int i = 0; i < bins; i++)
        {
            if (suppressed[i] || scores[i] <= 0.0)
            {
                continue;
            }

            int p = (i - 1 + bins) % bins;
            int n = (i + 1) % bins;
            int totalCount = counts[i] + (suppressed[p] ? 0 : counts[p]) + (suppressed[n] ? 0 : counts[n]);
            if (totalCount < minPixels)
            {
                continue;
            }

            double smoothed = scores[i]
                + (suppressed[p] ? 0.0 : scores[p] * 0.55)
                + (suppressed[n] ? 0.0 : scores[n] * 0.55);

            if (smoothed > bestSmoothed && smoothed >= minScore)
            {
                bestSmoothed = smoothed;
                bestBin = i;
            }
        }

        if (bestBin < 0)
        {
            cluster = default;
            return false;
        }

        int prev = (bestBin - 1 + bins) % bins;
        int next = (bestBin + 1) % bins;
        double wp = suppressed[prev] ? 0.0 : 0.55;
        double wn = suppressed[next] ? 0.0 : 0.55;

        double totalW = scores[bestBin] + (scores[prev] * wp) + (scores[next] * wn);
        if (totalW <= 0.0)
        {
            cluster = default;
            return false;
        }

        double avgR = (rSum[bestBin] + (rSum[prev] * wp) + (rSum[next] * wn)) / totalW;
        double avgG = (gSum[bestBin] + (gSum[prev] * wp) + (gSum[next] * wn)) / totalW;
        double avgB = (bSum[bestBin] + (bSum[prev] * wp) + (bSum[next] * wn)) / totalW;

        double dW = 0.0, dR = 0.0, dG = 0.0, dB = 0.0;
        if (darkSubW is not null && darkSubR is not null && darkSubG is not null && darkSubB is not null)
        {
            dW = darkSubW[bestBin] + (darkSubW[prev] * wp) + (darkSubW[next] * wn);
            dR = darkSubR[bestBin] + (darkSubR[prev] * wp) + (darkSubR[next] * wn);
            dG = darkSubG[bestBin] + (darkSubG[prev] * wp) + (darkSubG[next] * wn);
            dB = darkSubB[bestBin] + (darkSubB[prev] * wp) + (darkSubB[next] * wn);
        }

        double bW = 0.0, bR = 0.0, bG = 0.0, bB = 0.0;
        if (brightSubW is not null && brightSubR is not null && brightSubG is not null && brightSubB is not null)
        {
            bW = brightSubW[bestBin] + (brightSubW[prev] * wp) + (brightSubW[next] * wn);
            bR = brightSubR[bestBin] + (brightSubR[prev] * wp) + (brightSubR[next] * wn);
            bG = brightSubG[bestBin] + (brightSubG[prev] * wp) + (brightSubG[next] * wn);
            bB = brightSubB[bestBin] + (brightSubB[prev] * wp) + (brightSubB[next] * wn);
        }

        int clusterPixels = counts[bestBin]
            + (suppressed[prev] ? 0 : counts[prev])
            + (suppressed[next] ? 0 : counts[next]);

        cluster = new ColorCluster(
            bestBin,
            totalW,
            clusterPixels / (double)opaqueCount,
            avgR, avgG, avgB,
            dR, dG, dB, dW,
            bR, bG, bB, bW);
        return true;
    }

    private static void SuppressAround(bool[] suppressed, int center, int radius)
    {
        int n = suppressed.Length;
        for (int d = -radius; d <= radius; d++)
        {
            suppressed[(center + d + n) % n] = true;
        }
    }

    private static Color BoostVivid(double r, double g, double b, double minS, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(Math.Max(s, minS), 0.0, 1.0), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeChromatic(double r, double g, double b, double minS, double maxS, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(s, minS, maxS), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeLayer(Color c, double satScale, double minL, double maxL)
    {
        AuroraPalette.RgbToHsl(c, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Clamp(s * satScale, 0.0, 1.0), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeNeutralLight(double r, double g, double b, double minL = 0.78, double maxL = 0.88)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Min(s, 0.18), Math.Clamp(l, minL, maxL));
    }

    private static Color NormalizeNeutralDark(double r, double g, double b)
    {
        AuroraPalette.RgbToHsl(r, g, b, out double h, out double s, out double l);
        return AuroraPalette.HslToRgb(h, Math.Min(s, 0.14), Math.Clamp(l, 0.09, 0.13));
    }

    private static Color ColorFromUnitRgb(double r, double g, double b)
    {
        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255));
    }
}
