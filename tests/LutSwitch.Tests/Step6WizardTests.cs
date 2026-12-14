using System.Text.RegularExpressions;
using LutSwitch.Core;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Wizard;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 6 : assistant (sur écran simulé), localisation FR/EN, aide.</summary>
public class Step6WizardTests
{
    readonly ITestOutputHelper _out;
    public Step6WizardTests(ITestOutputHelper o) => _out = o;

    sealed class SimApplier : IBaseApplier
    {
        readonly SimulatedDisplay _sim;
        public bool Broken;
        public List<NvBase?> History { get; } = new();
        public SimApplier(SimulatedDisplay s) => _sim = s;
        public BaseCheck Apply(NvBase? b) { History.Add(b); if (!Broken || b == null) _sim.Base = b; return Check(b); }
        public BaseCheck Check(NvBase? expected) =>
            _sim.Base == null ? new BaseCheck(false, expected == null, double.NaN, "pipeline NVIDIA NEUTRE")
            : ReferenceEquals(_sim.Base, expected) ? new BaseCheck(true, true, 0, "ok") : new BaseCheck(true, false, 1, "autre base");
    }

    /// <summary>« Profilage » de test : renvoie le profil et la LUT existants (pas de sonde ni d'Argyll).</summary>
    sealed class FakeProfiling : IProfilingBackend
    {
        public int Calls;
        public Task<string> MeasureAndProfileAsync(string workDir, IProgress<string>? log, CancellationToken ct) { Calls++; return Task.FromResult(TestData.Path(TestData.Icc)); }
        public Task<string> LinkAsync(string icc, string workDir, ColorTarget target, int size, CancellationToken ct) => Task.FromResult(TestData.Path(TestData.RefCube));
    }

