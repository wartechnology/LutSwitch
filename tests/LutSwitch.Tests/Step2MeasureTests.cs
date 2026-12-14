using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Report;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>
/// Étape 2 : import .chc/.ti3, plans, sonde Argyll (sortie simulée), mires (calculs), session de mesure sur écran simulé.
/// Aucun accès matériel : spotread n'est jamais lancé, aucune fenêtre n'est ouverte.
/// </summary>
public class Step2MeasureTests
{
    const string ChcLg = @"inputs\gamma bizarre lg.chc";

    // ── .chc ───────────────────────────────────────────────────────────────

    [DataFact(TestData.Chc)]
    public void Chc_triplets_identiques_a_chc_py()
    {
        var f = ChcFile.Load(TestData.Path(TestData.Chc));
        Assert.Equal(198, f.Triplets.Count);              // chc.py : 198
        Assert.Equal(163, f.PrimStart);                    // fichier court : primaires à 163…178
        Assert.True(f.HasGrays);
        // valeurs imprimées par chc.py (arrondies à 1e-4)
        Near(new Vec3(1.7015, 1.8144, 1.9734), f.Triplets[7], 1e-4);
        Near(new Vec3(317.086, 335.0039, 365.7076), f.Triplets[34], 1e-4);
        Near(new Vec3(172.7219, 89.0557, 7.993), f.Triplets[163], 1e-4);
        Near(new Vec3(252.019, 121.7741, 407.9347), f.Triplets[178], 1e-4);
    }

    // Valeurs de référence : port Python pur de score.py (même formules, sans numpy), exécuté sur les mêmes fichiers.
    [DataFact(TestData.Chc)]
    public void Score_identique_a_score_py_lglow()
    {
        var sc = Scoring.Score(ChcFile.Load(TestData.Path(TestData.Chc)).ToSet(), ColorTarget.Rec709G24);
        Assert.InRange(sc.WhiteY, 335.003855 - 1e-5, 335.003855 + 1e-5);
        AssertSeq(new[] { 0.877061, 1.362511, 1.170632, 1.345741, 1.208628, 1.397429, 0.879360, 0.943594, 0.705911, 1.031496 },
            sc.Grays().Select(p => p.DeltaE), 1e-5);
        AssertSeq(new[] { 5.185249, 4.835983, 3.218739, 4.910523, 5.354842, 5.576952 }, sc.PrimSec().Select(p => p.DeltaE), 1e-5);
        Assert.Equal(1.092236, sc.GrayStats.Mean, 3);
        Assert.Equal(5.576952, sc.PrimStats.Max, 3);
    }

    [DataFact(ChcLg)]
    public void Score_identique_a_score_py_lg()
    {
        var sc = Scoring.Score(ChcFile.Load(TestData.Path(ChcLg)).ToSet(), ColorTarget.Rec709G24);
        Assert.InRange(sc.WhiteY, 421.805019 - 1e-5, 421.805019 + 1e-5);
        AssertSeq(new[] { 0.867282, 1.358269, 1.097055, 1.271667, 1.186018, 1.498671, 1.219496, 1.408240, 1.289734, 1.307135 },
            sc.Grays().Select(p => p.DeltaE), 1e-5);
        AssertSeq(new[] { 0.182286, 0.486740, 0.311679, 1.029869, 0.502772, 0.351671 }, sc.PrimSec().Select(p => p.DeltaE), 1e-5);
    }

    [Fact]
    public void Chc_synthetique_disposition_longue_307()
    {
        // fichier fabriqué : 330 triplets, gris croissants, primaires plausibles à 307 (et du bruit à 163)
        var t = Enumerable.Range(0, 330).Select(_ => new Vec3(0, 0, 0)).ToArray();
        var m = ColorTarget.Rec709G24.Matrix;
        for (int k = 0; k < 10; k++) t[7 + 3 * k] = m * Vec3.All(Math.Pow((k + 1) / 10.0, 2.4)) * 300;
        for (int k = 0; k < 6; k++) t[307 + 3 * k] = m * ChcFile.PrimRgb[k] * 300;
        t[163] = new Vec3(1, 1, 1);
        var f = ChcFile.Parse(Fabricate(t));
        Assert.Equal(330, f.Triplets.Count);
        Assert.Equal(307, f.PrimStart);
        var sc = Scoring.Score(f.ToSet(), ColorTarget.Rec709G24);
        Assert.True(sc.AllStats.Max < 1e-4, $"cible parfaite → ΔE 0 ({sc.AllStats.Max})");
    }

