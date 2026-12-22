using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Report;

namespace LutSwitch.Core.Wizard;

public enum DisplayTech { Woled, QdOled, Lcd, LcdWide }

public enum WizardPath
{
    /// <summary>Affiner : boucle fermée gris/blanc sur la base existante.</summary>
    Refine,
    /// <summary>Complet : profil Argyll → LUT 3D → base optimisée → résidu → boucle.</summary>
    Full,
}

/// <summary>Conseils et estimations de l'assistant (textes localisés, sans accès matériel).</summary>
public static class WizardAdvice
{
    public static DisplayTech ParseTech(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "qdoled" or "qd-oled" => DisplayTech.QdOled,
        "lcd" => DisplayTech.Lcd,
        "lcdwide" or "lcd-wide" or "wide" => DisplayTech.LcdWide,
        _ => DisplayTech.Woled,
    };

    public static string Key(DisplayTech t) => t switch
    {
        DisplayTech.QdOled => "qdoled", DisplayTech.Lcd => "lcd", DisplayTech.LcdWide => "lcdwide", _ => "woled",
    };

    public static bool IsOled(DisplayTech t) => t is DisplayTech.Woled or DisplayTech.QdOled;

    /// <summary>Une correction spectrale est fortement recommandée hors LCD LED blanc (sonde colorimètre étalonnée sur LCD).</summary>
    public static bool CorrectionRecommended(DisplayTech t) => t != DisplayTech.Lcd;

    public static string SettingsText(DisplayTech t) =>
        Loc.T("wiz.settings.common") + (IsOled(t) ? "\n" + Loc.T("wiz.settings.oled") : "");

    /// <summary>Durée d'une lecture : lancement de spotread + intégration (~1,5 s), plus le délai de stabilisation.</summary>
    public static TimeSpan PerPatch(CalibrationSettings c) => TimeSpan.FromMilliseconds(c.SettleMs + Math.Max(1, c.Readings) * 1500);

    /// <summary>Nombre de mires lues par spotread pour un parcours (hors profilage dispread).</summary>
    public static int SpotPatches(WizardPath p, CalibrationSettings c)
    {
        int native = MeasurementPlans.Grays10().Count + 3;
        int loop = Math.Max(1, c.MaxIterations - 2) * MeasurementPlans.Grays10().Count;   // arrêt habituel en 3–5 itérations
        int verify = MeasurementPlans.QuickVerify().Count;
        return native + loop + verify;
    }

    public static TimeSpan Estimate(WizardPath p, CalibrationSettings c)
    {
        var t = PerPatch(c) * SpotPatches(p, c);
        if (p == WizardPath.Full)
            t += TimeSpan.FromSeconds(c.ProfilingPatches * 1.3)   // dispread : ~1,3 s par patch
               + TimeSpan.FromMinutes(4);                          // colprof + collink + optimisation
        return t;
    }

    public static string Minutes(TimeSpan t) => Loc.F("common.minutes", Math.Max(1, (int)Math.Round(t.TotalMinutes)));
}

/// <summary>Profilage complet (sonde + Argyll) : remplaçable en test.</summary>
public interface IProfilingBackend
{
    /// <summary>Mesure le jeu de profilage (base GPU neutre) et calcule le profil ICC de l'écran. Renvoie le .icm.</summary>
    Task<string> MeasureAndProfileAsync(string workDir, IProgress<string>? log, CancellationToken ct);
    /// <summary>LUT 3D de la cible depuis le profil. Renvoie le .cube.</summary>
    Task<string> LinkAsync(string icc, string workDir, ColorTarget target, int size, CancellationToken ct);
}

