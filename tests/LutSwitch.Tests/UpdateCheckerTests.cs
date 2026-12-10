using LutSwitch.Core.Update;
using Xunit;

namespace LutSwitch.Tests;

public class UpdateCheckerTests
{
    [Fact]
    public void Versions_et_reponse_GitHub()
    {
        Assert.Equal(new Version(2, 1, 0), UpdateChecker.ParseTag("v2.1.0"));
        Assert.Equal(new Version(2, 1, 0), UpdateChecker.ParseTag("LutSwitch-2.1"));
        Assert.Null(UpdateChecker.ParseTag("latest"));
        var cur = new Version(2, 0, 0);
        var u = UpdateChecker.Parse("""{"tag_name":"v2.1.0","html_url":"https://github.com/o/r/releases/tag/v2.1.0","name":"LutSwitch 2.1"}""", cur);
        Assert.True(u.IsNewer);
        Assert.Equal("https://github.com/o/r/releases/tag/v2.1.0", u.Url);
        Assert.False(UpdateChecker.Parse("""{"tag_name":"v2.0.0"}""", cur).IsNewer);
        Assert.False(UpdateChecker.Parse("""{"tag_name":"v1.9.9"}""", cur).IsNewer);
        Assert.ThrowsAsync<ArgumentException>(() => UpdateChecker.CheckAsync("pas un dépôt", cur));
    }
}

public class DwmStatusFlipsTests
{
    [Xunit.Fact]
    public void Statut_lit_le_nombre_de_hooks_de_flip()
    {
        Xunit.Assert.Equal(0, LutSwitch.Core.Dwm.DwmIpc.ParseStatus("OK version=2.0.1 composition=1 luts=1 overlay=5 flips=0")!.FlipHooks);
        Xunit.Assert.Equal(-1, LutSwitch.Core.Dwm.DwmIpc.ParseStatus("OK version=2.0.0 composition=1 luts=1 overlay=5")!.FlipHooks);
    }
}
public class ScreenCompositionTests
{
    [Xunit.Fact]
    public void Nom_de_LUT_porte_la_composition_par_ecran()
    {
        Xunit.Assert.Equal("0_0.cube", new LutSwitch.Core.Modes.DwmLutAssignment(0, 0, false, "a.cube").StagedName);
        Xunit.Assert.Equal("2560_0_force.cube", new LutSwitch.Core.Modes.DwmLutAssignment(2560, 0, false, "a.cube", LutSwitch.Core.Modes.ScreenComposition.Force).StagedName);
        Xunit.Assert.Equal("-1920_0_hdr_desk.cube", new LutSwitch.Core.Modes.DwmLutAssignment(-1920, 0, true, "a.cube", LutSwitch.Core.Modes.ScreenComposition.Desk).StagedName);
        Xunit.Assert.Equal(LutSwitch.Core.Modes.ScreenComposition.Force, new LutSwitch.Core.ScreenLut { Mode = "force" }.Composition);
        Xunit.Assert.Equal(LutSwitch.Core.Modes.ScreenComposition.Global, new LutSwitch.Core.ScreenLut { Mode = "follow" }.Composition);
    }
}

public class DwmReloadIpcTests
{
    [Fact]
    public void Reponse_RELOAD_et_generation()
    {
        Assert.Equal((3, true), LutSwitch.Core.Dwm.DwmIpc.ParseReload("OK reload=3 applied=1"));
        Assert.Equal((0, false), LutSwitch.Core.Dwm.DwmIpc.ParseReload("OK reload=0 applied=0"));
        Assert.Null(LutSwitch.Core.Dwm.DwmIpc.ParseReload("ERR rechargement indisponible"));
        Assert.Null(LutSwitch.Core.Dwm.DwmIpc.ParseReload(null));
        Assert.Equal(7, LutSwitch.Core.Dwm.DwmIpc.ParseStatus("OK version=2.2.0 composition=0 luts=2 overlay=5 flips=0 gen=7")!.Generation);
        Assert.Equal(-1, LutSwitch.Core.Dwm.DwmIpc.ParseStatus("OK version=2.1.3 composition=0 luts=2 overlay=5 flips=0")!.Generation);
    }
}
