using LutSwitch.Core;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>Lissage des ombres (option réversible contre le banding) : sans matériel.</summary>
public class ShadowSmoothingTests
{
    /// <summary>Base synthétique : degamma γ2,4, matrice identité, regamma γ1/2,4 avec une marche brutale vers les codes 20-24.</summary>
    static NvBase Kinked()
    {
        int n = NvBase.N;
        var deg = Enumerable.Range(0, n).Select(i => Math.Pow(i / (n - 1.0), 2.4)).ToArray();
        var reg = Enumerable.Range(0, n).Select(i => Math.Pow(i / (n - 1.0), 1 / 2.4)).ToArray();
        // code 22 → lin ≈ 0,0028 (index ≈ 2,9) : on abaisse les nœuds 1-2 (ombres écrasées puis remontée brutale)
        reg[1] *= 0.55; reg[2] *= 0.7;
        return new NvBase(new[] { deg, (double[])deg.Clone(), (double[])deg.Clone() }, new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 },
            new[] { reg, (double[])reg.Clone(), (double[])reg.Clone() });
    }

    [Fact]
    public void Lisse_les_marches_sans_toucher_au_reste()
    {
        var b = Kinked();
        string hash = b.Hash();
        double before = ShadowSmoothing.StepRatios(b).Take(64).Max();
        double prev = before;
        foreach (int lv in new[] { 1, 2, 3 })
        {
            var s = ShadowSmoothing.Apply(b, lv);
            double after = ShadowSmoothing.StepRatios(s).Take(64).Max();
            Assert.True(after < prev, $"niveau {lv} : ×{after:0.00} (avant ×{prev:0.00})");
            prev = after;
            Assert.Empty(s.Validate());
            for (int c = 65; c < 256; c++) Assert.Equal(b.Simulate8(c, c, c), s.Simulate8(c, c, c));   // au-delà de la zone : identique
            Assert.Equal(b.Simulate8(0, 0, 0), s.Simulate8(0, 0, 0));                                  // noir inchangé
            for (int c = 1; c <= 64; c++) Assert.True(s.Simulate8(c, c, c).Y >= s.Simulate8(c - 1, c - 1, c - 1).Y);   // monotone
            Assert.Equal(b.Regamma[0], s.Regamma[0]);
        }
        Assert.True(before > 1.8 && prev < before * 0.8);
        Assert.Equal(hash, b.Hash());                          // l'original n'est pas modifié
        Assert.Same(b, ShadowSmoothing.Apply(b, 0));            // niveau 0 = la base telle quelle
        Assert.Throws<ArgumentException>(() => ShadowSmoothing.Apply(b, 7));
    }

    [Fact]
    public void Option_du_profil_reversible()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lutswitch-smooth-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var src = Path.Combine(dir, "base.nvbase");
            Kinked().Save(src);
            var bytes = File.ReadAllBytes(src);
            var s = new Settings { InputsDir = dir, OutputDir = Path.Combine(dir, "out") };
            var def = new ProfileDef { Id = "p", Name = "P", NvBase = "base.nvbase" };

            Assert.Equal(src, ProfileResolver.Resolve(s, def, autoResidual: false).NvBase);   // désactivé : base d'origine
            def.ShadowSmoothing = 2;
            var smoothed = ProfileResolver.Resolve(s, def, autoResidual: false).NvBase!;
            Assert.NotEqual(src, smoothed);
            Assert.Contains("ombres-2", smoothed);
            Assert.NotEqual(NvBase.Load(src).Hash(), NvBase.Load(smoothed).Hash());
            def.ShadowSmoothing = 0;
            Assert.Equal(src, ProfileResolver.Resolve(s, def, autoResidual: false).NvBase);   // retour exact à l'original
            Assert.Equal(bytes, File.ReadAllBytes(src));
        }
        finally { Directory.Delete(dir, true); }
    }
}
