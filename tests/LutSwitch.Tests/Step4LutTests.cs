using LutSwitch.Core.Color;
using LutSwitch.Core.Dwm;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 4 : LUT 3D par ArgyllCMS (colprof + collink, fichiers seulement), format .cube, évaluation simulée.</summary>
public class Step4LutTests
{
    readonly ITestOutputHelper _out;
    public Step4LutTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Lignes_de_commande_argyll()
    {
        Assert.Equal(new[] { "-v", "-qh", "-aX", "-bn", "-D", "LutSwitch x", "x" }, Lut3DBuilder.ColprofArgs("x", "LutSwitch x"));
        var o = Lut3DOptions.For(ColorTarget.Rec709G24);
        Assert.Equal(new[] { "-v", "-qh", "-G", "-i", "aw", "-3c", "-r65", "-I", "b:0.0:2.4", "src.icm", "dst.icm", "lien.icm" },
            Lut3DBuilder.CollinkArgs("src.icm", "dst.icm", "lien.icm", o));
        Assert.Equal("DisplayP3.icm", Lut3DOptions.For(ColorTarget.P3G26).SourceProfile);
        Assert.Contains("b:0.0:2.6", Lut3DBuilder.CollinkArgs("a", "b", "c", Lut3DOptions.For(ColorTarget.P3G26)));
        Assert.Contains("b:2.4", Lut3DBuilder.CollinkArgs("a", "b", "c", o with { Bt1886 = true }));
    }

    [Fact]
    public void Cube_ecriture_canonique_et_relecture()
    {
        var f = Path.Combine(Path.GetTempPath(), $"ls-{Guid.NewGuid():N}.cube");
        try
        {
            var lut = CubeLut.FromFunction(17, v => new Vec3(Math.Pow(v.X, 1.1), v.Y * 0.9, 1 - v.Z), "test");
            lut.Save(f);
            var lines = File.ReadAllLines(f);
            Assert.Equal("TITLE \"test\"", lines[0]);
            Assert.Equal("LUT_3D_SIZE 17", lines[1]);
            Assert.Equal(2 + 17 * 17 * 17, lines.Length);
            // règles du parseur de la DLL DWM : données en début de ligne, chiffre en premier
            Assert.All(lines.Skip(2), l => Assert.True(char.IsDigit(l[0]), l));
            var back = CubeLut.Load(f);
            Assert.Equal(17, back.Size);
            for (int i = 0; i < 17; i += 4)
            {
                var v = new Vec3(i, 16 - i, i / 2) / 16.0;
                var a = lut.Sample(v); var b = back.Sample(v);
                Assert.InRange(Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Z - b.Z), 0, 3e-6);
            }
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Depot_DWM_normalise_les_cube_argyll()
    {
        // .cube au format Argyll (espace en début de ligne, commentaire) → la copie déposée pour la DLL est canonique.
        var dir = Directory.CreateTempSubdirectory("ls-stage").FullName;
        try
        {
            var src = Path.Combine(dir, "argyll.cube");
            using (var w = new StreamWriter(src))
            {
                w.Write("# Created by ArgyllCMS\nLUT_3D_SIZE 2\n");
                for (int b = 0; b < 2; b++) for (int g = 0; g < 2; g++) for (int r = 0; r < 2; r++) w.Write($" {r}.000000 {g}.000000 {b}.000000\n");
            }
            var root = Path.Combine(dir, "root");
            DwmEngine.Stage(root, new[] { new DwmLutAssignment(0, 0, false, src) }, false);
            var staged = File.ReadAllLines(Path.Combine(root, "luts", "0_0.cube"));
            Assert.All(staged.Skip(2), l => Assert.True(char.IsDigit(l[0]), l));
            Assert.Equal(10, staged.Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Parseur_natif_tolere_les_espaces()
    {
        var src = File.ReadAllText(TestData.Path(@"native\lutdwm\dllmain.cpp"));
        Assert.Contains("while (*p == ' ' || *p == '\\t') p++;", src);
        Assert.Contains("sscanf(p, \"%f %f %f\"", src);
    }

    /// <summary>
    /// La LUT DisplayCAL actuelle simulée sur le modèle doit retrouver les mesures de la spec (gris 0,49 / 1,07 ; prim. 0,46 / 0,69),
    /// ce qui valide le modèle comme juge ; puis la LUT générée par LutSwitch (collink, même profil) doit faire au moins aussi bien.
    /// </summary>
    [DataFact(TestData.Argyll, TestData.Icc, TestData.RefCube)]
    public async Task LUT_generee_au_niveau_de_DisplayCAL()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var plan = LutEvaluation.StandardPlan();
        var dcal = CubeLut.Load(TestData.Path(TestData.RefCube));
        var sDcal = LutEvaluation.Simulate(model, 335, dcal.SampleTetra, plan, ColorTarget.Rec709G24);
        _out.WriteLine($"DisplayCAL : gris {sDcal.GrayStats} prim {sDcal.PrimStats}");
        Assert.InRange(sDcal.GrayStats.Mean, 0.49 - 0.15, 0.49 + 0.15);
        Assert.InRange(sDcal.PrimStats.Mean, 0.46 - 0.25, 0.46 + 0.25);

        var dir = Directory.CreateTempSubdirectory("ls-lut").FullName;
        try
        {
            var b = new Lut3DBuilder(Environment.ExpandEnvironmentVariables(TestData.Argyll), log: _out.WriteLine);
            var cube = await b.LinkAsync(TestData.Path(TestData.Icc), dir, "lien", Lut3DOptions.For(ColorTarget.Rec709G24));
            var mine = CubeLut.Load(cube);
            Assert.Equal(65, mine.Size);
            var s = LutEvaluation.Simulate(model, 335, mine.SampleTetra, plan, ColorTarget.Rec709G24);
            var cc = Stats.Of(s.ColorChecker.Select(p => p.DeltaE));
            _out.WriteLine($"LutSwitch : gris {s.GrayStats} prim {s.PrimStats} CC {cc} tout {s.AllStats}");
            Assert.True(s.GrayStats.Mean <= sDcal.GrayStats.Mean + 0.1);
            Assert.True(s.AllStats.Mean <= sDcal.AllStats.Mean + 0.1);
            var cmp = LutEvaluation.Compare(model, dcal.SampleTetra, mine.SampleTetra);
            _out.WriteLine($"écart LutSwitch ↔ DisplayCAL : {cmp}");
            Assert.True(cmp.Mean < 0.6);
            // blanc ramené vers D65 comme la LUT DisplayCAL (sortie < 1 sur G et B)
            var w = mine.SampleTetra(Vec3.All(1));
            Assert.True(w.Y < 0.999 && w.Z < 0.999);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Invites_argyll_reconnues()
    {
        Assert.Equal(" \n", LutSwitch.Core.Probe.ArgyllInteractive.AutoContinue("Place instrument on test window.\nHit Esc or Q to give up, any other key to continue: "));
        Assert.Equal(" \n", LutSwitch.Core.Probe.ArgyllInteractive.AutoContinue("Hit ESC or Q to exit, any other key to take a reading:"));
        Assert.Null(LutSwitch.Core.Probe.ArgyllInteractive.AutoContinue("Patch 12 of 1000"));
    }
}