/// <summary>Profilage réel : targen → dispread → colprof → collink (ArgyllCMS, exécutables externes).</summary>
public sealed class ArgyllProfilingBackend : IProfilingBackend
{
    readonly string _bin;
    readonly ProbeOptions _probe;
    readonly int _argyllDisplay, _patches;
    readonly Action<string> _log;
    /// <summary>Appelé avant dispread : libérer la sonde si une session spotread la tient.</summary>
    public Action? BeforeMeasure { get; init; }
    /// <summary>Identité de l'écran mesuré (« chemin|nom »), notée à côté des mesures pour pouvoir les réutiliser.</summary>
    public string? ScreenId { get; init; }
    /// <summary>Mesures dispread déjà faites (.ti3) à réutiliser au lieu de remesurer.</summary>
    public string? ReuseTi3 { get; init; }

    public ArgyllProfilingBackend(string argyllBin, ProbeOptions probe, int argyllDisplay, int patches, Action<string>? log = null)
    {
        _bin = argyllBin; _probe = probe; _argyllDisplay = argyllDisplay; _patches = patches; _log = log ?? (_ => { });
    }

    public async Task<string> MeasureAndProfileAsync(string workDir, IProgress<string>? log, CancellationToken ct)
    {
        if (ReuseTi3 != null)
        {
            _log($"mesures réutilisées : {ReuseTi3}");
            // visible dans la fenêtre : rien n'est mesuré ici, seul le calcul tourne (l'écran reste noir)
            log?.Report(Loc.Pick($"aucune mesure : calcul du profil à partir des mesures du {File.GetLastWriteTime(ReuseTi3):g} (1 à 3 min)…", $"nothing to measure: computing the profile from the measurements of {File.GetLastWriteTime(ReuseTi3):g} (1 to 3 min)…"));
            var icc = await new Lut3DBuilder(_bin, log: _log).ProfileAsync(ReuseTi3, workDir, "ecran", ct);
            log?.Report(Loc.Pick("profil calculé ; LUT 3D et base GPU ensuite, puis affinage à la sonde (gris)", "profile computed; 3D LUT and GPU base next, then grey refinement with the probe"));
            return icc;
        }
        var run = new ProfilingRun(_bin);
        await run.ChartAsync(workDir, "ecran", _patches, ct);
        if (ScreenId != null) File.WriteAllText(Path.Combine(workDir, ProfilingReuse.Marker), ScreenId);
        BeforeMeasure?.Invoke();
        var ti3 = await run.MeasureAsync(workDir, "ecran", _probe, _argyllDisplay, log, ct);
        return await new Lut3DBuilder(_bin, log: _log).ProfileAsync(ti3, workDir, "ecran", ct);
    }

    public Task<string> LinkAsync(string icc, string workDir, ColorTarget target, int size, CancellationToken ct) =>
        new Lut3DBuilder(_bin, log: _log).LinkAsync(icc, workDir, "lut_" + target.Name.Replace(" ", "_").Replace("γ", "g"), Lut3DOptions.For(target) with { Size = size }, ct);
}

public sealed record WizardProgress(int Step, string Message, double Fraction = double.NaN);

/// <summary>
/// Aperçu des gains : simulation sur le modèle (profil) de l'écran nu, de la base de départ seule (jeux) et base + résidu (bureau) ;
/// puis gris réellement mesurés au début et à la fin de la boucle (le profil ignore la dérive que la boucle corrige).
/// </summary>
public sealed record WizardPreview(ScoreResult Before, ScoreResult Game, ScoreResult? Desktop)
{
    public Stats? MeasuredGraysStart { get; init; }
    public Stats? MeasuredGraysEnd { get; init; }
}

public sealed class WizardOutcome
{
    public required string WorkDir { get; init; }
    public required WizardPath Path { get; init; }
    public string? Icc { get; set; }
    public string? Lut { get; set; }
    public required NvBase Base { get; set; }
    public string? BaseFile { get; set; }
    public string? Residual { get; set; }
    public WizardPreview? Preview { get; set; }
    public ClosedLoopResult? Loop { get; set; }
    /// <summary>Affinage des gris et du blanc de la LUT à la sonde (calibration complète, option RefineGrays).</summary>
    public GrayRefineResult? GrayRefine { get; set; }
    /// <summary>Base GPU mesurée et corrigée à travers la carte (option RefineBase).</summary>
    public BaseRefineResult? BaseRefine { get; set; }
    public VerifyResult? Verify { get; set; }
    public string? Report { get; set; }
}

