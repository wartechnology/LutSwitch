using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 3 : vérification + boucle fermée gris/blanc (méthode §3), sans matériel.</summary>
public class Step3ClosedLoopTests
{
    readonly ITestOutputHelper _out;
    public Step3ClosedLoopTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Pchip_comme_scipy()
    {
        var p = new Pchip(new[] { 0.0, 1, 2 }, new[] { 0.0, 1, 4 });
        Assert.Equal(0, p[0], 12); Assert.Equal(1, p[1], 12); Assert.Equal(4, p[2], 12);
        Assert.Equal(0.3125, p[0.5], 12);   // d = (0 ; 1,5 ; 4)
        Assert.Equal(2.1875, p[1.5], 12);
        Assert.Equal(6.0625, p[2.5], 12);   // extrapolation par le polynôme du dernier intervalle
        var lin = new Pchip(new[] { 0.0, 0.3, 1 }, new[] { 1.0, 1.3, 2.0 });
        Assert.Equal(1.65, lin[0.65], 12);  // données linéaires → reste linéaire
        // monotone : pas de dépassement sur un échelon
        var step = new Pchip(new[] { 0.0, 1, 2, 3 }, new[] { 0.0, 0, 1, 1 });
        for (double x = 0; x <= 3; x += 0.01) Assert.InRange(step[x], -1e-12, 1 + 1e-12);
    }

    [DataFact(TestData.NvBaseV3, TestData.NvBaseV4, TestData.NvBaseV5)]
    public void Blanc_reproduit_v3_vers_v4_et_v5()
    {
        var v3 = NvBase.Load(TestData.Path(TestData.NvBaseV3));
        var t4 = new Vec3(0.998249, 0.992476, 0.992653);                                   // make_v4.py
        var t5 = new Vec3(0.998249, 0.992476 * (1 - 0.0037), 0.992653 * (1 - 0.0066));     // make_v5.py
        foreach (var (target, file) in new[] { (t4, TestData.NvBaseV4), (t5, TestData.NvBaseV5) })
        {
            var mine = ClosedLoop.WhiteBlend(v3, target, 230);
            var refb = NvBase.Load(TestData.Path(file));
            double max = 0;
            for (int k = 0; k < 3; k++)
                for (int i = 0; i < NvBase.N; i++) max = Math.Max(max, Math.Abs(mine.Regamma[k][i] - refb.Regamma[k][i]));
            Assert.True(max < 1e-8, $"{file} : écart regamma {max:E2}");   // fichiers écrits à 1e-8
        }
    }

