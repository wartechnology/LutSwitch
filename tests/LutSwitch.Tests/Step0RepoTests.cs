using LutSwitch.Core.Icc;

namespace LutSwitch.Tests;

public class Step0RepoTests
{
    [Fact]
    public void LicencesPresentes()
    {
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", File.ReadAllText(TestData.Path("LICENSE")));
        var tiers = File.ReadAllText(TestData.Path("THIRD_PARTY_NOTICES.md"));
        foreach (var nom in new[] { "MinHook", "colordwm", "novideo_srgb", "ArgyllCMS", "PresentMon" })
            Assert.Contains(nom, tiers);
    }

    [Fact]
    public void MoteurDwmDansLaSolution()
    {
        var sln = File.ReadAllText(TestData.Path("LutSwitch.sln"));
        Assert.Contains(@"native\lutdwm\lutdwm.vcxproj", sln);
        Assert.True(File.Exists(TestData.Path(@"native\lutdwm\dllmain.cpp")));
    }

    [DataFact(TestData.Icc, TestData.RefCube)]
    public void DonneesDeReferenceLisibles()
    {
        var icc = IccFile.Load(TestData.Path(TestData.Icc));
        Assert.True(icc.Has("A2B1"));
        var cube = CubeLut.Load(TestData.Path(TestData.RefCube));
        Assert.Equal(65, cube.Size);
    }
}
