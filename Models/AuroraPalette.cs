using System;
using System.Windows;
using System.Windows.Media;

namespace SpotifyDynamicIsland.Models;

/// <summary>
/// 3-layer aurora wave palette extracted directly from album art, plus a readable UI accent.
/// When <see cref="HasDarkMidLayer"/> is true (black-and-white or dark-dominated covers),
/// <see cref="Layer2"/> holds an obsidian/charcoal tone that carves high-contrast depth
/// across the luminous <see cref="Layer1"/> back aura, fronted by <see cref="Layer3"/>.
/// </summary>
public readonly record struct AuroraPalette(
    Color Accent,
    Color Layer1,
    Color Layer2,
    Color Layer3,
    bool HasDarkMidLayer)
{
    public static readonly Color DefaultAccentColor = Color.FromRgb(0x1D, 0xB9, 0x54);

    public static readonly AuroraPalette Default = FromSingleAccent(DefaultAccentColor);

    public static AuroraPalette FromSingleAccent(Color accent)
    {
        if (accent.A == 0)
        {
            accent = DefaultAccentColor;
        }

        RgbToHsl(accent, out double h, out double s, out double l);

        Color deep = HslToRgb(h, Math.Clamp(s * 1.18, 0.0, 1.0), Math.Clamp(l * 0.90, 0.0, 1.0));
        Color warm = HslToRgb(h + 22.0, Math.Clamp(s * 1.08, 0.0, 1.0), Math.Clamp(l + 0.14, 0.0, 0.82));
        Color highlight = HslToRgb(h + 8.0, Math.Clamp(s * 0.72, 0.0, 1.0), Math.Clamp(l + 0.34, 0.0, 0.93));

        return new AuroraPalette(accent, deep, warm, highlight, HasDarkMidLayer: false);
    }

    /// <summary>
    /// Builds frozen WPF brushes for the 3 aurora wave layers and horizontal played base pill.
    /// </summary>
    public (Brush layer1, Brush layer2, Brush layer3, Brush playedBase) CreateWaveBrushes()
    {
        Brush layer1;
        Brush layer2;
        Brush layer3;

        if (HasDarkMidLayer)
        {
            // Obsidian-Carve mode: luminous back aura -> high-opacity dark obsidian mid wave -> punchy front crest.
            layer1 = CreateVerticalGradient(
                Color.FromArgb(0xDE, Layer1.R, Layer1.G, Layer1.B), 0.0,
                Color.FromArgb(0x94, Layer1.R, Layer1.G, Layer1.B), 0.52,
                Color.FromArgb(0x3E, Layer1.R, Layer1.G, Layer1.B), 1.0);

            Color topSheen = ShiftLightness(Layer2, +0.11);
            Color deepBase = ShiftLightness(Layer2, -0.04);
            layer2 = CreateVerticalGradient(
                Color.FromArgb(0xF0, topSheen.R, topSheen.G, topSheen.B), 0.0,
                Color.FromArgb(0xE4, Layer2.R, Layer2.G, Layer2.B), 0.28,
                Color.FromArgb(0x88, deepBase.R, deepBase.G, deepBase.B), 1.0);

            layer3 = CreateVerticalGradient(
                Color.FromArgb(0xEC, Layer3.R, Layer3.G, Layer3.B), 0.0,
                Color.FromArgb(0x82, Layer3.R, Layer3.G, Layer3.B), 0.44,
                Color.FromArgb(0x16, Layer3.R, Layer3.G, Layer3.B), 1.0);
        }
        else
        {
            // Multi-color luminous aurora mode.
            layer1 = CreateVerticalGradient(
                Color.FromArgb(0xD4, Layer1.R, Layer1.G, Layer1.B), 0.0,
                Color.FromArgb(0x8A, Layer1.R, Layer1.G, Layer1.B), 0.52,
                Color.FromArgb(0x42, Layer1.R, Layer1.G, Layer1.B), 1.0);

            layer2 = CreateVerticalGradient(
                Color.FromArgb(0xDA, Layer2.R, Layer2.G, Layer2.B), 0.0,
                Color.FromArgb(0x82, Layer2.R, Layer2.G, Layer2.B), 0.52,
                Color.FromArgb(0x32, Layer2.R, Layer2.G, Layer2.B), 1.0);

            layer3 = CreateVerticalGradient(
                Color.FromArgb(0xC8, Layer3.R, Layer3.G, Layer3.B), 0.0,
                Color.FromArgb(0x62, Layer3.R, Layer3.G, Layer3.B), 0.52,
                Color.FromArgb(0x16, Layer3.R, Layer3.G, Layer3.B), 1.0);
        }

        // Two-tone horizontal progress baseline gliding from Layer1/Accent blend into Accent.
        Color baseStart = Blend(Layer1, Accent, 0.45);
        var playedBase = new LinearGradientBrush(
            Color.FromArgb(0xFF, baseStart.R, baseStart.G, baseStart.B),
            Color.FromArgb(0xFF, Accent.R, Accent.G, Accent.B),
            new Point(0, 0.5),
            new Point(1, 0.5));
        playedBase.Freeze();

        return (layer1, layer2, layer3, playedBase);
    }

    /// <summary>
    /// Chooses a crisp thumb core color for WavySeekBar: uses obsidian on near-white monochrome
    /// accents so the white outer ring stays razor-sharp instead of merging into the center.
    /// </summary>
    public Color GetThumbCoreColor()
    {
        RgbToHsl(Accent, out _, out double s, out double l);
        if (HasDarkMidLayer && l > 0.78 && s < 0.16)
        {
            return Layer2;
        }
        return Accent;
    }

    public Color GetThumbGlowColor()
    {
        return HasDarkMidLayer ? Layer3 : Layer2;
    }

    public static Color ShiftLightness(Color c, double deltaL)
    {
        RgbToHsl(c, out double h, out double s, out double l);
        return HslToRgb(h, s, Math.Clamp(l + deltaL, 0.0, 1.0));
    }

    public static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + ((b.R - a.R) * t)),
            (byte)Math.Round(a.G + ((b.G - a.G) * t)),
            (byte)Math.Round(a.B + ((b.B - a.B) * t)));
    }

    public static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        RgbToHsl(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out s, out l);
    }

    public static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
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

    public static Color HslToRgb(double h, double s, double l)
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

    private static LinearGradientBrush CreateVerticalGradient(
        Color top, double topOffset,
        Color mid, double midOffset,
        Color bottom, double bottomOffset)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(top, topOffset),
                new GradientStop(mid, midOffset),
                new GradientStop(bottom, bottomOffset),
            },
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }
}