/// <summary>Options internes (réduites en test pour aller vite).</summary>
public sealed record WizardTuning
{
    public BaseOptimizerOptions Phase1 { get; init; } = new() { GridStep = 4, Iterations = 1500 };
    public BaseOptimizerOptions Phase2 { get; init; } = new() { GridStep = 4, Iterations = 900, Reach = 30000 };
    public bool SkipLoop { get; init; }
}

/// <summary>
/// Moteur de l'assistant « Calibrer mon écran » (étapes 3 à 5 de l'interface). Matériel injecté :
/// mires + sonde (<see cref="MeasureSession"/>), application NVAPI (<see cref="IBaseApplier"/>), profilage (<see cref="IProfilingBackend"/>).
/// En cas d'erreur ou d'annulation, la base précédente (ou le neutre) est remise.
/// </summary>
public sealed class CalibrationWizard
{
    readonly IBaseApplier _nv;
    readonly MeasureSession _session;
    readonly IProfilingBackend? _profiling;
    readonly CalibrationSettings _c;
    readonly WizardTuning _tune;

    public CalibrationWizard(IBaseApplier nv, MeasureSession session, IProfilingBackend? profiling, CalibrationSettings c, WizardTuning? tuning = null)
    {
        _nv = nv; _session = session; _profiling = profiling; _c = c; _tune = tuning ?? new WizardTuning();
    }