    [DataFact(TestData.NvBaseV2, TestData.NvBaseV3)]
    public void Ratio_blanc_de_fitH3_coherent()
    {
        // fitH3 : ratio du blanc (1 ; 0,99310562 ; 0,99456487) amorti à 70 % → la sortie au blanc v3/v2 doit valoir 1 + 0,7·(r − 1).
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));
        var v3 = NvBase.Load(TestData.Path(TestData.NvBaseV3));
        var w2 = v2.Simulate8(255, 255, 255); var w3 = v3.Simulate8(255, 255, 255);
        Assert.Equal(1.0, w3.X / w2.X, 4);
        Assert.Equal(1 + 0.7 * (0.99310562 - 1), w3.Y / w2.Y, 4);
        Assert.Equal(1 + 0.7 * (0.99456487 - 1), w3.Z / w2.Z, 4);
    }

    static IccDisplayModel Model() => new(IccFile.Load(TestData.Path(TestData.Icc)));

    [DataFact(TestData.Icc, TestData.NvBaseV2)]
    public void Gris_deja_justes_regamma_inchangee()
    {
        var model = Model();
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));
        var o = new ClosedLoopOptions();
        var set = new MeasurementSet();
        foreach (var p in MeasurementPlans.Grays10())
            set.Items.Add(new Measurement(p, o.Target.WhiteUnit * o.Target.Eotf(p.Rgb.X) * 300));
        var (nb, steps) = ClosedLoop.GrayStep(v2, set, model, ClosedLoop.ModelCalibration.FromScale(300), o);
        Assert.All(steps, s => Assert.True(s.WithinNoise));
        for (int k = 0; k < 3; k++)
            for (int i = 0; i < NvBase.N; i++) Assert.Equal(v2.Regamma[k][i], nb.Regamma[k][i], 12);
    }

    [DataFact(TestData.Icc, TestData.NvBaseV2)]
    public async Task Une_iteration_sans_amortissement_atteint_la_cible_si_modele_exact()
    {
        var model = Model();
        double nits = 335, scale = nits / model.ToXyz(Vec3.All(1)).Y;
        var sim = new SimulatedDisplay(model, nits) { Base = NvBase.Load(TestData.Path(TestData.NvBaseV2)) };
        var o = new ClosedLoopOptions { Damping = 1, NoiseY = 0, NoiseXy = 0 };
        var before = await Measure(sim, sim.Base!);
        var (nb, _) = ClosedLoop.GrayStep(sim.Base!, before, model, ClosedLoop.ModelCalibration.FromScale(scale), o);
        var after = await Measure(sim, nb);
        var s0 = Scoring.Score(before, o.Target); var s1 = Scoring.Score(after, o.Target);
        _out.WriteLine($"gris avant {s0.GrayStats} après {s1.GrayStats}");
        // tous les paliers 10–90 % sur la cible (le blanc n'est pas touché par l'étape gris)
        Assert.All(s1.Grays().Where(g => g.M.Patch.Rgb.X < 1), g => Assert.True(g.DeltaE < 0.35, $"{g.M.Patch.Label} ΔE {g.DeltaE:0.00}"));
        Assert.True(s1.GrayStats.Mean < s0.GrayStats.Mean);
    }

    static Task<MeasurementSet> Measure(SimulatedDisplay sim, NvBase b)
    {
        sim.Base = b;
        return new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero, Readings = 3 }).RunAsync(MeasurementPlans.Grays10());
    }

    /// <summary>
    /// Critère étape 3 (en simulation) : reproduire v2 → v5. L'écran « réel » simulé diffère du modèle (gamma par canal,
    /// réponse ~4× plus faible que le modèle près du maximum, bruit OLED 1 % / ±0,0005 xy) ; partant de la base v2,
    /// la boucle doit amener les gris vers ΔE ≈ 0,3 et le blanc sur D65 à la précision de la sonde, puis s'arrêter seule.
    /// </summary>
    [DataFact(TestData.Icc, TestData.NvBaseV2)]
    public async Task Boucle_complete_ecran_different_du_modele()
    {
        var model = Model();
        double nits = 335, scale = nits / model.ToXyz(Vec3.All(1)).Y;
        static double Woled(double s) => s < 0.9 ? s : 0.9 + (s - 0.9) * 0.25 + 0.75 * (s - 0.9) * (s - 0.9) * 0;  // sommet 4× moins réactif
        var sim = new SimulatedDisplay(model, nits, seed: 7)
        {
            NoiseY = 0.01, NoiseXy = 0.0005,
            Distort = s => new Vec3(Woled(Math.Pow(s.X, 1.03)), Woled(Math.Pow(s.Y, 0.985)), Woled(Math.Pow(s.Z, 1.02))),
        };
        var o = new ClosedLoopOptions();
        var runner = new ClosedLoopRunner(model, ClosedLoop.ModelCalibration.FromScale(scale), ClosedLoop.ModelPrimaries(model, scale), o, _out.WriteLine)
        { MaxIterations = 8 };
        var res = await runner.RunAsync(NvBase.Load(TestData.Path(TestData.NvBaseV2)), (b, ct) => Measure(sim, b));
        _out.WriteLine("arrêt : " + res.StopReason);
        var first = res.History[0].Score;
        var best = res.BestIteration.Score;
        _out.WriteLine($"v2 : gris {first.GrayStats}, blanc {first.WhiteXy}  →  meilleur (itération {res.BestIteration.Index}) : gris {best.GrayStats}, blanc {best.WhiteXy}");
        Assert.True(best.GrayStats.Mean < first.GrayStats.Mean * 0.6, "les gris doivent nettement s'améliorer");
        Assert.True(best.GrayStats.Mean < 0.4, $"gris ≈ 0,3 attendu, obtenu {best.GrayStats.Mean:0.00}");

        // blanc : mesure exacte (sans bruit) de la meilleure base, à la précision de la sonde
        sim.NoiseY = 0; sim.NoiseXy = 0;
        var exact = await Measure(sim, res.Best);
        var wxy = Scoring.Score(exact, o.Target).WhiteXy;
        Assert.InRange(Math.Abs(wxy.x - 0.3127), 0, 0.0015);
        Assert.InRange(Math.Abs(wxy.y - 0.3290), 0, 0.0015);
        Assert.True(res.History.Count <= 9);
        Assert.False(string.IsNullOrEmpty(res.StopReason));
    }

    /// <summary>
    /// Constaté à la sonde (10/12/2026) : le blanc du LG bouge à peine au 1er pas (dans le bruit), la sensibilité tombait à 0,1
    /// et le pas suivant, ×10, envoyait le blanc à x 0,3244 / −12 % de luminance. Écran simulé presque insensible au sommet :
    /// aucune itération ne doit plus déplacer le blanc de façon démesurée.
    /// </summary>
    [DataFact(TestData.Icc, TestData.NvBaseV2)]
    public async Task Blanc_peu_reactif_pas_de_saut()
    {
        var model = Model();
        double nits = 409, scale = nits / model.ToXyz(Vec3.All(1)).Y;
        static double Flat(double s) => s < 0.9 ? s : 0.9 + (s - 0.9) * 0.05;   // sommet 20× moins réactif que le modèle
        var sim = new SimulatedDisplay(model, nits, seed: 11) { NoiseY = 0.01, NoiseXy = 0.0005, Distort = s => new Vec3(Flat(s.X), Flat(s.Y), Flat(s.Z)) };
        var o = new ClosedLoopOptions();
        var runner = new ClosedLoopRunner(model, ClosedLoop.ModelCalibration.FromScale(scale), ClosedLoop.ModelPrimaries(model, scale), o, _out.WriteLine) { MaxIterations = 6 };
        var res = await runner.RunAsync(NvBase.Load(TestData.Path(TestData.NvBaseV2)), (b, ct) => Measure(sim, b));
        _out.WriteLine("arrêt : " + res.StopReason);
        var w0 = res.History[0].Score;
        foreach (var h in res.History)
        {
            _out.WriteLine($"  {h.Index} : blanc {h.Score.WhiteXy} Y {h.Score.WhiteY:0.0}, sensibilité {h.White?.Sensitivity}");
            Assert.InRange(Math.Abs(h.Score.WhiteXy.x - w0.WhiteXy.x), 0, 0.004);
            Assert.InRange(h.Score.WhiteY / w0.WhiteY, 0.95, 1.05);
            if (h.White is { Skipped: false } w) Assert.True(w.Sensitivity.X >= 0.25 && w.Sensitivity.Y >= 0.25 && w.Sensitivity.Z >= 0.25);
        }
    }

    /// <summary>Applique la base sur l'écran simulé ; peut « oublier » de l'appliquer pour tester la vérification.</summary>
    sealed class SimApplier : IBaseApplier
    {
        readonly SimulatedDisplay _sim;
        public bool Broken;
        public int Applied;
        public SimApplier(SimulatedDisplay s) => _sim = s;
        public BaseCheck Apply(NvBase? b) { Applied++; if (!Broken) _sim.Base = b; return Check(b); }
        public BaseCheck Check(NvBase? expected) =>
            _sim.Base == null ? new BaseCheck(false, false, double.NaN, "pipeline NVIDIA NEUTRE")
            : expected != null && ReferenceEquals(_sim.Base, expected) ? new BaseCheck(true, true, 0, "ok") : new BaseCheck(true, false, 1, "autre base");
    }

    [DataFact(TestData.Icc, TestData.NvBaseV2)]
    public async Task Calibrateur_verification_natif_et_boucle()
    {
        var model = Model();
        var sim = new SimulatedDisplay(model, 335, seed: 3) { NoiseY = 0.005, NoiseXy = 0.0003, Distort = s => new Vec3(Math.Pow(s.X, 1.02), s.Y, Math.Pow(s.Z, 0.98)) };
        var nv = new SimApplier(sim);
        var cal = new Calibrator(nv, new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero }), _out.WriteLine);
        var v2 = NvBase.Load(TestData.Path(TestData.NvBaseV2));

        // base non appliquée → la vérification le signale (piège « Clamped décoché »)
        var ver = await cal.VerifyAsync(v2, MeasurementPlans.QuickVerify(), ColorTarget.Rec709G24);
        Assert.False(ver.Check.Ok);
        Assert.Contains("NEUTRE", ver.Markdown);

        // mesure native (base neutre) puis restauration de la base
        nv.Apply(v2);
        var (mcal, prim, natSet) = await cal.MeasureNativeAsync(model, v2);
        Assert.Same(v2, sim.Base);
        Assert.Equal(13, natSet.Items.Count);
        Assert.True(prim.Col(0).X > prim.Col(0).Y);   // rouge natif

        var res = await cal.LoopAsync(v2, model, mcal, prim, new ClosedLoopOptions(), 6);
        _out.WriteLine(Calibrator.LoopReport(res));
        Assert.True(res.BestIteration.Score.GrayStats.Mean < res.History[0].Score.GrayStats.Mean);
        Assert.True(res.BestIteration.Score.GrayStats.Mean < 0.4);
        var after = await cal.VerifyAsync(res.Best, MeasurementPlans.QuickVerify(), ColorTarget.Rec709G24, ver.Score);
        Assert.Contains("avant", after.Markdown);

        nv.Broken = true;   // l'application échoue : la boucle s'arrête au lieu de mesurer n'importe quoi
        await Assert.ThrowsAsync<InvalidOperationException>(() => cal.LoopAsync(NvBase.Load(TestData.Path(TestData.NvBaseV2)), model, mcal, prim, new ClosedLoopOptions(), 2));
    }
}