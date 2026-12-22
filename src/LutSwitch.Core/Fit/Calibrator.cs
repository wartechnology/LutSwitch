using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Report;

namespace LutSwitch.Core.Fit;

/// <summary>
/// Accès « écran » de la vérification et de la boucle : appliquer une base (ou neutre) et relire l'état réel.
/// En réel : NvPipeline (NVAPI + FlipNudge) ; en test : simulation.
/// </summary>
public interface IBaseApplier
{
    /// <summary>Applique la base et renvoie la relecture (null = neutre demandé).</summary>
    BaseCheck Apply(NvBase? b);
    /// <summary>Relit l'état sans rien changer.</summary>
    BaseCheck Check(NvBase expected);
}

public sealed record VerifyResult(BaseCheck Check, ScoreResult Score, MeasurementSet Measured, string Markdown);

/// <summary>Enchaînements de haut niveau : vérifier, mesurer le natif (étalon), boucle fermée complète.</summary>
public sealed class Calibrator
{
    readonly IBaseApplier _nv;
    readonly MeasureSession _session;
    readonly Action<string> _log;

    public Calibrator(IBaseApplier nv, MeasureSession session, Action<string>? log = null)
    {
        _nv = nv; _session = session; _log = log ?? (_ => { });
    }

    /// <summary>
    /// Vérification : relit d'abord l'état NVAPI (piège vécu : base cochée mais inactive → on le dit), mesure le plan, score, rapport.
    /// </summary>
    public async Task<VerifyResult> VerifyAsync(NvBase expected, IReadOnlyList<Patch> plan, ColorTarget target, ScoreResult? before = null, CancellationToken ct = default,
        IProgress<MeasureProgress>? progress = null)
    {
        var chk = _nv.Check(expected);
        _log(chk.Ok ? "base GPU active et conforme" : "ATTENTION : " + chk.Detail);
        var set = await _session.RunAsync(plan, progress, ct, "vérification");
        var sc = Scoring.Score(set, target);
        var md = (chk.Ok ? "" : Loc.Pick("> ⚠ Base GPU non conforme : ", "> ⚠ GPU base not as expected: ") + chk.Detail + "\n\n") + MeasureReport.Markdown(sc, Loc.Pick("Vérification", "Check"), before);
        return new VerifyResult(chk, sc, set, md);
    }

    /// <summary>
    /// Mesure native (base neutre) : gris 10 pas + R, G, B pleins. Donne l'étalon modèle ↔ sonde et les primaires natives
    /// réelles utilisées pour le blanc. La base d'origine est réappliquée ensuite.
    /// </summary>
    public async Task<(ClosedLoop.ModelCalibration Cal, Mat3 NativePrimaries, MeasurementSet Set)> MeasureNativeAsync(IDisplayModel model, NvBase? restore, CancellationToken ct = default)
    {
        var neutral = _nv.Apply(null);
        if (neutral.Active) throw new InvalidOperationException(Loc.Pick("impossible de neutraliser la base GPU : ", "could not neutralise the GPU base: ") + neutral.Detail);
        try
        {
            var plan = MeasurementPlans.Grays10().Concat(MeasurementPlans.PrimariesSecondaries(1.0).Take(3)).ToList();
            var set = await _session.RunAsync(plan, null, ct, "natif");
            var refs = set.Items.Where(m => m.Patch.Kind is PatchKind.Gray or PatchKind.White)
                .Select(m => (m.Patch.Rgb.X, m.Patch.Quantized(10), m.Xyz));
            var cal = ClosedLoop.ModelCalibration.FromReference(model, refs);
            var prim = Mat3.FromColumns(set.Find(new(1, 0, 0))!.Xyz, set.Find(new(0, 1, 0))!.Xyz, set.Find(new(0, 0, 1))!.Xyz);
            return (cal, prim, set);
        }
        finally
        {
            if (restore != null) _nv.Apply(restore);
        }
    }