    static (SimulatedDisplay, SimApplier, MeasureSession) Sim(int seed = 5)
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var sim = new SimulatedDisplay(model, model.WhiteNits, seed)
        {
            NoiseY = 0.004, NoiseXy = 0.0003,
            Distort = s => new Vec3(Math.Pow(s.X, 1.03), s.Y, Math.Pow(s.Z, 0.97)),   // l'écran a dérivé depuis le profil
        };
        return (sim, new SimApplier(sim), new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero, Readings = 2 }));
    }

    static string TempDir() { var d = Path.Combine(Path.GetTempPath(), "ls-wiz-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    [Fact]
    public async Task Assistant_affiner_ameliore_les_gris_puis_applique_et_verifie()
    {
        var (sim, nv, session) = Sim();
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));
        nv.Apply(v2);
        var c = new CalibrationSettings { MaxIterations = 5 };
        var wiz = new CalibrationWizard(nv, session, null, c);
        var dir = TempDir();
        try
        {
            var steps = new List<string>();
            var o = await wiz.RunAsync(WizardPath.Refine, ColorTarget.Rec709G24, dir, TestData.Path(TestData.Icc), v2, TestData.Path(TestData.RefCube),
                new Progress<WizardProgress>(p => steps.Add(p.Message)));
            Assert.NotNull(o.Loop);
            var first = o.Loop!.History[0].Score.GrayStats.Mean;
            var best = o.Loop.BestIteration.Score.GrayStats.Mean;
            _out.WriteLine($"affiner : gris {first:0.00} → {best:0.00} ({o.Loop.History.Count} itérations, {o.Loop.StopReason})");
            Assert.True(best < first * 0.6, $"{first} → {best}");
            Assert.True(File.Exists(o.BaseFile) && File.Exists(o.Residual));
            Assert.NotNull(o.Preview);
            _out.WriteLine($"aperçu : avant {o.Preview!.Before.GrayStats} / jeu {o.Preview.Game.GrayStats} / bureau {o.Preview.Desktop!.GrayStats} / mesuré {o.Preview.MeasuredGraysStart} → {o.Preview.MeasuredGraysEnd}");
            Assert.Equal(best, o.Preview.MeasuredGraysEnd!.Mean);

            var v = await wiz.ApplyAndVerifyAsync(o, ColorTarget.Rec709G24, v2);
            Assert.True(v.Check.Ok);
            Assert.Same(o.Base, sim.Base);
            Assert.True(File.Exists(o.Report));
            _out.WriteLine($"vérification : gris {v.Score.GrayStats}, couleurs {v.Score.PrimStats}");

            var s = new Settings();
            var p = s.Profiles[0];
            CalibrationWizard.Commit(s, p, o);
            Assert.Equal(o.BaseFile, p.NvBase);
            Assert.Equal(o.Residual, p.ResidualLut);
            Assert.NotNull(s.LastVerification);
            Assert.Equal(v.Score.GrayStats.Mean, s.LastVerification!.GrayMean);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Assistant_complet_profil_LUT_base_optimisee_residu()
    {
        var (sim, nv, session) = Sim(9);
        var prof = new FakeProfiling();
        var tune = new WizardTuning
        {
            Phase1 = new BaseOptimizerOptions { GridStep = 8, Iterations = 60 },
            Phase2 = new BaseOptimizerOptions { GridStep = 8, Iterations = 0 },
        };
        var wiz = new CalibrationWizard(nv, session, prof, new CalibrationSettings { MaxIterations = 4, RefineGrays = false }, tune);
        var dir = TempDir();
        try
        {
            var o = await wiz.RunAsync(WizardPath.Full, ColorTarget.Rec709G24, dir, null, null, null);
            Assert.Equal(1, prof.Calls);
            Assert.Null(nv.History[0]);                       // neutre avant le profilage
            Assert.NotNull(o.Residual);
            _out.WriteLine($"complet : boucle {o.Loop!.History[0].Score.GrayStats} → {o.Loop.BestIteration.Score.GrayStats}");
            _out.WriteLine($"aperçu : avant gris {o.Preview!.Before.GrayStats} coul. {o.Preview.Before.PrimStats} | jeu gris {o.Preview.Game.GrayStats} coul. {o.Preview.Game.PrimStats} | bureau coul. {o.Preview.Desktop!.PrimStats}");
            Assert.True(o.Preview.Game.PrimStats.Mean < o.Preview.Before.PrimStats.Mean);
            Assert.True(o.Preview.Desktop.PrimStats.Mean <= o.Preview.Game.PrimStats.Mean + 0.05);
            Assert.True(o.Loop.BestIteration.Score.GrayStats.Mean < 0.8);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Assistant_complet_avec_gris_et_blanc_regles_a_la_sonde()
    {
        var (sim, nv, session) = Sim(9);
        var tune = new WizardTuning
        {
            Phase1 = new BaseOptimizerOptions { GridStep = 8, Iterations = 60 },
            Phase2 = new BaseOptimizerOptions { GridStep = 8, Iterations = 0 },
        };
        var wiz = new CalibrationWizard(nv, session, new FakeProfiling(), new CalibrationSettings(), tune);
        var dir = TempDir();
        try
        {
            var o = await wiz.RunAsync(WizardPath.Full, ColorTarget.Rec709G24, dir, null, null, null);
            Assert.NotNull(o.GrayRefine);
            Assert.Null(o.Loop);                                   // la boucle sur la base est remplacée
            Assert.EndsWith("_gris-sonde.cube", o.Lut);
            Assert.True(File.Exists(Path.Combine(o.WorkDir, "gris-sonde.md")));
            _out.WriteLine($"gris + blanc : {o.GrayRefine!.History[0].GrayMean:0.00} → {o.GrayRefine.GrayMean:0.00} ({o.GrayRefine.StopReason})");
            Assert.True(o.GrayRefine.GrayMean <= o.GrayRefine.History[0].GrayMean + 1e-9);
            // la base envoie les mêmes gris que la LUT affinée
            var lut = LutSwitch.Core.Icc.CubeLut.Load(o.Lut!);
            foreach (var g in new[] { 0.2, 0.5, 0.9 })
            {
                var a = o.Base.Simulate(LutSwitch.Core.Color.Vec3.All(g)); var b = lut.SampleTetra(LutSwitch.Core.Color.Vec3.All(g));
                Assert.True(Math.Abs(a.X - b.X) < 0.004 && Math.Abs(a.Y - b.Y) < 0.004 && Math.Abs(a.Z - b.Z) < 0.004, $"gris {g} : base {a} / LUT {b}");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Assistant_base_refusee_par_le_pilote_remet_l_etat_precedent()
    {
        var (sim, nv, session) = Sim();
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));
        nv.Apply(v2);
        var wiz = new CalibrationWizard(nv, session, null, new CalibrationSettings(), new WizardTuning { SkipLoop = true });
        var dir = TempDir();
        try
        {
            var o = await wiz.RunAsync(WizardPath.Refine, ColorTarget.Rec709G24, dir, TestData.Path(TestData.Icc), v2, null);
            o.Base = NvBase.Load(TestData.Path(TestData.NvBaseV5));
            nv.Broken = true;                                  // le pilote « oublie » d'appliquer (piège -104 / Clamp décoché)
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => wiz.ApplyAndVerifyAsync(o, ColorTarget.Rec709G24, v2));
            _out.WriteLine(ex.Message);
            Assert.Same(v2, sim.Base);                         // état précédent conservé
            Assert.Null(o.Residual);                           // pas de LUT complète → pas de résidu
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class SyncProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }

    [Fact]
    public async Task Assistant_annule_remet_la_base_precedente()
    {
        var (sim, nv, session) = Sim();
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));
        nv.Apply(v2);
        var wiz = new CalibrationWizard(nv, session, null, new CalibrationSettings());
        var dir = TempDir();
        using var cts = new CancellationTokenSource();
        try
        {
            var t = wiz.RunAsync(WizardPath.Refine, ColorTarget.Rec709G24, dir, TestData.Path(TestData.Icc), v2, null,
                // rapport synchrone : Progress<T> le postait sur le pool de threads, l'annulation arrivait parfois après la fin (test instable)
                new SyncProgress<WizardProgress>(p => { if (p.Message.Contains("boucle")) cts.Cancel(); }), cts.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
            Assert.Same(v2, sim.Base);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Estimations_et_conseils()
    {
        var c = new CalibrationSettings();
        var quick = WizardAdvice.Estimate(WizardPath.Refine, c);
        var full = WizardAdvice.Estimate(WizardPath.Full, c);
        _out.WriteLine($"affiner ≈ {quick.TotalMinutes:0} min, complet ≈ {full.TotalMinutes:0} min");
        Assert.InRange(quick.TotalMinutes, 4, 25);
        Assert.InRange(full.TotalMinutes, 20, 60);
        Assert.True(WizardAdvice.CorrectionRecommended(DisplayTech.Woled));
        Assert.False(WizardAdvice.CorrectionRecommended(DisplayTech.Lcd));
        Assert.Equal(DisplayTech.QdOled, WizardAdvice.ParseTech("QD-OLED"));
        Loc.Set("fr");
        Assert.Contains("ASBL", WizardAdvice.SettingsText(DisplayTech.Woled));
        Assert.DoesNotContain("ASBL", WizardAdvice.SettingsText(DisplayTech.Lcd));
    }

    [Fact]
    public void Localisation_memes_cles_et_memes_trous()
    {
        var fr = Strings.Fr.Keys.ToHashSet();
        var en = Strings.En.Keys.ToHashSet();
        Assert.Empty(fr.Except(en));
        Assert.Empty(en.Except(fr));
        var hole = new Regex(@"\{(\d+)(:[^}]*)?\}");
        foreach (var k in fr)
        {
            var a = hole.Matches(Strings.Fr[k]).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x);
            var b = hole.Matches(Strings.En[k]).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x);
            Assert.True(a.SequenceEqual(b), $"trous différents pour {k}");
            Assert.False(string.IsNullOrWhiteSpace(Strings.En[k]));
        }
        Loc.Set("en"); Assert.Equal("Home", Loc.T("tab.home"));
        Loc.Set("fr"); Assert.Equal("Accueil", Loc.T("tab.home"));
        Assert.Equal("[absent]", Loc.T("absent"));
        Assert.Equal("Patch 3 / 10 — ≈ 2 min left", Do(() => { Loc.Set("en"); return Loc.F("wiz.measure.progress", 3, 10, "2 min"); }));
        Loc.Set("fr");
    }

    static T Do<T>(Func<T> f) => f();

    [Fact]
    public void Toutes_les_cles_utilisees_dans_le_code_existent()
    {
        var src = TestData.Path("src");
        var re = new Regex(@"Loc\.[TF]\(""([a-zA-Z0-9_.]+)""[,)]|\{l:T\s+([a-zA-Z0-9_.]+)\}|L\(""([a-zA-Z0-9_.]+)""\)");
        var missing = new List<string>();
        int used = 0;
        foreach (var f in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs") || f.EndsWith(".xaml")) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            foreach (Match m in re.Matches(File.ReadAllText(f)))
            {
                var k = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                used++;
                if (!Strings.Fr.ContainsKey(k)) missing.Add($"{Path.GetFileName(f)} : {k}");
            }
        _out.WriteLine($"{used} usages de clés");
        Assert.Empty(missing);
    }
}

public class ArgyllDisplaysTests
{
    [Fact]
    public void Numerotation_Argyll_differente_de_Windows()
    {
        // sortie réelle de dispwin -? le 10/12/2026 : l'assistant mesurait le C49 (-d1) au lieu du LG
        var l = LutSwitch.Core.Probe.ArgyllDisplays.Parse(
            " -d n   Choose the display from the following list (default 1)\n" +
            "    1 = 'DISPLAY2, at 2560, 195, width 3840, height 1080'\n" +
            "    2 = 'DISPLAY17, at 771, -600, width 1024, height 600'\n" +
            "    3 = 'DISPLAY1, at 0, 0, width 2560, height 1440 (Primary Display)'\n");
        Assert.Equal(3, l.Count);
        Assert.Equal(3, LutSwitch.Core.Probe.ArgyllDisplays.Find(l, @"\\.\DISPLAY1"));
        Assert.Equal(2, LutSwitch.Core.Probe.ArgyllDisplays.Find(l, @"\\.\DISPLAY17"));
        Assert.Equal(1, LutSwitch.Core.Probe.ArgyllDisplays.Find(l, @"\\.\DISPLAY2"));
        Assert.Null(LutSwitch.Core.Probe.ArgyllDisplays.Find(l, @"\\.\DISPLAY3"));
    }
}

public class ProfilingReuseTests
{
    [Fact]
    public void Retrouve_les_mesures_du_meme_ecran_seulement()
    {
        var root = Path.Combine(Path.GetTempPath(), "lutswitch-reuse-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "calibration-1");
            Directory.CreateDirectory(dir);
            File.Copy(TestData.Path(TestData.Ti3), Path.Combine(dir, "ecran.ti3"));
            File.SetLastWriteTime(Path.Combine(dir, "ecran.ti3"), DateTime.Now);
            File.WriteAllText(Path.Combine(dir, LutSwitch.Core.Wizard.ProfilingReuse.Marker), "|LG ULTRAGEAR+");
            var f = LutSwitch.Core.Wizard.ProfilingReuse.Find(root, @"\\?\DISPLAY#GSM1|LG ULTRAGEAR+", TimeSpan.FromDays(7));
            Assert.NotNull(f);
            Assert.True(f!.Patches >= 50);
            Assert.Null(LutSwitch.Core.Wizard.ProfilingReuse.Find(root, @"\\?\DISPLAY#SAM|C49HG9x", TimeSpan.FromDays(7)));
            // chemin connu des deux côtés : c'est lui qui décide
            File.WriteAllText(Path.Combine(dir, LutSwitch.Core.Wizard.ProfilingReuse.Marker), @"\\?\DISPLAY#GSM1|LG ULTRAGEAR+");
            Assert.Null(LutSwitch.Core.Wizard.ProfilingReuse.Find(root, @"\\?\DISPLAY#GSM2|LG ULTRAGEAR+", TimeSpan.FromDays(7)));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

public class CalibrationHistoryTests
{
    [Fact]
    public void Utiliser_garde_l_ancienne_et_permet_d_y_revenir()
    {
        var s = new LutSwitch.Core.Settings { CalibrationsSeeded = true };
        var p = s.Profiles.First(x => !x.IsHdr);
        p.NvBase = @"C:\x\ancienne.nvbase"; p.Lut3D = @"C:\x\ancienne.cube";
        LutSwitch.Core.CalibrationHistory.Keep(s, p);
        var neuve = LutSwitch.Core.CalibrationHistory.Add(s, new LutSwitch.Core.CalibrationRecord { ProfileId = p.Id, NvBase = @"C:\y\base.nvbase", Lut3D = @"C:\y\lut.cube", GrayMean = 0.69 });
        Assert.Equal(2, s.Calibrations.Count);
        LutSwitch.Core.CalibrationHistory.Use(s, neuve);
        Assert.Equal(@"C:\y\base.nvbase", p.NvBase);
        Assert.True(LutSwitch.Core.CalibrationHistory.IsActive(s, neuve));
        var vieille = s.Calibrations.Single(r => r != neuve);
        Assert.False(LutSwitch.Core.CalibrationHistory.IsActive(s, vieille));
        LutSwitch.Core.CalibrationHistory.Use(s, vieille);
        Assert.Equal(@"C:\x\ancienne.nvbase", p.NvBase);
        Assert.Equal(2, s.Calibrations.Count);   // pas de doublon
    }

    [Fact]
    public void Lit_les_scores_du_rapport()
    {
        var r = new LutSwitch.Core.CalibrationRecord();
        LutSwitch.Core.CalibrationHistory.ReadScores(r, "| Gris 10–100 % | 0,69 / 1,13 |\n| Prim./sec. 100 % | 1,08 / 1,37 |\n");
        Assert.Equal(0.69, r.GrayMean!.Value, 3);
        Assert.Equal(1.37, r.ColorMax!.Value, 3);
    }
}

public class GrayAnchorTests
{
    [Fact]
    public void Reprend_les_gris_et_garde_les_primaires()
    {
        var lut = LutSwitch.Core.Icc.CubeLut.FromFunction(17, v => v);
        Func<double, LutSwitch.Core.Color.Vec3> refGray = g => new(Math.Pow(g, 1.1), Math.Pow(g, 1.05), Math.Pow(g, 1.15));
        var res = LutSwitch.Core.Fit.GrayAnchor.Apply(lut, refGray);
        foreach (var g in new[] { 0.1, 0.5, 0.9 })
        {
            var o = res.SampleTetra(LutSwitch.Core.Color.Vec3.All(g));
            var e = refGray(g);
            Assert.True(Math.Abs(o.X - e.X) < 2e-3 && Math.Abs(o.Y - e.Y) < 2e-3 && Math.Abs(o.Z - e.Z) < 2e-3, $"gris {g} : {o} au lieu de {e}");
        }
        var red = res.SampleTetra(new(1, 0, 0));
        Assert.True(Math.Abs(red.X - 1) < 1e-4 && red.Y < 1e-4 && red.Z < 1e-4);
    }
}

public class GrayRefinerTests
{
    sealed class PowerDisplay : LutSwitch.Core.Icc.IDisplayModel
    {
        readonly double _g; readonly LutSwitch.Core.Color.Vec3 _gain;
        public PowerDisplay(double g, LutSwitch.Core.Color.Vec3 gain) { _g = g; _gain = gain; }
        public LutSwitch.Core.Color.Vec3 ToXyz(LutSwitch.Core.Color.Vec3 c)
        {
            double r = Math.Pow(Math.Max(c.X, 0), _g) * _gain.X, g = Math.Pow(Math.Max(c.Y, 0), _g) * _gain.Y, b = Math.Pow(Math.Max(c.Z, 0), _g) * _gain.Z;
            return new(0.4124 * r + 0.3576 * g + 0.1805 * b, 0.2126 * r + 0.7152 * g + 0.0722 * b, 0.0193 * r + 0.1192 * g + 0.9505 * b);
        }
    }

    [Fact]
    public async Task Les_gris_convergent_vers_la_cible_malgre_un_modele_faux()
    {
        var model = new PowerDisplay(2.2, LutSwitch.Core.Color.Vec3.All(1));                       // ce que croit le profil
        var real = new PowerDisplay(2.32, new LutSwitch.Core.Color.Vec3(1, 0.98, 0.95));            // l'écran réel
        var lut = LutSwitch.Core.Icc.CubeLut.FromFunction(33, v => v.Map(x => Math.Pow(x, 2.4 / 2.2)));
        var r = new LutSwitch.Core.Fit.GrayRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24);
        int shown = 0, passes = 0;
        var res = await r.RunAsync(lut, (sig, ct) => { shown += sig.Count; passes++; return Task.FromResult(sig.Select(s => real.ToXyz(s) * 400).ToArray()); });
        // après la 1re passe, seuls les paliers modifiés (et le blanc) sont remesurés
        Assert.True(passes < 2 || shown < passes * (r.Levels.Length + 1), $"{shown} mires pour {passes} passes");
        Assert.True(res.History[0].GrayMean > 1.0, $"départ {res.History[0].GrayMean}");   // paliers d'ombre inclus : ΔE00 faibles, moyenne plus basse
        Assert.True(res.GrayMean < 0.3, $"fin {res.GrayMean} ({res.StopReason})");
        var w = real.ToXyz(res.Lut.SampleTetra(LutSwitch.Core.Color.Vec3.All(1)));
        var xy = LutSwitch.Core.Color.Xy.FromXYZ(w);
        Assert.True(Math.Abs(xy.x - 0.3127) < 0.0015 && Math.Abs(xy.y - 0.3290) < 0.0015, $"blanc {xy.x:0.0000} {xy.y:0.0000} ({res.StopReason})");
    }
}

public class HealthTests
{
    [Fact]
    public void Base_attendue_absente_et_pilote_change_est_rouge_avec_reapplication()
    {
        LutSwitch.Core.Localization.Loc.Set("fr");
        var items = LutSwitch.Core.Health.Evaluate(new LutSwitch.Core.HealthInput
        {
            ExpectBase = true, BaseReadback = new LutSwitch.Core.Nvidia.BaseCheck(false, false, 0, "pipeline neutre"),
            Driver = "621.47", LastDriver = "616.10",
        });
        var bad = items.Single(i => i.Level == LutSwitch.Core.HealthLevel.Bad);
        Assert.Equal("reapply", bad.Action);
        Assert.Contains("pilote", bad.Text);
        Assert.Equal(LutSwitch.Core.HealthLevel.Bad, LutSwitch.Core.Health.Worst(items));
    }

    [Fact]
    public void Tout_conforme_est_vert_et_vieille_calibration_orange()
    {
        var ok = new LutSwitch.Core.HealthInput
        {
            ExpectBase = true, BaseReadback = new LutSwitch.Core.Nvidia.BaseCheck(true, true, 1e-8, "ok"),
            ExpectedDwmLuts = 1, Dwm = new LutSwitch.Core.Dwm.DwmStatus("2.2.0", false, 1, 5),
            CalibrationDate = DateTime.Now.AddDays(-3),
        };
        Assert.Equal(LutSwitch.Core.HealthLevel.Ok, LutSwitch.Core.Health.Worst(LutSwitch.Core.Health.Evaluate(ok)));
        var old = LutSwitch.Core.Health.Evaluate(ok with { CalibrationDate = DateTime.Now.AddDays(-45) });
        Assert.Equal("refine", old.Single(i => i.Level == LutSwitch.Core.HealthLevel.Warn).Action);
        var dwm = LutSwitch.Core.Health.Evaluate(ok with { Dwm = null });
        Assert.Contains(dwm, i => i.Level == LutSwitch.Core.HealthLevel.Bad && i.Action == "reapply");
    }
}

public class AnchorBaseTests
{
    [Fact]
    public void Base_qui_ecretait_avant_le_blanc_rejoint_le_blanc_de_la_LUT()
    {
        // matrice qui pousse le rouge à 1 dès 96 % de gris : l'ancienne base figeait le rouge des gris clairs et du blanc
        var lin = Enumerable.Range(0, LutSwitch.Core.Nvidia.NvBase.N).Select(i => i / 1023.0).ToArray();
        var b = new LutSwitch.Core.Nvidia.NvBase(new[] { lin, (double[])lin.Clone(), (double[])lin.Clone() },
            new double[] { 1.04, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0.98, 0 },
            new[] { lin.Select(v => v * 0.98).ToArray(), (double[])lin.Clone(), (double[])lin.Clone() });
        var lut = LutSwitch.Core.Icc.CubeLut.FromFunction(33, c => new LutSwitch.Core.Color.Vec3(c.X, c.Y * 0.99, c.Z * 0.985));
        var a = LutSwitch.Core.Fit.GrayRefiner.AnchorBase(b, lut, "test");
        foreach (var g in new[] { 0.3, 0.7, 0.97, 0.99, 1.0 })
        {
            var x = a.Simulate(LutSwitch.Core.Color.Vec3.All(g)); var y = lut.SampleTetra(LutSwitch.Core.Color.Vec3.All(g));
            Assert.True(Math.Abs(x.X - y.X) < 0.002 && Math.Abs(x.Y - y.Y) < 0.002 && Math.Abs(x.Z - y.Z) < 0.002, $"gris {g} : base {x} / LUT {y}");
        }
        Assert.True(a.Matrix.Max() <= 1.0 + 1e-9);
    }
}

public class FirstRunTests
{
    [Fact]
    public void Config_neuve_ne_suppose_ni_ecran_ni_DwmLutGUI_ni_mode_LutSwitch1()
    {
        var s = new LutSwitch.Core.Settings();
        Assert.Equal("", s.Display);
        Assert.Equal("none", s.Mode);
        Assert.False(s.Hdr.ManageDwmLut);
        Assert.Equal("", s.Hdr.DwmLutPath);
        Assert.Equal("", s.Calibration.Technology);   // type de dalle jamais supposé : demandé avant chaque mesure
    }
}

public class ActivateTests
{
    [Fact]
    public void Installation_neuve_la_calibration_devient_active_et_le_mode_s_allume()
    {
        var s = new LutSwitch.Core.Settings();
        var p = s.Profiles.First(x => !x.IsHdr);
        p.NvBase = "base.nvbase"; p.Lut3D = "lut.cube";
        LutSwitch.Core.CalibrationHistory.Activate(s, p);
        Assert.Equal(p.Id, s.ActiveProfile);
        Assert.Equal("hybrid", s.Mode);
    }

    [Fact]
    public void Profil_et_mode_deja_choisis_ne_changent_pas()
    {
        var s = new LutSwitch.Core.Settings { Mode = "latency" };
        var sdr = s.Profiles.Where(x => !x.IsHdr).ToList();
        s.ActiveProfile = sdr[1].Id;
        sdr[0].NvBase = "b.nvbase";
        LutSwitch.Core.CalibrationHistory.Activate(s, sdr[0]);
        Assert.Equal(sdr[1].Id, s.ActiveProfile);
        Assert.Equal("latency", s.Mode);
    }
}

public class TargetChoiceTests
{
    [Fact]
    public void Cibles_sRGB_DisplayP3_AdobeRGB()
    {
        var s = new LutSwitch.Core.Settings();
        var srgb = s.Profiles.Single(p => p.Id == "sdr-srgb").Target();
        Assert.Equal(LutSwitch.Core.Measure.TransferKind.Srgb, srgb.Transfer);
        Assert.Equal(0.04045 / 12.92, srgb.Eotf(0.04045), 9);
        Assert.Equal(0.21404, srgb.Eotf(0.5), 4);
        var o = LutSwitch.Core.Fit.Lut3DOptions.For(srgb);
        Assert.Equal("sRGB.icm", o.SourceProfile);
        Assert.DoesNotContain("-I", LutSwitch.Core.Fit.Lut3DBuilder.CollinkArgs("a", "b", "c", o));
        var adobe = s.Profiles.Single(p => p.Id == "sdr-adobe").Target();
        Assert.Equal("ClayRGB1998.icm", LutSwitch.Core.Fit.Lut3DOptions.For(adobe).SourceProfile);
        Assert.Contains("b:0.0:2.2", LutSwitch.Core.Fit.Lut3DBuilder.CollinkArgs("a", "b", "c", LutSwitch.Core.Fit.Lut3DOptions.For(adobe)));
        Assert.Equal("DisplayP3.icm", LutSwitch.Core.Fit.Lut3DOptions.For(s.Profiles.Single(p => p.Id == "sdr-dp3").Target()).SourceProfile);
        Assert.Equal("Rec709 γ2.4", s.Profiles.Single(p => p.Id == "sdr709-24").Target().Name);
    }

    [Fact]
    public void Ancienne_config_recoit_les_nouvelles_cibles_avant_le_HDR()
    {
        var old = LutSwitch.Core.ProfileDef.Defaults().Where(p => p.Id is "sdr709-24" or "hdr-desktop").ToList();
        LutSwitch.Core.ProfileDef.AddMissingDefaults(old);
        Assert.Equal("hdr-desktop", old[^1].Id);
        Assert.Contains(old, p => p.Id == "sdr-srgb");
        Assert.Contains(old, p => p.Id == "sdrP3-26");
    }

    [Fact]
    public void Appliquer_une_autre_cible_la_met_en_service()
    {
        var s = new LutSwitch.Core.Settings { Mode = "hybrid", ActiveProfile = "sdr709-24" };
        var p3 = s.Profiles.Single(p => p.Id == "sdrP3-24");
        p3.NvBase = "b.nvbase"; p3.Lut3D = "l.cube";
        LutSwitch.Core.CalibrationHistory.Activate(s, p3, select: true);
        Assert.Equal("sdrP3-24", s.ActiveProfile);
        Assert.Equal("hybrid", s.Mode);
    }
}

public class BaseRefinerTests
{
    sealed class PowerDisplay : LutSwitch.Core.Icc.IDisplayModel
    {
        public LutSwitch.Core.Color.Vec3 ToXyz(LutSwitch.Core.Color.Vec3 c)
        {
            double r = Math.Pow(Math.Max(c.X, 0), 2.4), g = Math.Pow(Math.Max(c.Y, 0), 2.4), b = Math.Pow(Math.Max(c.Z, 0), 2.4);
            return new(0.4124 * r + 0.3576 * g + 0.1805 * b, 0.2126 * r + 0.7152 * g + 0.0722 * b, 0.0193 * r + 0.1192 * g + 0.9505 * b);
        }
    }

    static LutSwitch.Core.Nvidia.NvBase Ideal()
    {
        int n = LutSwitch.Core.Nvidia.NvBase.N;
        double[] D() => Enumerable.Range(0, n).Select(i => Math.Pow(i / (n - 1.0), 2.4)).ToArray();
        double[] R() => Enumerable.Range(0, n).Select(i => Math.Pow(i / (n - 1.0), 1 / 2.4)).ToArray();
        return new LutSwitch.Core.Nvidia.NvBase(new[] { D(), D(), D() }, new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 }, new[] { R(), R(), R() });
    }

    /// <summary>Carte qui n'applique pas la regamma comme la simulation : table lue plus bas que prévu (ombres assombries, −20 % de signal à 10 %).</summary>
    static LutSwitch.Core.Color.Vec3 Card(LutSwitch.Core.Nvidia.NvBase b, LutSwitch.Core.Color.Vec3 s)
    {
        int c = (int)Math.Round(s.X * 255);
        var lin = b.Linear8(c, c, c);
        var tab = b.CardRegamma ?? b.Regamma;
        double Read(double[] t, double x) => LutSwitch.Core.Nvidia.NvBase.Interp(t, Math.Pow(x, 1.1));
        return new(Read(tab[0], lin.X), Read(tab[1], lin.Y), Read(tab[2], lin.Z));
    }

    [Fact]
    public async Task Une_carte_qui_assombrit_les_ombres_est_corrigee_sans_toucher_la_simulation()
    {
        var model = new PowerDisplay();
        var start = Ideal();
        LutSwitch.Core.Nvidia.NvBase? applied = null;
        var r = new LutSwitch.Core.Fit.BaseRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24);
        var res = await r.RunAsync(start, (b, ct) => { applied = b; return Task.CompletedTask; },
            (sig, ct) => Task.FromResult(sig.Select(s => model.ToXyz(Card(applied!, s)) * 250).ToArray()));
        Assert.True(res.History[0].GrayMean > 1.0, $"départ {res.History[0].GrayMean}");
        Assert.True(res.GrayMean < 0.4, $"fin {res.GrayMean} ({res.StopReason})");
        Assert.NotNull(res.Base.CardRegamma);
        Assert.Equal(start.Regamma[1], res.Base.Regamma[1]);                  // simulation / résidu inchangés
        Assert.Empty(res.Base.Validate());
        // 10 % : la carte rend maintenant le signal voulu à ±3 %
        var s10 = Card(res.Base, LutSwitch.Core.Color.Vec3.All(26 / 255.0)).Y; var want = res.Base.Simulate8(26, 26, 26).Y;
        Assert.True(Math.Abs(s10 / want - 1) < 0.04, $"10 % : carte {s10:0.0000} / voulu {want:0.0000} ; " + res.Markdown());
    }

    [Fact]
    public async Task Des_ombres_trop_claires_sont_corrigees_palier_par_palier()
    {
        // carte qui éclaircit seulement le bas (lit la regamma plus haut près du noir) : la moyenne bouge peu, les ombres beaucoup
        var model = new PowerDisplay();
        LutSwitch.Core.Nvidia.NvBase? applied = null;
        LutSwitch.Core.Color.Vec3 Lift(LutSwitch.Core.Color.Vec3 s)
        {
            int c = (int)Math.Round(s.X * 255); var lin = applied!.Linear8(c, c, c); var tab = applied.CardRegamma ?? applied.Regamma;
            double R(double[] t, double x) => LutSwitch.Core.Nvidia.NvBase.Interp(t, Math.Min(1, x * (1 + 0.5 * Math.Exp(-x / 0.004))));
            return new(R(tab[0], lin.X), R(tab[1], lin.Y), R(tab[2], lin.Z));
        }
        var r = new LutSwitch.Core.Fit.BaseRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24);
        Assert.Contains(26, r.Levels.Select(LutSwitch.Core.Fit.BaseRefiner.Code));
        Assert.Contains(16, r.Levels.Select(LutSwitch.Core.Fit.BaseRefiner.Code));   // paliers d'ombre ajoutés
        var res = await r.RunAsync(Ideal(), (b, ct) => { applied = b; return Task.CompletedTask; },
            (sig, ct) => Task.FromResult(sig.Select(s => model.ToXyz(Lift(s)) * 250).ToArray()));
        var md = res.Markdown();
        Assert.Contains("Paliers de la base gardée", md);
        var s26 = res.Steps.Single(s => s.Code == 26);
        Assert.True(Math.Abs(s26.Y / s26.Target - 1) < 0.03, md);
        Assert.All(res.Steps.Where(s => s.Target >= 0.3), s => Assert.True(Math.Abs(Math.Log(s.Y / s.Target)) <= s.Tol, md));
    }

    [Fact]
    public async Task Une_carte_qui_tronque_l_index_ne_fait_jamais_pire_que_la_base_de_depart()
    {
        var model = new PowerDisplay();
        LutSwitch.Core.Nvidia.NvBase? applied = null;
        LutSwitch.Core.Color.Vec3 Trunc(LutSwitch.Core.Color.Vec3 s)
        {
            int c = (int)Math.Round(s.X * 255); var lin = applied!.Linear8(c, c, c); var tab = applied.CardRegamma ?? applied.Regamma;
            double R(double[] t, double x) => t[(int)Math.Floor(x * 1023)];
            return new(R(tab[0], lin.X), R(tab[1], lin.Y), R(tab[2], lin.Z));
        }
        var res = await new LutSwitch.Core.Fit.BaseRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24).RunAsync(Ideal(),
            (b, ct) => { applied = b; return Task.CompletedTask; }, (sig, ct) => Task.FromResult(sig.Select(s => model.ToXyz(Trunc(s)) * 250).ToArray()));
        Assert.True(res.GrayMean <= res.History[0].GrayMean, res.Markdown());
        Assert.True(res.GrayMean < 0.5, res.Markdown());
    }
    [Fact]
    public async Task Une_carte_qui_ignore_la_regamma_est_detectee_et_recoit_une_base_portable()
    {
        // RTX 3080 constatée : degamma et matrice appliquées, regamma remplacée par la courbe sRGB
        var model = new PowerDisplay();
        LutSwitch.Core.Nvidia.NvBase? applied = null;
        LutSwitch.Core.Color.Vec3 SrgbCard(LutSwitch.Core.Color.Vec3 s)
        {
            int c = (int)Math.Round(s.X * 255);
            return LutSwitch.Core.Nvidia.NvPortable.SrgbCard8(applied!, c);
        }
        var logs = new List<string>();
        var res = await new LutSwitch.Core.Fit.BaseRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24, logs.Add).RunAsync(Ideal(),
            (b, ct) => { applied = b; return Task.CompletedTask; }, (sig, ct) => Task.FromResult(sig.Select(s => model.ToXyz(SrgbCard(s)) * 250).ToArray()));
        Assert.True(LutSwitch.Core.Nvidia.NvPortable.IsPortable(res.Base), res.Markdown() + string.Join("\n", logs));
        Assert.Contains("ignore la regamma", res.Note);
        Assert.True(res.Errors[0] > 0.05 && res.Errors.Min() < 0.015, res.Markdown());
        applied = res.Base;
        var s10 = SrgbCard(LutSwitch.Core.Color.Vec3.All(26 / 255.0)).Y; var want = Ideal().Simulate8(26, 26, 26).Y;
        Assert.True(Math.Abs(s10 / want - 1) < 0.02, $"10 % : carte {s10:0.0000} / voulu {want:0.0000}");
    }

    [Fact]
    public void Une_base_portable_garde_les_gris_sur_les_deux_types_de_carte()
    {
        var b = Ideal();
        var p = LutSwitch.Core.Nvidia.NvPortable.ToPortable(b);
        Assert.Empty(p.Validate());
        foreach (var c in new[] { 3, 13, 26, 51, 128, 230, 255 })
        {
            double want = b.Simulate8(c, c, c).Y;
            Assert.True(Math.Abs(p.Simulate8(c, c, c).Y - want) < 0.002, $"code {c} carte normale");
            Assert.True(Math.Abs(LutSwitch.Core.Nvidia.NvPortable.SrgbCard8(p, c).Y - want) < 0.002, $"code {c} carte sRGB");
        }
    }

    [Fact]
    public async Task Une_carte_normale_n_est_pas_prise_pour_une_carte_sRGB()
    {
        var model = new PowerDisplay();
        LutSwitch.Core.Nvidia.NvBase? applied = null;
        var res = await new LutSwitch.Core.Fit.BaseRefiner(model, LutSwitch.Core.Measure.ColorTarget.Rec709G24).RunAsync(Ideal(),
            (b, ct) => { applied = b; return Task.CompletedTask; },
            (sig, ct) => Task.FromResult(sig.Select(s => { int c = (int)Math.Round(s.X * 255); return model.ToXyz(applied!.Simulate8(c, c, c)) * 250; }).ToArray()));
        Assert.False(LutSwitch.Core.Nvidia.NvPortable.IsPortable(res.Base));
        Assert.Equal("", res.Note);
    }
    [Fact]
    public void La_regamma_carte_survit_au_fichier_et_change_l_empreinte()
    {
        var b = Ideal();
        var card = b.Regamma.Select(c => c.Select(v => v * 0.99).ToArray()).ToArray();
        var c2 = b.WithCardRegamma(card, "test");
        var path = Path.Combine(Path.GetTempPath(), $"lutswitch-card-{Guid.NewGuid():N}.nvbase");
        try
        {
            c2.Save(path);
            var back = LutSwitch.Core.Nvidia.NvBase.Load(path);
            Assert.NotNull(back.CardRegamma);
            Assert.Equal(card[2][500], back.CardRegamma![2][500], 7);
            b.Save(path);
            var plain = LutSwitch.Core.Nvidia.NvBase.Load(path);
            Assert.Null(plain.CardRegamma);
            Assert.NotEqual(plain.Hash(), back.Hash());
        }
        finally { File.Delete(path); }
    }
}