using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

public sealed record GrayRefineIteration(int Index, double GrayMean, double GrayMax, double WhiteY, string Decision, double WhiteX = 0, double WhiteYxy = 0, double WhiteDe = 0);

public sealed class GrayRefineResult
{
    public required CubeLut Lut { get; init; }
    public double GrayMean { get; init; }
    public double GrayMax { get; init; }
    public List<GrayRefineIteration> History { get; } = new();
    public string StopReason { get; set; } = "";

    public string Markdown()
    {
        var sb = new System.Text.StringBuilder(Loc.Pick("# Affinage des gris de la LUT 3D (sonde)\n\n| Itération | Gris + blanc ΔE00 moy. / max | Y blanc | Blanc xy | ΔE blanc | Décision |\n|---|---|---|---|---|---|\n", "# Refining the greys of the 3D LUT (probe)\n\n| Iteration | Greys + white ΔE00 mean / max | White Y | White xy | White ΔE | Decision |\n|---|---|---|---|---|---|\n"));
        foreach (var h in History) sb.AppendLine($"| {h.Index} | {h.GrayMean:0.00} / {h.GrayMax:0.00} | {h.WhiteY:0.0} | {h.WhiteX:0.0000} ; {h.WhiteYxy:0.0000} | {h.WhiteDe:0.00} | {h.Decision} |");
        sb.AppendLine().AppendLine(Loc.Pick("Arrêt : ", "Stopped: ") + StopReason);
        return sb.ToString();
    }
}

/// <summary>
/// Calibration des gris propre à LutSwitch (équivalent de l'étape dispcal de DisplayCAL, faite après coup) :
/// les gris sont affichés tels que la LUT 3D les envoie à l'écran (base neutre, pas de DWM), mesurés à la sonde,
/// comparés à la cible (gamma + D65) rapportée au blanc mesuré dans la même passe (insensible à la dérive de l'OLED),
/// puis une courbe 1D par canal est appliquée en sortie de LUT (<see cref="GrayAnchor"/>) ; on recommence tant que ça s'améliore.
/// </summary>
public sealed class GrayRefiner
{
    readonly IDisplayModel _model;
    readonly ColorTarget _target;
    readonly Action<string> _log;

    public static readonly double[] DefaultLevels = { 0.03, 0.05, 0.075, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7, 0.75, 0.8, 0.85, 0.9, 0.95 };
    /// <summary>Paliers mesurés : les niveaux standard + ceux des ombres (où l'écart moyen les noie).</summary>
    public double[] Levels { get; init; } = DefaultLevels.Concat(BaseRefiner.ShadowLevels).Distinct().OrderBy(v => v).ToArray();
    public int MaxIterations { get; init; } = 6;
    public double Damping { get; init; } = 0.8;
    public double MinGain { get; init; } = 0.03;
    /// <summary>Écart relatif de luminance en dessous duquel un palier n'est pas corrigé (bruit de sonde).</summary>
    public double NoiseY { get; init; } = 0.008;
    public double NoiseXy { get; init; } = 0.0008;
    /// <summary>Le blanc n'est corrigé (teinte seulement) que si son xy s'écarte de D65 de plus que ce seuil.</summary>
    public double WhiteXyTolerance { get; init; } = 0.0010;
    /// <summary>Variation max. du signal de blanc par canal et par passe (jamais de grand saut près du maximum).</summary>
    public double WhiteMaxStep { get; init; } = 0.03;
    /// <summary>Bornes du rapport de correction d'un palier par passe (avant amortissement).</summary>
    public double RatioMin { get; init; } = 0.7;
    public double RatioMax { get; init; } = 1.3;

    public GrayRefiner(IDisplayModel model, ColorTarget target, Action<string>? log = null)
    {
        _model = model; _target = target; _log = log ?? (_ => { });
    }