    /// <summary>Boucle fermée complète : chaque itération applique la base, vérifie la relecture NVAPI, puis mesure les gris.</summary>
    public Task<ClosedLoopResult> LoopAsync(NvBase start, IDisplayModel model, ClosedLoop.ModelCalibration cal, Mat3 native, ClosedLoopOptions o, int maxIterations = 6, CancellationToken ct = default)
    {
        var runner = new ClosedLoopRunner(model, cal, native, o, _log) { MaxIterations = maxIterations };
        return runner.RunAsync(start, async (b, token) =>
        {
            var chk = _nv.Apply(b);
            if (!chk.Ok) throw new InvalidOperationException(Loc.Pick("base GPU non appliquée : ", "GPU base not applied: ") + chk.Detail);
            return await _session.RunAsync(MeasurementPlans.Grays10(), null, token, "boucle");
        }, ct);
    }

    /// <summary>Résumé Markdown d'une boucle (tableau des itérations).</summary>
    public static string LoopReport(ClosedLoopResult r)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Loc.Pick("# Boucle fermée gris/blanc", "# Grey/white closed loop")).AppendLine();
        sb.AppendLine(Loc.Pick("| Itération | Gris ΔE00 moy. / max | Blanc x | Blanc y | Y blanc | Paliers corrigés | Blanc corrigé |", "| Iteration | Greys ΔE00 mean / max | White x | White y | White Y | Steps corrected | White corrected |"));
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var h in r.History)
            sb.AppendLine($"| {h.Index} | {h.Score.GrayStats} | {h.Score.WhiteXy.x:0.0000} | {h.Score.WhiteXy.y:0.0000} | {h.Score.WhiteY:0.0} | " +
                          $"{(h.Grays == null ? "—" : h.Grays.Count(g => !g.WithinNoise).ToString())} | {(h.White == null ? "—" : h.White.Skipped ? Loc.Pick("non (dans la tolérance)", "no (within tolerance)") : Loc.Pick("oui", "yes"))} |");
        sb.AppendLine().AppendLine(Loc.Pick($"Arrêt : {r.StopReason}. Base retenue : itération {r.BestIteration.Index}.", $"Stopped: {r.StopReason}. Base kept: iteration {r.BestIteration.Index}."));
        return sb.ToString();
    }
}

/// <summary>Écran hors carte NVIDIA : aucune base GPU possible (l'assistant fait seulement profil + LUT pour le moteur DWM).</summary>
public sealed class NoBaseApplier : IBaseApplier
{
    public BaseCheck Apply(NvBase? b) => new(false, false, 0, b == null ? Loc.Pick("neutre (écran hors NVIDIA)", "neutral (not an NVIDIA display)") : Loc.Pick("base GPU impossible : écran hors NVIDIA", "no GPU base possible: not an NVIDIA display"));
    public BaseCheck Check(NvBase expected) => new(false, false, 0, Loc.Pick("écran hors NVIDIA", "not an NVIDIA display"));
}

/// <summary>Application réelle via NVAPI sur un écran (NvPipeline : contournement -104 + relecture).</summary>
public sealed class NvPipelineApplier : IBaseApplier
{
    readonly Windows.DisplayInfo _d;
    readonly Action<string> _log;
    public NvPipelineApplier(Windows.DisplayInfo d, Action<string>? log = null) { _d = d; _log = log ?? (_ => { }); }

    public BaseCheck Apply(NvBase? b)
    {
        if (b == null)
        {
            NvPipeline.Neutral(_d, _log);
            var st = NvPipeline.State(_d);
            return new BaseCheck(st.IsActive, false, 0, st.IsActive ? Loc.Pick("pipeline encore actif", "pipeline still active") : Loc.Pick("neutre", "neutral"));
        }
        return NvPipeline.ApplyBase(_d, b, _log);
    }

    public BaseCheck Check(NvBase expected) => NvPipeline.Verify(_d, expected);
}
