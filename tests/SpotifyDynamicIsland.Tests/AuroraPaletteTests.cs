using System.Windows.Media;
using Xunit;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Tests;

public class AuroraPaletteTests
{
    [Fact]
    public void FromSingleAccent_KeepsAccentAndNotDarkMidLayer()
    {
        var p = AuroraPalette.FromSingleAccent(AuroraPalette.DefaultAccentColor);
        Assert.Equal(Color.FromRgb(0x1D, 0xB9, 0x54), p.Accent);
        Assert.False(p.HasDarkMidLayer);
    }

    [Fact]
    public void FromSingleAccent_TransparentAccentFallsBackToDefault()
    {
        var p = AuroraPalette.FromSingleAccent(Color.FromArgb(0, 0, 0, 0));
        Assert.Equal(AuroraPalette.DefaultAccentColor, p.Accent);
        Assert.False(p.HasDarkMidLayer);
    }

    [Fact]
    public void ShiftLightness_DarkenWhiteAndLightenBlackProduceMidGray()
    {
        Assert.Equal(Color.FromRgb(128, 128, 128), AuroraPalette.ShiftLightness(Colors.White, -0.5));
        Assert.Equal(Color.FromRgb(128, 128, 128), AuroraPalette.ShiftLightness(Colors.Black, +0.5));
    }

    [Fact]
    public void ShiftLightness_ClampsAtBounds()
    {
        Assert.Equal(Colors.White, AuroraPalette.ShiftLightness(Colors.White, +2.0));
        Assert.Equal(Colors.Black, AuroraPalette.ShiftLightness(Colors.Black, -2.0));
    }

    [Fact]
    public void Blend_EndpointsAndMidpoint()
    {
        Assert.Equal(Colors.Red, AuroraPalette.Blend(Colors.Red, Colors.Blue, 0.0));
        Assert.Equal(Colors.Blue, AuroraPalette.Blend(Colors.Red, Colors.Blue, 1.0));
        Assert.Equal(Color.FromRgb(128, 0, 128), AuroraPalette.Blend(Colors.Red, Colors.Blue, 0.5));
    }

    [Fact]
    public void Blend_ClampsTOutsideUnitInterval()
    {
        Assert.Equal(Colors.Red, AuroraPalette.Blend(Colors.Red, Colors.Blue, -1.0));
        Assert.Equal(Colors.Blue, AuroraPalette.Blend(Colors.Red, Colors.Blue, 2.0));
    }

    [Fact]
    public void RgbToHsl_Primaries()
    {
        AuroraPalette.RgbToHsl(Color.FromRgb(255, 0, 0), out var h, out var s, out var l);
        Assert.Equal(0.0, h);
        Assert.Equal(1.0, s);
        Assert.Equal(0.5, l);

        AuroraPalette.RgbToHsl(Color.FromRgb(0, 255, 0), out h, out s, out l);
        Assert.Equal(120.0, h);
        Assert.Equal(1.0, s);
        Assert.Equal(0.5, l);

        AuroraPalette.RgbToHsl(Color.FromRgb(0, 0, 255), out h, out s, out l);
        Assert.Equal(240.0, h);
        Assert.Equal(1.0, s);
        Assert.Equal(0.5, l);
    }

    [Fact]
    public void RgbToHsl_GrayscaleHasZeroSaturation()
    {
        AuroraPalette.RgbToHsl(Colors.Gray, out var h, out var s, out var l);
        Assert.Equal(0.0, h);
        Assert.Equal(0.0, s);
        Assert.InRange(l, 0.49, 0.51);
    }

    [Fact]
    public void HslToRgb_RoundTripAndClamping()
    {
        // Fully desaturated -> gray regardless of hue.
        Assert.Equal(Color.FromRgb(128, 128, 128), AuroraPalette.HslToRgb(0, 0, 0.5));
        // Saturation clamped to [0, 1].
        Assert.Equal(Colors.Red, AuroraPalette.HslToRgb(0, 2.0, 0.5));
        Assert.Equal(Color.FromRgb(128, 128, 128), AuroraPalette.HslToRgb(0, -1.0, 0.5));
        // Lightness clamped to [0, 1].
        Assert.Equal(Colors.White, AuroraPalette.HslToRgb(0, 1.0, 2.0));
        Assert.Equal(Colors.Black, AuroraPalette.HslToRgb(0, 1.0, -1.0));
    }

    [Fact]
    public void GetThumbCoreColor_ReturnsLayer2ForNearWhiteMonochromeDarkMid()
    {
        var p = new AuroraPalette(Color.FromRgb(250, 250, 250), Colors.Blue, Colors.Green, Colors.Yellow, true);
        Assert.Equal(Colors.Green, p.GetThumbCoreColor());
    }

    [Fact]
    public void GetThumbCoreColor_ReturnsAccentOtherwise()
    {
        var p = new AuroraPalette(Colors.Red, Colors.Blue, Colors.Green, Colors.Yellow, false);
        Assert.Equal(Colors.Red, p.GetThumbCoreColor());
    }

    [Fact]
    public void GetThumbGlowColor_ReturnsLayer3ForDarkMidLayer2Otherwise()
    {
        var dark = new AuroraPalette(Colors.Red, Colors.Blue, Colors.Green, Colors.Yellow, true);
        Assert.Equal(Colors.Yellow, dark.GetThumbGlowColor());

        var bright = new AuroraPalette(Colors.Red, Colors.Blue, Colors.Green, Colors.Yellow, false);
        Assert.Equal(Colors.Green, bright.GetThumbGlowColor());
    }
}