    /// <param name="measure">Affiche ces signaux (tels quels, base neutre) et renvoie leurs XYZ mesurés (cd/m²), dans le même ordre.</param>
    public async Task<GrayRefineResult> RunAsync(CubeLut start, Func<IReadOnlyList<Vec3>, CancellationToken, Task<Vec3[]>> measure, CancellationToken ct = default)
    {
        var cur = start;
        CubeLut? best = null; double bestMean = double.MaxValue, bestMax = 0, prevMean = double.NaN;
        int bestBad = int.MaxValue, prevBad = int.MaxValue;
        var hist = new List<GrayRefineIteration>();
        string stop = "";
        Vec3[]? prevSig = null, prevXyz = null;
        for (int it = 0; it <= MaxIterations; it++)
        {
            ct.ThrowIfCancellationRequested();
            var lut = cur;
            var signals = Levels.Select(g => lut.SampleTetra(Vec3.All(g))).Append(lut.SampleTetra(Vec3.All(1))).ToList();
            var xyz = await MeasureChangedAsync(signals, signals, prevSig, prevXyz, measure, _log, ct);
            prevSig = signals.ToArray(); prevXyz = xyz;
            var white = xyz[^1];
            var (mean, max, ratios, wDe) = Analyse(signals, xyz, white);
            var wxy = Xy.FromXYZ(white);
            _log(Loc.Pick($"gris : itération {it} : ΔE00 {mean:0.00} / {max:0.00}, blanc {white.Y:0.0} cd/m² xy ({wxy.x:0.0000} ; {wxy.y:0.0000}) ΔE {wDe:0.00}", $"greys: iteration {it}: ΔE00 {mean:0.00} / {max:0.00}, white {white.Y:0.0} cd/m² xy ({wxy.x:0.0000}; {wxy.y:0.0000}) ΔE {wDe:0.00}"));
            bool whiteOk = ratios[^1] == Vec3.All(1);
            string decision;
            // paliers hors tolérance de luminance (±3 %, plus large vers le noir) : le ΔE00 moyen pèse peu les ombres
            int bad = OutOfTolerance(xyz);
            if (bad > 0) _log(Loc.Pick($"gris : {bad} palier(s) hors tolérance de luminance", $"greys: {bad} step(s) out of luminance tolerance"));
            if (bad < bestBad || (bad == bestBad && mean < bestMean - 1e-9)) { best = cur; bestMean = mean; bestMax = max; bestBad = bad; decision = Loc.Pick("meilleure jusqu'ici", "best so far"); }
            else decision = Loc.Pick("moins bonne : écartée", "worse: discarded");
            hist.Add(new GrayRefineIteration(it, mean, max, white.Y, decision, wxy.x, wxy.y, wDe));
            if (!double.IsNaN(prevMean) && mean > prevMean + MinGain && bad >= prevBad) { stop = Loc.Pick($"l'itération {it} dégrade les gris : meilleure itération conservée", $"iteration {it} makes the greys worse: best iteration kept"); break; }
            if (!double.IsNaN(prevMean) && Math.Abs(prevMean - mean) < MinGain && whiteOk && (bad == 0 || bad >= prevBad))
            { stop = bad == 0 ? Loc.Pick($"gain < {MinGain} (bruit de mesure), chaque palier dans sa tolérance et blanc sur D65", $"gain < {MinGain} (measurement noise), every step within tolerance and white on D65") : Loc.Pick($"gain < {MinGain} et paliers hors tolérance stables (bruit de mesure)", $"gain < {MinGain} and out-of-tolerance steps stable (measurement noise)"); break; }
            if (ratios.All(r => r == Vec3.All(1))) { stop = Loc.Pick("tous les paliers sont dans le bruit de mesure", "every step is within measurement noise"); break; }
            if (it == MaxIterations) { stop = Loc.Pick($"{MaxIterations} itérations atteintes", $"{MaxIterations} iterations reached"); break; }
            prevMean = mean; prevBad = bad;
            cur = Correct(lut, ratios);
        }
        var res = new GrayRefineResult { Lut = best!, GrayMean = bestMean, GrayMax = bestMax, StopReason = stop };
        res.History.AddRange(hist);
        return res;
    }

    /// <summary>
    /// Mesure seulement les mires dont l'empreinte (signal réellement envoyé) a changé depuis la passe précédente, plus le blanc
    /// (dernier, référence de chaque passe) ; les autres reprennent leur mesure précédente. Une correction ne touche pas les paliers
    /// déjà justes (rapport 1 aux nœuds) : les remesurer ne faisait que coûter du temps.
    /// </summary>
    internal static async Task<Vec3[]> MeasureChangedAsync(IReadOnlyList<Vec3> display, IReadOnlyList<Vec3> keys, Vec3[]? prevKeys, Vec3[]? prevXyz,
        Func<IReadOnlyList<Vec3>, CancellationToken, Task<Vec3[]>> measure, Action<string> log, CancellationToken ct)
    {
        if (prevKeys == null || prevXyz == null || prevKeys.Length != keys.Count) return await measure(display, ct);
        static bool Same(Vec3 a, Vec3 b) => Math.Abs(a.X - b.X) < 1e-7 && Math.Abs(a.Y - b.Y) < 1e-7 && Math.Abs(a.Z - b.Z) < 1e-7;
        var idx = Enumerable.Range(0, keys.Count).Where(i => i == keys.Count - 1 || !Same(keys[i], prevKeys[i])).ToList();
        var sub = await measure(idx.Select(i => display[i]).ToList(), ct);
        var res = prevXyz.ToArray();
        for (int k = 0; k < idx.Count; k++) res[idx[k]] = sub[k];
        log(Loc.Pick($"{idx.Count - 1} palier(s) modifié(s) remesuré(s) + blanc ; {keys.Count - idx.Count} repris tels quels", $"{idx.Count - 1} changed step(s) measured again + white; {keys.Count - idx.Count} kept as they are"));
        return res;
    }

