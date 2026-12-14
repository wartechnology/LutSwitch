using LutSwitch.Core;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Wizard;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>
/// « Autre PC » : configuration neuve, dossier inputs vide, aucun fichier du PC de développement ; carte qui ignore la regamma
/// (RTX 3080 constatée). L'assistant complet puis la vérification par mode doivent aboutir sans rien supposer.
/// </summary>
public class FreshPcTests
{
    readonly ITestOutputHelper _out;
    public FreshPcTests(ITestOutputHelper o) => _out = o;

    static string TempDir() { var d = Path.Combine(Path.GetTempPath(), "ls-fresh-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void Config_neuve_ne_reference_aucun_fichier_du_PC_de_developpement()
    {
        var dir = TempDir();
        try
        {
            var s = new Settings { InputsDir = Path.Combine(dir, "inputs"), OutputDir = Path.Combine(dir, "profiles") };
            Assert.Equal("", s.DisplayIcc);
            Assert.Equal("", s.SdrReferenceCube);
            Assert.Equal("", s.Calibration.Technology);
            Assert.False(s.LegacyGeneration);
            Assert.All(s.Profiles, p => { Assert.Null(p.ReferenceCube); Assert.Null(p.Lut3D); Assert.Null(p.NvBase); });
            // aucun nom de fichier ou d'écran du PC de développement dans la config sérialisée
            var json = System.Text.Json.JsonSerializer.Serialize(s);
            foreach (var bad in new[] { "ULTRAGEAR", "LG_", "hdr_calib", "dwm_lut_is_back", "Odyssey" }) Assert.DoesNotContain(bad, json);
            // rien à résoudre, mais aucune exception
            foreach (var p in s.Profiles) Assert.Null(ProfileResolver.Resolve(s, p).NvBase);
            // ancienne génération : message clair au lieu d'un fichier introuvable
            var ex = Assert.Throws<InvalidOperationException>(() => new Generator(s, _ => { }));
            Assert.Contains("assistant", ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class Applier(SimulatedDisplay sim) : IBaseApplier
    {
        public BaseCheck Apply(NvBase? b) { sim.Base = b; return Check(b); }
        public BaseCheck Check(NvBase? expected) => sim.Base == null ? new BaseCheck(false, expected == null, double.NaN, "neutre") : new BaseCheck(true, true, 0, "ok");
    }

    sealed class FakeProfiling : IProfilingBackend
    {
        public Task<string> MeasureAndProfileAsync(string workDir, IProgress<string>? log, CancellationToken ct) => Task.FromResult(TestData.Path(TestData.Icc));
        public Task<string> LinkAsync(string icc, string workDir, ColorTarget target, int size, CancellationToken ct) => Task.FromResult(TestData.Path(TestData.RefCube));
    }

    /// <summary>Carte qui applique degamma et matrice mais remplace la regamma par la courbe sRGB.</summary>
    static Vec3 SrgbCard(NvBase b, int r, int g, int bl)
    {
        var lin = b.Linear8(r, g, bl);
        return new Vec3(NvPortable.SrgbEncode(Math.Clamp(lin.X, 0, 1)), NvPortable.SrgbEncode(Math.Clamp(lin.Y, 0, 1)), NvPortable.SrgbEncode(Math.Clamp(lin.Z, 0, 1)));
    }

    [Fact]
    public async Task Assistant_complet_sur_une_carte_qui_ignore_la_regamma_puis_verification_par_mode()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var sim = new SimulatedDisplay(model, model.WhiteNits, 11) { NoiseY = 0.003, NoiseXy = 0.0002, Card = SrgbCard };
        var session = new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero, Readings = 1, DarkReadings = 2 });
        var tune = new WizardTuning
        {
            Phase1 = new BaseOptimizerOptions { GridStep = 8, Iterations = 60 },
            Phase2 = new BaseOptimizerOptions { GridStep = 8, Iterations = 0 },
        };
        var cal = new CalibrationSettings();          // défauts d'une installation neuve : gris + base à travers la carte
        Assert.True(cal.RefineGrays && cal.RefineBase && cal.FinalModeCheck);
        Assert.False(cal.HybridBase);   // base la plus juste seule par défaut (jeux, Latence minimale)
        var wiz = new CalibrationWizard(new Applier(sim), session, new FakeProfiling(), cal, tune);
        var dir = TempDir();
        try
        {
            var target = ColorTarget.Rec709G24;
            var o = await wiz.RunAsync(WizardPath.Full, target, dir, null, null, null);
            Assert.NotNull(o.BaseRefine);
            _out.WriteLine(o.BaseRefine!.Markdown());
            Assert.Contains("ignore la regamma", o.BaseRefine.Note);
            Assert.True(NvPortable.IsPortable(o.Base));

            // Latence minimale : base appliquée par la « carte », mires plein écran
            sim.Base = o.Base;
            var lat = ModeVerification.Evaluate(AppMode.LatencyMin, "Latence minimale", await session.RunAsync(ModeVerification.Plan()), target);
            // DWM seul : base neutre, LUT complète (affinée) sur le signal
            sim.Base = null;
            var lut = CubeLut.Load(o.Lut!);
            sim.Distort = s => lut.SampleTetra(s);
            var dwm = ModeVerification.Evaluate(AppMode.DwmOnly, "DWM seul", await session.RunAsync(ModeVerification.Plan()), target);
            var md = ModeVerification.Markdown(new[] { lat, dwm });
            _out.WriteLine(md);
            Assert.True(lat.GraysOk, md);
            Assert.True(lat.WhiteOk, md);
            Assert.True(dwm.GraysOk, md);
            Assert.True(dwm.WhiteOk, md);
            Assert.Contains("| Code (8 bits) |", md);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Verification_par_mode_signale_des_ombres_trop_claires()
    {
        // écran « parfait » sauf les ombres (+20 % à 10 %) : le mode doit être déclaré hors tolérance et corrigeable
        var target = ColorTarget.Rec709G24;
        var set = new MeasurementSet();
        foreach (var p in ModeVerification.Plan())
        {
            var xyz = target.Xyz(p.Rgb, 250);
            double lift = p.Kind == PatchKind.Gray && p.Rgb.X < 0.25 ? 1 + 0.2 * (1 - p.Rgb.X / 0.25) * 1.3 : 1;
            set.Items.Add(new Measurement(p, xyz * lift));
        }
        var c = ModeVerification.Evaluate(AppMode.LatencyMin, "Latence minimale", set, target);
        Assert.False(c.GraysOk);
        Assert.True(c.WhiteOk);
        Assert.True(c.Correctable);
        Assert.Contains(c.Steps, s => s.Code == 26 && !s.Ok);
        Assert.All(c.Steps.Where(s => s.Code >= 128), s => Assert.True(s.Ok));
    }
}
