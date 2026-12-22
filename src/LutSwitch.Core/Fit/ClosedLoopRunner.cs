using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

public sealed record LoopIteration(int Index, NvBase Base, MeasurementSet Measured, ScoreResult Score, List<GrayStepInfo>? Grays, WhiteStepInfo? White, string Decision);

public sealed class ClosedLoopResult
{
    public List<LoopIteration> History { get; } = new();
    /// <summary>Meilleure base mesurée (pas forcément la dernière calculée : une base jamais mesurée n'est jamais retenue).</summary>
    public NvBase Best => History.OrderBy(h => h.Score.GrayStats.Mean + WhitePenalty(h.Score)).First().Base;
    public LoopIteration BestIteration => History.OrderBy(h => h.Score.GrayStats.Mean + WhitePenalty(h.Score)).First();
    public string StopReason { get; set; } = "";
    static double WhitePenalty(ScoreResult s) => 0;   // le ΔE du blanc fait déjà partie des gris (palier 100 %)
}

/// <summary>
/// Déroulé automatique de la boucle fermée : appliquer → mesurer (gris 10…100 %) → corriger gris puis blanc → recommencer,
/// jusqu'à ce que le gain devienne inférieur au bruit de mesure. Si une itération dégrade, on revient à la précédente et on s'arrête.
/// L'application et la mesure sont fournies par l'appelant (NVAPI + mires + sonde en réel, écran simulé en test).
/// </summary>
public sealed class ClosedLoopRunner
{
    readonly IDisplayModel _model;
    readonly ClosedLoop.ModelCalibration _cal;
    readonly Mat3 _native;
    readonly ClosedLoopOptions _o;
    readonly Action<string> _log;

    public int MaxIterations { get; init; } = 6;
    /// <summary>Gain minimal de ΔE moyen des gris pour continuer (en dessous : bruit).</summary>
    public double MinGain { get; init; } = 0.03;
    /// <summary>Sensibilité initiale près du blanc (1 = le modèle ; la vraie valeur est mesurée dès la 2e itération).</summary>
    public Vec3 InitialSensitivity { get; init; } = Vec3.All(1);

    public ClosedLoopRunner(IDisplayModel model, ClosedLoop.ModelCalibration cal, Mat3 nativePrimaries, ClosedLoopOptions? o = null, Action<string>? log = null)
    {
        _model = model; _cal = cal; _native = nativePrimaries; _o = o ?? new ClosedLoopOptions(); _log = log ?? (_ => { });
    }

    /// <param name="measure">Applique la base donnée sur l'écran, vérifie qu'elle est active, mesure les gris (avec 100 %).</param>
    public async Task<ClosedLoopResult> RunAsync(NvBase start, Func<NvBase, CancellationToken, Task<MeasurementSet>> measure, CancellationToken ct = default)
    {
        var res = new ClosedLoopResult();
        var cur = start;
        var sens = InitialSensitivity;
        LoopIteration? prev = null;
        for (int it = 0; it <= MaxIterations; it++)
        {
            ct.ThrowIfCancellationRequested();
            var set = await measure(cur, ct);
            var sc = Scoring.Score(set, _o.Target);
            _log(Loc.Pick($"itération {it} : gris {sc.GrayStats}, blanc xy ({sc.WhiteXy.x:0.0000} ; {sc.WhiteXy.y:0.0000}) Y {sc.WhiteY:0.0}", $"iteration {it}: greys {sc.GrayStats}, white xy ({sc.WhiteXy.x:0.0000}; {sc.WhiteXy.y:0.0000}) Y {sc.WhiteY:0.0}"));

            if (prev != null)
            {
                // sensibilité réelle au blanc, si le blanc a été modifié à l'itération précédente
                if (prev.White is { Skipped: false } pw)
                    sens = ClosedLoop.Sensitivity(pw.Before, prev.Measured.White!.Xyz, ClosedLoop.OutputSignal(cur, 1, 8), set.White!.Xyz, _native, _o.DisplayGamma, sens, _o.SensitivityNoise, _o.MinSensitivity);
                double gain = prev.Score.GrayStats.Mean - sc.GrayStats.Mean;
                if (gain < -MinGain)
                {
                    res.History.Add(new LoopIteration(it, cur, set, sc, null, null, "dégradation → retour à l'itération précédente"));
                    res.StopReason = Loc.Pick($"l'itération {it} dégrade les gris ({prev.Score.GrayStats.Mean:0.00} → {sc.GrayStats.Mean:0.00}) : base précédente conservée", $"iteration {it} makes the greys worse ({prev.Score.GrayStats.Mean:0.00} → {sc.GrayStats.Mean:0.00}): previous base kept");
                    return res;
                }
            }

            var white = ClosedLoop.WhiteTarget(cur, set.White!.Xyz, _native, Primaries.D65, sens, _o);
            var (afterGray, grays) = ClosedLoop.GrayStep(cur, set, _model, _cal, _o);
            bool graysQuiet = grays.All(g => g.WithinNoise);
            var iter = new LoopIteration(it, cur, set, sc, grays, white, "");
            res.History.Add(iter);

            if (graysQuiet && white.Skipped) { res.StopReason = Loc.Pick("tous les paliers sont dans le bruit de mesure et le blanc est sur la cible", "every step is within measurement noise and white is on target"); return res; }
            if (prev != null && Math.Abs(prev.Score.GrayStats.Mean - sc.GrayStats.Mean) < MinGain && white.Skipped)
            { res.StopReason = Loc.Pick($"gain < {MinGain} (bruit) et blanc sur la cible", $"gain < {MinGain} (noise) and white on target"); return res; }
            if (it == MaxIterations) { res.StopReason = Loc.Pick($"{MaxIterations} itérations atteintes", $"{MaxIterations} iterations reached"); return res; }

            var next = afterGray;
            if (!white.Skipped)
                next = ClosedLoop.WhiteBlend(next, white.After, _o.WhiteBlendFromCode8);
            prev = iter;
            cur = next;
        }
        res.StopReason = "fin";
        return res;
    }
}