    /// <summary>Paliers (au-dessus de 0,3 cd/m²) dont la luminance sort de la tolérance de la vérification par mode.</summary>
    public int OutOfTolerance(IReadOnlyList<Vec3> xyz)
    {
        var white = xyz[^1]; int n = 0;
        for (int i = 0; i < Levels.Length; i++)
        {
            double t = _target.Eotf(Levels[i]) * white.Y * _target.WhiteUnit.Y;
            if (t < LutSwitch.Core.Measure.ModeVerification.MinNits) continue;
            var m = xyz[i];
            if (m.Y <= 0 || Math.Abs(Math.Log(m.Y / t)) > LutSwitch.Core.Measure.ModeVerification.Tolerance(t)) n++;
        }
        return n;
    }

    internal (double Mean, double Max, Vec3[] Ratios, double WhiteDe) Analyse(IReadOnlyList<Vec3> signals, Vec3[] xyz, Vec3 white)
    {
        double scale = white.Y / Math.Max(_model.ToXyz(signals[^1]).Y, 1e-9);     // cd/m² par unité du modèle, mesuré dans cette passe
        var wRef = _target.WhiteUnit * white.Y;                                     // blanc de référence pour le ΔE : D65 à la luminance mesurée
        var des = new List<double>();
        var ratios = new Vec3[Levels.Length + 1];
        for (int i = 0; i < Levels.Length; i++)
        {
            double g = Levels[i];
            var ideal = _target.WhiteUnit * _target.Eotf(g) * white.Y;
            var m = xyz[i];
            des.Add(Cie.DeltaE2000(Cie.Lab(m, wRef), Cie.Lab(ideal, wRef)));
            var mx = Xy.FromXYZ(m); var tx = Xy.FromXYZ(ideal);
            bool quiet = Math.Abs(m.Y / ideal.Y - 1) < NoiseY && Math.Max(Math.Abs(mx.x - tx.x), Math.Abs(mx.y - tx.y)) < NoiseXy;
            if (quiet) { ratios[i] = Vec3.All(1); continue; }
            if (Ratio(signals[i], m / scale, ideal / scale) is not { } r) { ratios[i] = Vec3.All(1); continue; }
            ratios[i] = Vec3.All(1) + (r.Map(v => Math.Clamp(v, RatioMin, RatioMax)) - Vec3.All(1)) * Damping;
        }
        // Blanc : teinte ramenée sur D65 (luminance gardée, sauf si un canal devait dépasser 1 : on baisse alors le tout).
        var wIdeal = _target.WhiteUnit * white.Y;
        double wDe = Cie.DeltaE2000(Cie.Lab(white, wRef), Cie.Lab(wIdeal, wRef));
        des.Add(wDe);
        var wx = Xy.FromXYZ(white); var twx = Xy.FromXYZ(wIdeal);
        ratios[^1] = Vec3.All(1);
        if (Math.Max(Math.Abs(wx.x - twx.x), Math.Abs(wx.y - twx.y)) >= WhiteXyTolerance)
        {
            var s = signals[^1];
            var r = (Ratio(s, white / scale, wIdeal / scale) ?? Vec3.All(1)).Map(v => Math.Clamp(v, 1 - WhiteMaxStep, 1 + WhiteMaxStep));
            double peak = Math.Max(s.X * r.X, Math.Max(s.Y * r.Y, s.Z * r.Z));
            if (peak > 1) r /= peak;
            ratios[^1] = Vec3.All(1) + (r - Vec3.All(1)) * Damping;
        }
        return (des.Average(), des.Max(), ratios, wDe);
    }

