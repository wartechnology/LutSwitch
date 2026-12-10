using LutSwitch.Core;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>LUT par écran : par défaut, aucun autre écran que celui piloté n'est touché.</summary>
public class ScreenLutTests
{
    [Fact]
    public void Par_defaut_aucun_autre_ecran()
    {
        var s = new Settings();
        Assert.False(s.DwmEngine.KeepOtherMonitorsFromDwmLutGui);
        Assert.Empty(s.DwmEngine.Screens);
    }

    [Fact]
    public void Ecran_designe_par_nom_ou_GDI()
    {
        var l = new ScreenLut { Display = "C49" };
        Assert.True(l.Matches("C49HG9x", @"\\.\DISPLAY2"));
        Assert.False(l.Matches("Elgato Prom.", @"\\.\DISPLAY17"));
        Assert.True(new ScreenLut { Display = @"\\.\DISPLAY17" }.Matches("Elgato Prom.", @"\\.\DISPLAY17"));
        Assert.False(new ScreenLut().Matches("C49HG9x", @"\\.\DISPLAY2"));
    }
}