    /// <summary>
    /// Mesure + calcul. <paramref name="icc"/> = profil actuel (parcours Affiner) ; <paramref name="currentBase"/> = base appliquée
    /// actuellement (point de départ d'Affiner, remise en cas d'échec) ; <paramref name="lut"/> = LUT complète actuelle (pour le résidu).
    /// </summary>
    public async Task<WizardOutcome> RunAsync(WizardPath path, ColorTarget target, string outputDir, string? icc, NvBase? currentBase, string? lut,
        IProgress<WizardProgress>? progress = null, CancellationToken ct = default)
    {
        var work = System.IO.Path.Combine(outputDir, $"calibration-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(work);
        void P(string m, double f = double.NaN) => progress?.Report(new WizardProgress(path == WizardPath.Full && f < 0.5 ? 3 : 4, m, f));
        try
        {
            NvBase start;
            if (path == WizardPath.Full)
            {
                if (_profiling == null) throw new InvalidOperationException(Loc.Pick("profilage indisponible (ArgyllCMS introuvable)", "profiling not available (ArgyllCMS not found)"));
                var n = _nv.Apply(null);
                if (n.Active) throw new InvalidOperationException(Loc.Pick("impossible de neutraliser la base GPU : ", "could not remove the GPU base: ") + n.Detail);
                P(_profiling is ArgyllProfilingBackend { ReuseTi3: not null } ? Loc.Pick("calcul à partir des mesures existantes…", "computing from existing measurements…") : Loc.Pick("profilage de l'écran (mesure ~20 min)…", "profiling the display (~20 min of measurement)…"), 0.05);
                icc = await _profiling.MeasureAndProfileAsync(work, new Progress<string>(s => P(s)), ct);
                P(Loc.Pick("LUT 3D…", "3D LUT…"), 0.5);
                lut = await _profiling.LinkAsync(icc, work, target, _c.LutSize, ct);
                var pcs = new PcsDisplayModel(new IccDisplayModel(IccFile.Load(icc)));
                var cube = CubeLut.Load(lut);
                P(Loc.Pick("optimisation de la base GPU…", "optimising the GPU base…"), 0.55);
                var th = BaseParams.InitNovideo(pcs.Icc, target.Primaries, target.Gamma);
                th = new BaseOptimizer(pcs, cube, _tune.Phase1).Optimize(th, ct);
                // 2e phase (atteignabilité base + résidu) seulement si la base est voulue pour l'Hybride : elle élargit la matrice
                // et éloigne les couleurs de la base seule (ex. VA à boîtes quantiques : ΔE prim./sec. 1,2 → 2,0)
                bool hybrid = _c.HybridBase && _tune.Phase2.Iterations > 0;
                if (hybrid) th = new BaseOptimizer(pcs, cube, _tune.Phase2).Optimize(th, ct);
                start = BaseParams.ToNvBase(th, $"base GPU optimisée par l'assistant LutSwitch ({DateTime.Now:yyyy-MM-dd HH:mm})",
                    hybrid ? "optimisée pour l'Hybride (couleurs atteignables par base + résidu)" : "optimisée pour la base seule (jeux, Latence minimale)");
            }
            else
            {
                start = currentBase ?? throw new InvalidOperationException(Loc.Pick("aucune base GPU à affiner : lancez une calibration complète", "no GPU base to refine: run a full calibration"));
                if (icc == null) throw new InvalidOperationException(LutSwitch.Core.Localization.Loc.T("wiz.refine.noicc"));
            }
            var iccModel = new IccDisplayModel(IccFile.Load(icc));
            var outcome = new WizardOutcome { WorkDir = work, Path = path, Icc = icc, Lut = lut, Base = start };
            CubeLut? lutCube = lut != null ? CubeLut.Load(lut) : null;
            P(Loc.Pick("aperçu des gains…", "previewing the gains…"), 0.58);
            outcome.Preview = Preview(iccModel, start, lutCube != null ? Residual.Compute(start, lutCube) : null, target);

            // Calibration complète : gris + blanc réglés à la sonde sur la LUT (comme l'étape dispcal de DisplayCAL),
            // puis repris tels quels dans la base GPU ; remplace la boucle sur la base (mêmes gris, une seule série de mesures).
            bool refine = path == WizardPath.Full && _c.RefineGrays && lutCube != null;
            if (refine)
            {
                var n = _nv.Apply(null);
                if (n.Active) throw new InvalidOperationException(Loc.Pick("impossible de neutraliser la base GPU : ", "could not remove the GPU base: ") + n.Detail);
                P(Loc.Pick("gris et blanc de la LUT 3D, à la sonde (2 à 4 passes de ≈ 2 min)…", "greys and white of the 3D LUT, with the probe (2 to 4 passes of ≈ 2 min)…"), 0.7);
                var refiner = new GrayRefiner(iccModel, target, s => P(s));
                var gr = await refiner.RunAsync(lutCube!, async (signals, c) =>
                {
                    var plan = signals.Select((s, i) => new Patch($"gris {i}", s, i == signals.Count - 1 ? PatchKind.White : PatchKind.Other)).ToList();
                    var set = await _session.RunAsync(plan, null, c, "affinage des gris");
                    return set.Items.Select(m => m.Xyz).ToArray();
                }, ct);
                outcome.GrayRefine = gr;
                var refined = System.IO.Path.Combine(work, System.IO.Path.GetFileNameWithoutExtension(lut) + "_gris-sonde.cube");
                gr.Lut.Save(refined, "LutSwitch gris affinés à la sonde");
                File.WriteAllText(System.IO.Path.Combine(work, "gris-sonde.md"), gr.Markdown());
                lutCube = gr.Lut;
                outcome.Lut = refined;
                outcome.Base = GrayRefiner.AnchorBase(start, gr.Lut, "gris et blanc repris de la LUT affinée à la sonde");
                if (_c.RefineBase)
                {
                    // la carte applique-t-elle la base comme prévu ? mesure à travers le vrai pipeline (écran NVIDIA seulement)
                    var probeBase = _nv.Apply(outcome.Base);
                    if (probeBase.Active)
                    {
                        P(Loc.Pick("base GPU mesurée à travers la carte…", "GPU base measured through the card…"), 0.85);
                        var br = await new BaseRefiner(iccModel, target, s => P(s)).RunAsync(outcome.Base,
                            (b, c) => { var chk = _nv.Apply(b); if (!chk.Active) throw new InvalidOperationException(Loc.Pick("base GPU non appliquée : ", "GPU base not applied: ") + chk.Detail); return Task.CompletedTask; },
                            async (signals, c) =>
                            {
                                var plan = signals.Select((s, i) => new Patch($"gris {i}", s, i == signals.Count - 1 ? PatchKind.White : PatchKind.Other)).ToList();
                                var set = await _session.RunAsync(plan, null, c, "base GPU à travers la carte");
                                return set.Items.Select(m => m.Xyz).ToArray();
                            }, ct);
                        File.WriteAllText(System.IO.Path.Combine(work, "base-carte.md"), br.Markdown());
                        outcome.BaseRefine = br;
                        outcome.Base = br.Base;
                    }
                    _nv.Apply(null);
                }
            }
            else if (!_tune.SkipLoop)
            {
                var cal = new Calibrator(_nv, _session, s => P(s));
                P(Loc.Pick("mesure native (étalon sonde ↔ modèle)…", "native measurement (probe ↔ model reference)…"), 0.6);
                var (mcal, prim, _) = await cal.MeasureNativeAsync(iccModel, null, ct);
                P(Loc.Pick("boucle fermée gris / blanc…", "grey / white closed loop…"), 0.7);
                var o = new ClosedLoopOptions { Damping = _c.Damping, Target = target };
                outcome.Loop = await cal.LoopAsync(start, iccModel, mcal, prim, o, _c.MaxIterations, ct);
                outcome.Base = outcome.Loop.Best;
                outcome.Preview = outcome.Preview with
                {
                    MeasuredGraysStart = outcome.Loop.History[0].Score.GrayStats,
                    MeasuredGraysEnd = outcome.Loop.BestIteration.Score.GrayStats,
                };
                File.WriteAllText(System.IO.Path.Combine(work, "boucle.md"), Calibrator.LoopReport(outcome.Loop));
            }

            outcome.BaseFile = System.IO.Path.Combine(work, "base.nvbase");
            outcome.Base.Save(outcome.BaseFile);
            if (lutCube != null)
            {
                var res = Residual.Compute(outcome.Base, lutCube);
                outcome.Residual = System.IO.Path.Combine(work, "residuel.cube");
                res.Save(outcome.Residual, "residuel LutSwitch");
            }
            return outcome;
        }
        catch
        {
            Restore(currentBase);
            throw;
        }
    }

    /// <summary>Applique la base retenue, relit le pilote, puis vérifie à la sonde (gris + couleurs) ; rapport dans le dossier de travail.</summary>
    public async Task<VerifyResult> ApplyAndVerifyAsync(WizardOutcome o, ColorTarget target, NvBase? previous, IProgress<WizardProgress>? progress = null, CancellationToken ct = default)
    {
        progress?.Report(new WizardProgress(5, Loc.Pick("application…", "applying…")));
        var chk = _nv.Apply(o.Base);
        if (!chk.Ok)
        {
            Restore(previous);
            throw new InvalidOperationException(Loc.F("wiz.apply.notapplied", chk.Detail));
        }
        progress?.Report(new WizardProgress(5, Loc.Pick("vérification…", "checking…")));
        try
        {
            var v = await new Calibrator(_nv, _session).VerifyAsync(o.Base, MeasurementPlans.QuickVerify(), target, null, ct);
            o.Verify = v;
            o.Report = System.IO.Path.Combine(o.WorkDir, "verification.md");
            File.WriteAllText(o.Report, v.Markdown);
            return v;
        }
        catch (OperationCanceledException)
        {
            // la base reste appliquée (elle a été relue conforme) ; seule la vérification est interrompue
            throw;
        }
    }

    void Restore(NvBase? previous)
    {
        try { _nv.Apply(previous); } catch { }
    }

    /// <summary>Aperçu simulé : écran nu, base seule (jeux), base + résidu (bureau), sur le plan standard.</summary>
    public static WizardPreview Preview(IccDisplayModel model, NvBase b, CubeLut? residual, ColorTarget target)
    {
        var plan = MeasurementPlans.QuickVerify();
        double nits = model.WhiteNits;
        var before = LutEvaluation.Simulate(model, nits, null, plan, target);
        var game = LutEvaluation.Simulate(model, nits, b.Simulate, plan, target);
        var desk = residual != null ? LutEvaluation.Simulate(model, nits, z => b.Simulate(residual.SampleTetra(z)), plan, target) : null;
        return new WizardPreview(before, game, desk);
    }

    /// <summary>Enregistre le résultat dans le profil (base, LUT complète, résidu) et la dernière vérification.</summary>
    public static void Commit(Settings s, ProfileDef p, WizardOutcome o)
    {
        if (o.BaseFile != null) p.NvBase = o.BaseFile;
        if (o.Lut != null) p.Lut3D = o.Lut;
        if (o.Residual != null) p.ResidualLut = o.Residual;
        CalibrationHistory.Activate(s, p, select: true);
        if (o.Verify is { } v)
        {
            s.LastVerification = LastVerification.Of(v.Score, ModeVerification.Steps(v.Score), Modes.AppMode.LatencyMin, p, o.Report);   // base seule mesurée
            if (p.ShadowSmoothing != 0) s.LastVerification.Signature += "|base non lissée";   // le profil affiche une copie lissée, pas la base mesurée
        }
    }
}

/// <summary>Mesures complètes (dispread) déjà faites pour un écran : évite de remesurer ~20 min si l'étape suivante a échoué.</summary>
public static class ProfilingReuse
{
    public const string Marker = "ecran.screen";
    public sealed record Found(string Ti3, DateTime When, int Patches);