    /// <summary>Signal voulu / signal effectif par canal (inverse du modèle) ; null si le modèle ne s'inverse pas là (canal à 0, saturé…).</summary>
    Vec3? Ratio(Vec3 s, Vec3 measured, Vec3 ideal)
    {
        try
        {
            var deff = ClosedLoop.Invert(_model, measured, s);
            var dstar = ClosedLoop.Invert(_model, ideal, s);
            var r = new Vec3(dstar.X / deff.X, dstar.Y / deff.Y, dstar.Z / deff.Z);
            return double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.Z) ? r : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Gris voulus = gris actuels × ratio (interpolé en PCHIP sur le niveau, blanc compris), repris dans la LUT.</summary>
    CubeLut Correct(CubeLut lut, Vec3[] ratios)
    {
        var xs = new List<double> { 0 }; xs.AddRange(Levels); xs.Add(1);
        var f = new Pchip[3];
        for (int k = 0; k < 3; k++)
        {
            var ys = new List<double> { ratios[0][k] }; ys.AddRange(ratios.Select(r => r[k]));   // dernier = blanc
            f[k] = new Pchip(xs, ys);
        }
        Vec3 Wanted(double g)
        {
            var s = lut.SampleTetra(Vec3.All(g));
            return new Vec3(s.X * f[0].Eval(g), s.Y * f[1].Eval(g), s.Z * f[2].Eval(g)).Map(v => Math.Clamp(v, 0, 1));
        }
        return GrayAnchor.Apply(lut, Wanted, title: "LutSwitch gris affinés à la sonde");
    }

    /// <summary>
    /// Base GPU dont les gris envoient le même signal que <paramref name="lut"/>, blanc compris.
    /// Si la matrice pousse un canal au-delà de 1 avant le blanc (écrêtage du pipeline : gris clairs et blanc figés),
    /// la matrice est d'abord réduite et la regamma relue en conséquence (couleurs inchangées), puis chaque entrée
    /// de la regamma reçoit la sortie de la LUT pour le gris qui y aboutit ; au-delà du blanc (couleurs saturées seulement),
    /// la pente de la base d'origine est conservée.
    /// </summary>
    public static NvBase AnchorBase(NvBase b, CubeLut lut, string comment)
    {
        const int S = 4096;
        var m = b.Matrix;
        double Raw(int k, double g) => m[k * 4] * b.DegammaAt(0, g) + m[k * 4 + 1] * b.DegammaAt(1, g) + m[k * 4 + 2] * b.DegammaAt(2, g) + m[k * 4 + 3];
        double head = Math.Max(1, Enumerable.Range(0, 3).Max(k => Enumerable.Range(0, S + 1).Max(i => Raw(k, i / (double)S))));
        var matrix = m.Select(v => v / head).ToArray();
        var reg = new double[3][];
        var notes = new List<string> { comment };
        if (head > 1 + 1e-9) notes.Add($"matrice réduite de {head:0.0000} (écrêtage avant le blanc supprimé)");
        for (int k = 0; k < 3; k++)
        {
            // trajet des gris dans ce canal : linéaire (après matrice réduite) → sortie voulue (LUT), rendu monotone
            var ts = new double[S + 1]; var ys = new double[S + 1];
            double tRun = double.NegativeInfinity, yRun = 0;
            for (int i = 0; i <= S; i++)
            {
                double g = i / (double)S;
                tRun = Math.Max(tRun, Math.Clamp(Raw(k, g) / head, 0, 1));
                yRun = Math.Max(yRun, Math.Clamp(lut.SampleTetra(Vec3.All(g))[k], 0, 1));
                ts[i] = tRun; ys[i] = yRun;
            }
            double t0 = ts[0], tw = ts[S], yw = ys[S];
            double Old(double t) => NvBase.Interp(b.Regamma[k], Math.Min(1, t * head));
            double oldW = Old(tw);
            var dst = new double[NvBase.N];
            double run = 0; int j = 0;
            for (int i = 0; i < NvBase.N; i++)
            {
                double t = i / (double)(NvBase.N - 1), y;
                if (t <= t0) y = t0 > 0 ? ys[0] * t / t0 : ys[0];
                else if (t <= tw)
                {
                    while (j < S && ts[j + 1] < t) j++;
                    double span = ts[j + 1] - ts[j];
                    y = span > 1e-12 ? ys[j] + (ys[j + 1] - ys[j]) * (t - ts[j]) / span : ys[j + 1];
                }
                else y = yw + (Old(t) - oldW);
                run = Math.Max(run, Math.Clamp(y, 0, 1));
                dst[i] = run;
            }
            reg[k] = dst;
        }
        return new NvBase(b.Degamma, matrix, reg, b.Comments.Concat(notes)) { SourcePath = b.SourcePath };
    }
}