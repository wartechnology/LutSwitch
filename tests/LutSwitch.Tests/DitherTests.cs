using LutSwitch.Core;
using LutSwitch.Core.Nvidia;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>Tramage NVIDIA : options, affichage, comparaison (sans matériel).</summary>
public class DitherTests
{
    [Fact]
    public void Lecture_des_options()
    {
        Assert.Equal(DitherState.Enabled, DitherInfo.ParseState("on"));
        Assert.Equal(DitherState.Disabled, DitherInfo.ParseState("off"));
        Assert.Equal(DitherState.Default, DitherInfo.ParseState("default"));
        Assert.Equal(DitherBits.Bits10, DitherInfo.ParseBits(10));
        Assert.Equal(DitherMode.SpatialDynamic2x2, DitherInfo.ParseMode("spatial-dynamic-2x2"));
        Assert.Throws<ArgumentException>(() => DitherInfo.ParseBits(12));
        Assert.Null(new Settings().Dither);   // par défaut LutSwitch ne touche pas au tramage
    }

    [Fact]
    public void Etat_lu_sur_le_LG_le_10_12()
    {
        // relu sur le LG : 10 bits Temporal forcé (réglé par novideo_srgb), bits 6/8/10 et 5 modes possibles
        var lg = new DitherInfo(DitherState.Enabled, DitherBits.Bits10, DitherMode.Temporal, 0x7, 0x1F);
        Assert.Equal("10 bits Temporal (forcé)", lg.ToString());
        Assert.True(lg.Supports(DitherBits.Bits10) && lg.Supports(DitherMode.Temporal));
        Assert.True(NvDither.Matches(lg, DitherState.Enabled, DitherBits.Bits10, DitherMode.Temporal));
        Assert.False(NvDither.Matches(lg, DitherState.Enabled, DitherBits.Bits8, DitherMode.Temporal));
        Assert.Equal("désactivé (défaut du pilote)", new DitherInfo(DitherState.Default, 0, 0, 7, 0x1F).ToString());
        Assert.True(NvDither.Matches(new DitherInfo(DitherState.Disabled, DitherBits.Bits8, DitherMode.Temporal, 7, 0x1F), DitherState.Disabled, DitherBits.Bits10, DitherMode.SpatialDynamic));
    }
}