    static byte[] Fabricate(Vec3[] triplets)
    {
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms);
        bw.Write(new byte[40]);
        foreach (var v in triplets) { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); bw.Write("taMCCxir"u8.ToArray()); bw.Write(new byte[17]); }
        return ms.ToArray();
    }

    // ── .ti3 / CGATS ───────────────────────────────────────────────────────

    [DataFact(TestData.Ti3)]
    public void Ti3_displaycal_lu_entierement()
    {
        var t = Ti3File.Load(TestData.Path(TestData.Ti3));
        Assert.Equal(1153, t.Patches.Count);
        Assert.True(t.Normalized);
        Assert.NotNull(t.Calibration);
        Assert.Equal(256, t.Calibration!.Rows.Count);
        Assert.Equal(337.819234, t.WhiteAbsolute!.Value.Y, 6);
        var w = t.Average(Vec3.All(1))!.Value;           // blanc répété : moyenne absolue proche de LUMINANCE_XYZ_CDM2
        Assert.InRange(w.Y, 336.5, 339.5);
        Assert.Equal("X-Rite i1 DisplayPro, ColorMunki Display", t.Table.Keyword("TARGET_INSTRUMENT"));
    }

    [Fact]
    public void Ti1_aller_retour()
    {
        var plan = MeasurementPlans.FullVerify();
        var tables = Cgats.Parse(MeasurementPlans.ToTi1(plan));
        var back = MeasurementPlans.FromTi1Table(tables.Single());
        Assert.Equal(plan.Count, back.Count);
        for (int i = 0; i < plan.Count; i++) Near(plan[i].Rgb, back[i].Rgb, 1e-8);
    }

    [Fact]
    public void Ti3_export_relu_identique()
    {
        var set = new MeasurementSet { Instrument = "test" };
        foreach (var p in MeasurementPlans.QuickVerify())
            set.Items.Add(new Measurement(p, Primaries.Rec709.RgbToXyz() * p.Rgb.Map(v => Math.Pow(v, 2.4)) * 250 + new Vec3(0.01, 0.01, 0.01)));
        var back = Ti3File.Parse(MeasurementIo.ToTi3(set)).ToSet();
        Assert.Equal(set.Items.Count, back.Items.Count);
        var a = Scoring.Score(set, ColorTarget.Rec709G24);
        var b = Scoring.Score(back, ColorTarget.Rec709G24);
        Assert.Equal(a.AllStats.Mean, b.AllStats.Mean, 5);
        Assert.Equal(250.01, back.White!.Xyz.Y, 4);
    }

    [DataFact(TestData.Argyll)]
    public void Targen_jeu_de_profilage_1000_patchs()
    {
        // targen ne touche qu'aux fichiers (aucune sonde) : on le lance dans un dossier temporaire.
        var dir = Directory.CreateTempSubdirectory("lutswitch-targen").FullName;
        try
        {
            var bin = ArgyllTools.Locate(TestData.Argyll)!;
            var r = new ProcessRunner().RunAsync(ArgyllTools.Exe(bin, "targen"), ArgyllTools.TargenArgs("prof", 1000), dir, TimeSpan.FromMinutes(3), default).Result;
            Assert.Equal(0, r.ExitCode);
            var plan = MeasurementPlans.FromTi1(Path.Combine(dir, "prof.ti1"));
            Assert.Equal(1000, plan.Count);
            Assert.Contains(plan, p => p.Rgb == Vec3.All(1));
            Assert.Contains(plan, p => p.Rgb == Vec3.All(0));
            Assert.True(plan.Count(p => p.Rgb.X == p.Rgb.Y && p.Rgb.Y == p.Rgb.Z) >= 33);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ── plans ──────────────────────────────────────────────────────────────

    [Fact]
    public void Plans_standard()
    {
        Assert.Equal(21, MeasurementPlans.Grays(21).Count);
        Assert.Equal(0.05, MeasurementPlans.Grays(21)[1].Rgb.X, 12);
        Assert.Equal(0.03125, MeasurementPlans.Grays(33)[1].Rgb.X, 12);
        Assert.Equal(24, MeasurementPlans.PrimariesSecondaries().Count);
        Assert.Equal(24, MeasurementPlans.ColorChecker().Count);
        Assert.Equal(21 + 6, MeasurementPlans.QuickVerify().Count);
        Assert.Equal(33 + 24 + 24, MeasurementPlans.FullVerify().Count);
        Assert.Equal(PatchKind.Secondary, MeasurementPlans.KindOf(new Vec3(0.5, 0.5, 0)));
        Assert.Equal(PatchKind.Primary, MeasurementPlans.KindOf(new Vec3(0, 0.75, 0)));
        Assert.Equal(PatchKind.Other, MeasurementPlans.KindOf(new Vec3(0.2, 0.5, 0.1)));
    }

    // ── spotread ───────────────────────────────────────────────────────────

    const string SpotOk = "Place instrument on spot to be measured,\nand hit [A-Z] to read white and setup FWA compensation (keyed to letter)\n" +
                          "[a-z] to read and make FWA compensated reading from keyed reference\n'r' to set reference, 's' to save spectrum,\n" +
                          "'h' to toggle high res., 'k' to do a calibration\nHit ESC or Q to exit, any other key to take a reading:\n" +
                          " Result is XYZ: 317.086012 335.003921 365.707644, D50 Lab: 100.000000 0.123456 -0.654321\n" +
                          "                           CCT = 6560K (Delta E 1.234567)\n";

    [Fact]
    public void Spotread_lecture_et_erreurs()
    {
        var v = Spotread.Parse(SpotOk, out var err);
        Assert.Null(err);
        Near(new Vec3(317.086012, 335.003921, 365.707644), v!.Value, 1e-9);
        Assert.Null(Spotread.Parse("Setting up the instrument\nNo instruments found\n", out err));
        Assert.Contains("No instruments", err);
        Assert.Null(Spotread.Parse("", out err));
        Assert.NotNull(err);
        // plusieurs lectures : la dernière gagne
        Assert.Equal(2.0, Spotread.Parse("Result is XYZ: 1 1 1, D50\nResult is XYZ: 2 2.0 2e0, D50", out _)!.Value.Y);
    }

    sealed class FakeRunner : IProcessRunner
    {
        public readonly List<(string Exe, string[] Args)> Calls = new();
        public string Output = SpotOk;
        public Task<ProcResult> RunAsync(string exe, IReadOnlyList<string> args, string? wd, TimeSpan t, CancellationToken ct)
        {
            Calls.Add((exe, args.ToArray()));
            return Task.FromResult(new ProcResult(0, Output, "", false));
        }
    }

    [Fact]
    public async Task Spotread_ligne_de_commande()
    {
        var run = new FakeRunner();
        var probe = new SpotreadProbe(@"C:\argyll\bin", new ProbeOptions { Correction = @"C:\c\LG WOLED.ccss", Port = 2 }, run);
        var xyz = await probe.ReadAsync(default);
        Assert.Equal(335.003921, xyz.Y, 6);
        var (exe, a) = run.Calls.Single();
        Assert.Equal(@"C:\argyll\bin\spotread.exe", exe);
        Assert.Equal(new[] { "-e", "-O", "-c2", "-yr", "-X", @"C:\c\LG WOLED.ccss" }, a);   // chemin avec espaces : un seul argument
        run.Output = "Instrument initialisation failed";
        await Assert.ThrowsAsync<ProbeException>(() => probe.ReadAsync(default));
        var d = Dispread.Args(new ProbeOptions(), "prof");
        Assert.Equal(new[] { "-v", "-d1", "-c1", "-yr", "-P0.5,0.5,1", "-F", "-Iw", "prof" }, d);
    }

    // ── mires ──────────────────────────────────────────────────────────────

    [Fact]
    public void Apl_constant()
    {
        var s = new PatternSettings { WindowArea = 0.10, TargetApl = 0.18, Background = BackgroundMode.ConstantApl };
        foreach (var p in MeasurementPlans.Grays(21).Concat(MeasurementPlans.PrimariesSecondaries()))
        {
            double bg = Apl.BackgroundFor(p, s);
            Assert.InRange(bg, 0, 1);
            double apl = Apl.Resulting(p, bg, s);
            // la mire seule (10 % de surface) ne dépasse jamais 10 % d'APL < 18 % : l'APL est tenu exactement
            Assert.Equal(0.18, apl, 9);
        }
        var big = s with { WindowArea = 0.5 };
        var white = new Patch("blanc", Vec3.All(1), PatchKind.White);
        Assert.Equal(0, Apl.BackgroundFor(white, big));      // 50 % de blanc > APL visé → fond noir
        Assert.Equal(0, Apl.BackgroundFor(white, s with { Background = BackgroundMode.Black }));
        Assert.Equal(0.2, Apl.BackgroundFor(white, s with { Background = BackgroundMode.FixedGray, BackgroundLevel = 0.2 }));
    }

    [Fact]
    public void Mires_geometrie_et_codes_10_bits()
    {
        var (x, y, w, h) = Apl.Rect(2560, 1440, 0.10);
        Assert.InRange(w * h / (2560.0 * 1440), 0.099, 0.101);
        Assert.Equal((2560 - w) / 2, x);
        Assert.Equal((1440 - h) / 2, y);
        Assert.Equal(0xC0000000u | 1023u | (512u << 10) | (0u << 20), Apl.Pack1010102(new Vec3(1, 0.5, 0)));  // 511,5 → 512
        Assert.Equal(0xFF000000u | 255u | (128u << 8), Apl.Pack8888(new Vec3(1, 0.5, 0)));
        var p = new Patch("x", new Vec3(0.1, 0.5, 1), PatchKind.Other);
        Assert.Equal(102, p.Code(0));  // 102,3
        Assert.Equal(512, p.Code(1));
        Assert.Equal(1023, p.Code(2));
        Assert.Equal(26, p.Code(0, 8)); // 25,5 → 26 (comme madTPG/HCFR)
    }

    // ── session de mesure sur écran simulé ─────────────────────────────────

    [DataFact(TestData.Icc)]
    public async Task Session_simulee_moyenne_et_progression()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var sim = new SimulatedDisplay(model, 335) { NoiseY = 0.01, NoiseXy = 0.0005 };
        var settle = new List<TimeSpan>();
        var plan = MeasurementPlans.Grays10();
        var reports = new List<MeasureProgress>();
        var session = new MeasureSession(sim, sim, new PatternSettings { Readings = 4, Settle = TimeSpan.FromMilliseconds(700) },
            (t, _) => { settle.Add(t); return Task.CompletedTask; });
        var set = await session.RunAsync(plan, new SyncProgress<MeasureProgress>(reports.Add));
        Assert.Equal(10, set.Items.Count);
        Assert.Equal(10, reports.Count);
        Assert.Equal(10, settle.Count);
        Assert.All(settle, t => Assert.Equal(700, t.TotalMilliseconds));
        Assert.All(set.Items, m => Assert.Equal(4, m.Samples));
        Assert.All(set.Items, m => Assert.True(m.StdY > 0));
        Assert.Null(sim.Current);  // écran remis à vide à la fin
        // moyenne de 4 lectures bruitées : proche de la valeur exacte
        foreach (var m in set.Items)
        {
            var exact = sim.Exact(m.Patch);
            Assert.InRange(m.Xyz.Y / exact.Y, 0.97, 1.03);
            Assert.InRange(Math.Abs(m.Chroma.x - Xy.FromXYZ(exact).x), 0, 0.002);   // critère étape 2 : ±0,002 en xy
            Assert.InRange(Math.Abs(m.Chroma.y - Xy.FromXYZ(exact).y), 0, 0.002);
        }
    }

    [Fact]
    public async Task Plus_de_lectures_sur_les_mires_sombres()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var sim = new SimulatedDisplay(model, 335) { NoiseY = 0.01, NoiseXy = 0.0005 };
        var set = await new MeasureSession(sim, sim, new PatternSettings { Readings = 3, DarkReadings = 6, Settle = TimeSpan.Zero }).RunAsync(MeasurementPlans.Grays10());
        Assert.All(set.Items, m => Assert.Equal(Math.Max(m.Patch.Rgb.X, Math.Max(m.Patch.Rgb.Y, m.Patch.Rgb.Z)) < 0.2 ? 6 : 3, m.Samples));
        Assert.Contains(set.Items, m => m.Samples == 6);
    }

    [Fact]
    public async Task Lectures_adaptatives_s_arretent_quand_elles_concordent()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        var calm = new SimulatedDisplay(model, 335);                                   // sans bruit : 2 lectures suffisent
        var set = await new MeasureSession(calm, calm, new PatternSettings { Readings = 3, DarkReadings = 6, Settle = TimeSpan.Zero, Adaptive = true }).RunAsync(MeasurementPlans.Grays10());
        Assert.All(set.Items, m => Assert.Equal(2, m.Samples));
        var noisy = new SimulatedDisplay(model, 335, 3) { NoiseY = 0.03 };            // bruit fort : on va jusqu'au maximum
        set = await new MeasureSession(noisy, noisy, new PatternSettings { Readings = 3, DarkReadings = 6, Settle = TimeSpan.Zero, Adaptive = true }).RunAsync(MeasurementPlans.Grays10());
        Assert.Contains(set.Items, m => m.Samples == 6);
    }

    sealed class SyncProgress<T> : IProgress<T>
    {
        readonly Action<T> _a;
        public SyncProgress(Action<T> a) => _a = a;
        public void Report(T v) => _a(v);
    }

    /// <summary>
    /// Simulation comparée aux mesures citées dans la spec (§3, HCFR, Rec709 γ2.4, mode Gamer 1) :
    /// sans correction, gris 1,12 / 2,23 et prim./sec. 4,04 / 5,94 ; base v2 : gris 0,66–0,79 / 1,48, prim. 0,95–1,16.
    /// Le modèle ICC (profil DisplayCAL) doit retrouver l'ordre de grandeur ; l'écart restant est la raison d'être de la boucle fermée.
    /// </summary>
    [DataFact(TestData.Icc, TestData.NvBaseV2, TestData.NvBaseV5)]
    public async Task Simulation_proche_des_mesures_de_la_spec()
    {
        var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
        async Task<ScoreResult> Run(NvBase? b)
        {
            var sim = new SimulatedDisplay(model, 335) { Base = b };
            var set = await new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero })
                .RunAsync(MeasurementPlans.Grays10().Concat(MeasurementPlans.PrimariesSecondaries(1.0)).ToList());
            return Scoring.Score(set, ColorTarget.Rec709G24);
        }
        var none = await Run(null);
        Assert.InRange(none.PrimStats.Mean, 4.04 - 0.15, 4.04 + 0.15);
        Assert.InRange(none.PrimStats.Max, 5.94 - 0.15, 5.94 + 0.15);
        Assert.InRange(none.GrayStats.Mean, 1.12 - 0.25, 1.12 + 0.25);
        Assert.InRange(none.GrayStats.Max, 2.23 - 0.3, 2.23 + 0.3);

        var v2 = await Run(NvBase.Load(TestData.Path(TestData.NvBaseV2)));
        Assert.InRange(v2.GrayStats.Mean, 0.3, 0.9);
        Assert.InRange(v2.GrayStats.Max, 0.8, 1.6);
        Assert.InRange(v2.PrimStats.Mean, 0.8, 1.6);
        var v5 = await Run(NvBase.Load(TestData.Path(TestData.NvBaseV5)));
        Assert.True(v5.PrimStats.Mean < none.PrimStats.Mean / 2);

        var md = MeasureReport.Markdown(v5, "v5 simulée", none);
        Assert.Contains("Gris 10–100 %", md);
        Assert.Contains("| 50 % |", md);
        Assert.Contains("avant", md);
    }

    [DataFact(TestData.Icc)]
    public void Simulation_10_bits_identique_a_8_bits_sur_codes_communs()
    {
        // code 8 bits c ↔ code 10 bits c*4 + c/64 : la degamma lue est la même entrée, donc la sortie aussi.
        var b = NvBase.Load(TestData.Path(TestData.NvBaseV5));
        foreach (var c in new[] { 0, 1, 26, 64, 128, 200, 255 })
        {
            int k = NvBase.Index8(c);
            Near(b.Simulate8(c, c, c), b.Simulate10(k, k, k), 1e-12);
        }
    }

    static void Near(Vec3 a, Vec3 b, double tol)
    {
        Assert.InRange(Math.Abs(a.X - b.X), 0, tol);
        Assert.InRange(Math.Abs(a.Y - b.Y), 0, tol);
        Assert.InRange(Math.Abs(a.Z - b.Z), 0, tol);
    }

    static void AssertSeq(double[] expected, IEnumerable<double> actual, double tol)
    {
        var a = actual.ToArray();
        Assert.Equal(expected.Length, a.Length);
        for (int i = 0; i < a.Length; i++) Assert.True(Math.Abs(expected[i] - a[i]) <= tol, $"[{i}] attendu {expected[i]} obtenu {a[i]}");
    }
}
