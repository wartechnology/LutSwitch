using LutSwitch.Core.Color;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Patterns;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>Fond des mires : noir par défaut (OLED, pas d'ABL), comme HCFR / dispread -F.</summary>
public class PatternBackgroundTests
{
    [Fact]
    public void Fond_noir_par_defaut()
    {
        var s = new PatternSettings();
        Assert.Equal(BackgroundMode.Black, s.Background);
        Assert.Equal(0, Apl.BackgroundFor(new Patch("Gris 20%", Vec3.All(0.2), PatchKind.Gray), s));
        Assert.Equal("black", new LutSwitch.Core.CalibrationSettings().Background);
    }

    [Theory]
    [InlineData(null, BackgroundMode.Black, 0)]
    [InlineData("noir", BackgroundMode.Black, 0)]
    [InlineData("apl", BackgroundMode.ConstantApl, 0)]
    [InlineData("gray:0,1", BackgroundMode.FixedGray, 0.1)]
    public void Option_fond(string? s, BackgroundMode mode, double level)
    {
        var (m, l) = Apl.ParseBackground(s);
        Assert.Equal(mode, m);
        Assert.Equal(level, l, 9);
    }
}