    static bool Same(string a, string b)
    {
        var x = a.Split('|'); var y = b.Split('|');
        if (x[0].Length > 0 && y[0].Length > 0) return x[0].Equals(y[0], StringComparison.OrdinalIgnoreCase);
        return x.Length > 1 && y.Length > 1 && x[1].Trim().Equals(y[1].Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Le plus récent profil mesuré (ecran.icm) de cet écran sous <paramref name="root"/>, ou null.</summary>
    public static string? FindIcc(string root, string screenId)
    {
        if (!Directory.Exists(root)) return null;
        string? best = null; DateTime when = DateTime.MinValue;
        foreach (var m in Directory.EnumerateFiles(root, Marker, SearchOption.AllDirectories))
        {
            try
            {
                if (!Same(File.ReadAllText(m).Trim(), screenId)) continue;
                var icc = Path.Combine(Path.GetDirectoryName(m)!, "ecran.icm");
                var t = File.GetLastWriteTime(icc);
                if (File.Exists(icc) && t > when) { best = icc; when = t; }
            }
            catch { }
        }
        return best;
    }

    /// <summary>Le plus récent .ti3 complet de cet écran (moins de <paramref name="maxAge"/>), ou null.</summary>
    public static Found? Find(string root, string screenId, TimeSpan maxAge)
    {
        if (!Directory.Exists(root)) return null;
        Found? best = null;
        foreach (var m in Directory.EnumerateFiles(root, Marker, SearchOption.AllDirectories))
        {
            try
            {
                if (!Same(File.ReadAllText(m).Trim(), screenId)) continue;
                var dir = Path.GetDirectoryName(m)!;
                var ti3 = Path.Combine(dir, "ecran.ti3");
                var fi = new FileInfo(ti3);
                if (!fi.Exists || fi.Length < 1000 || DateTime.Now - fi.LastWriteTime > maxAge) continue;
                var n = Measure.Ti3File.Load(ti3).ToSet().Items.Count;
                if (n < 50) continue;
                if (best == null || fi.LastWriteTime > best.When) best = new Found(ti3, fi.LastWriteTime, n);
            }
            catch { }
        }
        return best;
    }
}
