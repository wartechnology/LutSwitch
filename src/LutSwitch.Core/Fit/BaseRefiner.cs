using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

public sealed class BaseRefineResult
{
    public required NvBase Base { get; init; }
    public double GrayMean { get; init; }
    public double GrayMax { get; init; }
    public List<GrayRefineIteration> History { get; } = new();
    public string StopReason { get; set; } = "";
    /// <summary>Écart des gris par passe (|ln Y| + 10 × xy, moyenne ; voir <see cref="BaseRefiner.Error"/>).</summary>
    public List<double> Errors { get; } = new();
    /// <summary>Constat sur la carte (ex. regamma ignorée), vide sinon.</summary>
    public string Note { get; set; } = "";
    /// <summary>Paliers de la meilleure passe : code 8 bits, Y visé, Y mesuré, xy mesuré, tolérance.</summary>
    public List<(int Code, double Target, double Y, double x, double y, double Tol)> Steps { get; } = new();

    public string Markdown()
    {
        var sb = new System.Text.StringBuilder(Loc.Pick("# Base GPU mesurée à travers la carte (sonde)\n\n" +
            "Gris envoyés tels quels, base GPU appliquée par le pilote : ce que la carte affiche vraiment.\n\n" +
            "| Passe | Écart des gris (luminance + teinte) | Gris + blanc ΔE00 moy. / max | Y blanc | Blanc xy | ΔE blanc | Décision |\n|---|---|---|---|---|---|---|\n",
            "# GPU base measured through the card (probe)\n\n" +
            "Greys sent as they are, GPU base applied by the driver: what the card really shows.\n\n" +
            "| Pass | Grey deviation (luminance + tint) | Greys + white ΔE00 mean / max | White Y | White xy | White ΔE | Decision |\n|---|---|---|---|---|---|---|\n"));
        foreach (var h in History)
        {
            string e = h.Index < Errors.Count ? $"{Errors[h.Index] * 100:0.0} %" : "—";
            sb.AppendLine($"| {h.Index} | {e} | {h.GrayMean:0.00} / {h.GrayMax:0.00} | {h.WhiteY:0.0} | {h.WhiteX:0.0000} ; {h.WhiteYxy:0.0000} | {h.WhiteDe:0.00} | {h.Decision} |");
        }
        if (Note.Length > 0) sb.AppendLine().AppendLine(Loc.Pick("Constat : ", "Finding: ") + Note);
        sb.AppendLine().AppendLine(Loc.Pick("Arrêt : ", "Stopped: ") + StopReason);
        if (Steps.Count > 0)
        {
            sb.AppendLine().AppendLine(Loc.Pick("## Paliers de la base gardée\n\n| Code (8 bits) | % | Y visé | Y mesuré | Écart | Tolérance | xy |\n|---|---|---|---|---|---|---|", "## Steps of the base kept\n\n| Code (8-bit) | % | Target Y | Measured Y | Deviation | Tolerance | xy |\n|---|---|---|---|---|---|---|"));
            foreach (var s in Steps)
                sb.AppendLine($"| {s.Code} | {s.Code / 2.55:0.0} | {s.Target:0.000} | {s.Y:0.000} | {(s.Y / s.Target - 1) * 100:+0.0;-0.0;0.0} % | ±{s.Tol * 100:0} % | {s.x:0.0000} ; {s.y:0.0000} |");
        }
        return sb.ToString();
    }
}

/// <summary>
/// Vérification et correction de la base GPU à travers le vrai pipeline : la base est appliquée par le pilote,
/// des gris bruts (codes 8 bits) sont affichés et mesurés. Certaines cartes / pilotes (constaté sur RTX 3080)
/// n'appliquent pas la regamma comme la simulation (ombres assombries) : l'écart mesuré est reporté sur les
/// entrées de la regamma que ces gris atteignent, et on recommence tant que ça s'améliore. La meilleure passe est gardée.
/// </summary>
public sealed class BaseRefiner
{
    readonly GrayRefiner _analyser;
    readonly ColorTarget _target;
    readonly Action<string> _log;

    /// <summary>Niveaux mesurés : exactement des codes 8 bits (la cible est calculée sur le code réellement affiché).</summary>
    public double[] Levels => _analyser.Levels;
    public int MaxIterations { get; init; } = 6;
    public double Damping { get; init; } = 0.85;
    /// <summary>Gain minimal (écart moyen des gris, voir <see cref="Error"/>) pour continuer.</summary>
    public double MinGain { get; init; } = 0.005;
    /// <summary>Écart moyen en dessous duquel on peut s'arrêter (≈ 1,5 % de luminance)…</summary>
    public double Good { get; init; } = 0.015;
    /// <summary>
    /// … à condition que chaque palier soit aussi dans sa tolérance : <see cref="StepTol"/> de luminance (+ 10 × xy),
    /// élargie dans le noir où la sonde est moins précise (+ <see cref="StepTolNits"/> / Y visé en cd/m²).
    /// Ex. ±3 % : ≈ ±4 % à 1 cd/m² (10 %), ±8 % à 0,2 cd/m².
    /// </summary>
    public double StepTol { get; init; } = 0.03;
    public double StepTolNits { get; init; } = 0.01;
    /// <summary>Paliers ajoutés dans les ombres (là où l'écart moyen les noie).</summary>
    public static readonly double[] ShadowLevels = { 0.04, 0.0625, 0.0875, 0.125, 0.175 };
    /// <summary>Paliers visés sous ce niveau (cd/m²) : corrigés, mais hors critère d'arrêt (lecture de sonde peu fiable).</summary>
    public double MinStopNits { get; init; } = 0.3;

    public BaseRefiner(IDisplayModel model, ColorTarget target, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
        _target = target;
        var levels = GrayRefiner.DefaultLevels.Concat(ShadowLevels).Select(Code).Where(c => c > 0 && c < 255)
            .Distinct().OrderBy(c => c).Select(c => c / 255.0).ToArray();
        // écarts possibles bien plus grands que sur la LUT (−60 % de luminance vu à 10 %) : bornes larges
        _analyser = new GrayRefiner(model, target) { RatioMin = 0.5, RatioMax = 2.0, Damping = 1, Levels = levels };
    }

    /// <summary>
    /// Écart des gris (hors blanc) : moyenne de |ln(Y mesuré / Y visé)| + 10 × écart xy. Contrairement au ΔE00 (qui pèse peu
    /// les gris sombres, comme dans HCFR), un gris à 10 % trop sombre de 25 % ou bleuté compte autant qu'un gris clair.
    /// </summary>
    public double Error(IReadOnlyList<Vec3> xyz)
    {
        var white = xyz[^1]; double sum = 0;
        for (int i = 0; i < Levels.Length; i++)
        {
            var ideal = _target.WhiteUnit * _target.Eotf(Levels[i]) * white.Y;
            var m = xyz[i];
            if (m.Y <= 0 || ideal.Y <= 0) { sum += 1; continue; }
            var a = Xy.FromXYZ(m); var b = Xy.FromXYZ(ideal);
            sum += Math.Abs(Math.Log(m.Y / ideal.Y)) + 10 * Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.y - b.y));
        }
        return sum / Levels.Length;
    }

    /// <summary>Écart d'un palier (|ln Y| + 10 × xy) et sa tolérance ; null si inexploitable.</summary>
    (double Err, double Tol, double Target)? Step(IReadOnlyList<Vec3> xyz, int i)
    {
        var white = xyz[^1];
        var ideal = _target.WhiteUnit * _target.Eotf(Levels[i]) * white.Y;
        var m = xyz[i];
        if (m.Y <= 0 || ideal.Y <= 0) return null;
        var a = Xy.FromXYZ(m); var b = Xy.FromXYZ(ideal);
        return (Math.Abs(Math.Log(m.Y / ideal.Y)) + 10 * Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.y - b.y)), StepTol + StepTolNits / ideal.Y, ideal.Y);
    }

    /// <summary>Paliers hors tolérance (voir <see cref="StepTol"/>).</summary>
    /// <remarks>Mêmes critères que la vérification par mode : luminance (±3 %, plus large vers le noir) et teinte séparément ;
    /// paliers visés sous <see cref="MinStopNits"/> jamais comptés (même lus à 0 : bruit de sonde près du noir).</remarks>
    public List<int> OutOfTolerance(IReadOnlyList<Vec3> xyz)
    {
        var bad = new List<int>();
        var white = xyz[^1];
        var tw = Xy.FromXYZ(_target.WhiteUnit);
        for (int i = 0; i < Levels.Length; i++)
        {
            double t = _target.Eotf(Levels[i]) * white.Y * _target.WhiteUnit.Y;
            if (t < MinStopNits) continue;
            var m = xyz[i];
            if (m.Y <= 0) { bad.Add(i); continue; }
            var q = Xy.FromXYZ(m);
            double dxy = Math.Max(Math.Abs(q.x - tw.x), Math.Abs(q.y - tw.y));
            if (Math.Abs(Math.Log(m.Y / t)) > ModeVerification.Tolerance(t) || dxy > ModeVerification.GrayXyTol * (t < 2 ? 2 : 1)) bad.Add(i);
        }
        return bad;
    }

    /// <summary>Code 8 bits affiché pour un niveau (les mires et le pilote travaillent sur ces codes).</summary>
    public static int Code(double g) => (int)Math.Round(Math.Clamp(g, 0, 1) * 255);

    /// <param name="apply">Applique cette base sur l'écran mesuré (pilote NVIDIA).</param>
    /// <param name="measure">Affiche ces signaux tels quels (la base appliquée par le pilote s'y ajoute) et renvoie leurs XYZ mesurés.</param>
    public async Task<BaseRefineResult> RunAsync(NvBase start, Func<NvBase, CancellationToken, Task> apply,
        Func<IReadOnlyList<Vec3>, CancellationToken, Task<Vec3[]>> measure, CancellationToken ct = default)
    {
        var codes = Levels.Select(Code).Append(255).ToArray();
        var raw = codes.Select(c => Vec3.All(c / 255.0)).ToList();
        var cur = start;
        NvBase? best = null; double bestErr = double.MaxValue, bestMean = 0, bestMax = 0, prevErr = double.NaN;
        Vec3[]? bestXyz = null;
        int prevBad = int.MaxValue, bestBad = int.MaxValue;
        var hist = new List<GrayRefineIteration>();
        var errs = new List<double>();
        string stop = "", res0Note = "";
        Vec3[]? prevKeys = null, prevXyz = null;
        for (int it = 0; it <= MaxIterations; it++)
        {
            ct.ThrowIfCancellationRequested();
            await apply(cur, ct);
            // empreinte de chaque code : linéaire après degamma + matrice, et table de regamma (carte) à cet endroit
            var b0 = cur;
            var keys = codes.Select(c => { var l = b0.Linear8(c, c, c); var t = b0.CardRegamma ?? b0.Regamma;
                return new Vec3(l.X + NvBase.Interp(t[0], Math.Clamp(l.X, 0, 1)) * 7, l.Y + NvBase.Interp(t[1], Math.Clamp(l.Y, 0, 1)) * 7, l.Z + NvBase.Interp(t[2], Math.Clamp(l.Z, 0, 1)) * 7); }).ToList();
            var xyz = await GrayRefiner.MeasureChangedAsync(raw, keys, prevKeys, prevXyz, measure, _log, ct);
            prevKeys = keys.ToArray(); prevXyz = xyz;
            // signal que la base devrait envoyer à l'écran pour chaque gris (simulation exacte du pipeline)
            var expected = codes.Select(c => cur.Simulate8(c, c, c)).ToList();
            var (mean, max, ratios, wDe) = _analyser.Analyse(expected, xyz, xyz[^1]);
            var wxy = Xy.FromXYZ(xyz[^1]);
            double err = Error(xyz);
            _log(Loc.Pick($"base GPU : passe {it} : écart des gris {err * 100:0.0} %, ΔE00 {mean:0.00} / {max:0.00}, blanc {xyz[^1].Y:0.0} cd/m² xy ({wxy.x:0.0000} ; {wxy.y:0.0000})", $"GPU base: pass {it}: grey deviation {err * 100:0.0} %, ΔE00 {mean:0.00} / {max:0.00}, white {xyz[^1].Y:0.0} cd/m² xy ({wxy.x:0.0000}; {wxy.y:0.0000})"));
            string decision;
            var bad = OutOfTolerance(xyz);
            if (bad.Count > 0) _log(Loc.Pick($"base GPU : paliers hors tolérance : {string.Join(", ", bad.Select(i => Code(Levels[i])))}", $"GPU base: steps out of tolerance: {string.Join(", ", bad.Select(i => Code(Levels[i])))}"));
            if (bad.Count < bestBad || (bad.Count == bestBad && err < bestErr - 1e-9))
            { best = cur; bestErr = err; bestBad = bad.Count; bestMean = mean; bestMax = max; bestXyz = xyz; decision = it == 0 ? Loc.Pick("base de départ", "starting base") : Loc.Pick("meilleure jusqu'ici", "best so far"); }
            else decision = Loc.Pick("moins bonne : écartée", "worse: discarded");
            hist.Add(new GrayRefineIteration(it, mean, max, xyz[^1].Y, decision, wxy.x, wxy.y, wDe));
            errs.Add(err);
            if (!double.IsNaN(prevErr) && err > prevErr + 0.01 && bad.Count >= prevBad) { stop = Loc.Pick($"la passe {it} dégrade les gris : meilleure passe conservée", $"pass {it} makes the greys worse: best pass kept"); break; }
            if (err < Good && bad.Count == 0) { stop = Loc.Pick($"écart des gris < {Good * 100:0.#} % et chaque palier dans sa tolérance", $"grey deviation < {Good * 100:0.#} % and every step within tolerance"); break; }
            // gain moyen faible : on continue tant que des paliers hors tolérance rentrent (ombres noyées dans la moyenne)
            if (!double.IsNaN(prevErr) && prevErr - err < MinGain && bad.Count >= prevBad) { stop = Loc.Pick($"gain < {MinGain * 100:0.#} % (bruit de mesure)", $"gain < {MinGain * 100:0.#} % (measurement noise)"); break; }
            if (ratios.All(r => r == Vec3.All(1))) { stop = Loc.Pick("tous les paliers sont dans le bruit de mesure", "every step is within measurement noise"); break; }
            if (it == MaxIterations) { stop = Loc.Pick($"{MaxIterations} corrections faites", $"{MaxIterations} corrections done"); break; }
            prevErr = err; prevBad = bad.Count;
            // signal réellement produit par la carte ≈ signal voulu / rapport (le rapport vaut voulu / effectif)
            var produced = expected.Select((s, i) => new Vec3(s.X / ratios[i].X, s.Y / ratios[i].Y, s.Z / ratios[i].Z)).ToArray();
            if (it == 0 && !NvPortable.IsPortable(cur) && IgnoresRegamma(cur, codes, produced, expected, ratios))
            {
                // la carte remplace la regamma par sRGB : base portable (gris dans la degamma), remesurée à la passe suivante
                _log(Loc.Pick("base GPU : la carte ignore la regamma (courbe sRGB à la place) → base portable, gris repris dans la degamma", "GPU base: the card ignores the regamma (sRGB curve instead) → portable base, greys moved to the degamma"));
                res0Note = Loc.Pick("la carte ignore la regamma envoyée (courbe sRGB à la place) : base portable, gris portés par la degamma", "the card ignores the regamma it is sent (sRGB curve instead): portable base, greys carried by the degamma");
                cur = NvPortable.ToPortable(cur);
                continue;
            }
            cur = NvPortable.IsPortable(cur)
                ? NvPortable.CorrectDegamma(cur, codes.Select(c => c / 255.0).ToArray(), produced, expected.ToArray(), Damping, it + 1)
                : Correct(cur, produced, ratios.Select(r => Vec3.All(1) + (r - Vec3.All(1)) * Damping).ToArray(), it + 1);
        }
        var res = new BaseRefineResult { Base = best!, GrayMean = bestMean, GrayMax = bestMax, StopReason = stop };
        res.History.AddRange(hist);
        res.Errors.AddRange(errs);
        res.Note = res0Note;
        if (bestXyz != null)
            for (int i = 0; i < Levels.Length; i++)
                if (Step(bestXyz, i) is { } s) { var q = Xy.FromXYZ(bestXyz[i]); res.Steps.Add((Code(Levels[i]), s.Target, bestXyz[i].Y, q.x, q.y, s.Tol)); }
        return res;
    }

    /// <summary>
    /// Regamma « carte » (envoyée au pilote) corrigée : chaque entrée est multipliée par le rapport (signal voulu / signal effectif) du gris qui l'atteint,
    /// interpolé en PCHIP sur la position linéaire ; au-delà du blanc, rapport du blanc. Rendue monotone.
    /// </summary>
    /// <remarks>
    /// La position réellement lue par la carte est retrouvée dans la table actuelle (là où elle vaut le signal produit) :
    /// la carte peut lire ailleurs que la simulation (index tronqué, autre domaine…) ; le rapport y est placé.
    /// </remarks>
    public static NvBase Correct(NvBase b, Vec3[] produced, Vec3[] ratios, int pass)
    {
        var reg = new double[3][];
        for (int k = 0; k < 3; k++)
        {
            var old = (b.CardRegamma ?? b.Regamma)[k];
            var xs = new List<double> { 0 }; var ys = new List<double> { ratios[0][k] };
            for (int i = 0; i < produced.Length; i++)
            {
                double t = ReadPosition(old, produced[i][k]);
                if (t > xs[^1] + 1e-7) { xs.Add(t); ys.Add(ratios[i][k]); }
            }
            double tw = xs[^1], rw = ys[^1];
            var f = xs.Count >= 2 ? new Pchip(xs, ys) : null;
            var dst = new double[NvBase.N];
            double run = 0;
            for (int i = 0; i < NvBase.N; i++)
            {
                double t = i / (double)(NvBase.N - 1);
                double r = f == null ? 1 : t <= tw ? f.Eval(t) : rw;
                run = Math.Max(run, Math.Clamp(old[i] * r, 0, 1));
                dst[i] = run;
            }
            reg[k] = dst;
        }
        return b.WithCardRegamma(reg, $"regamma carte corrigée à la sonde (passe {pass}) ; la regamma voulue (simulation, résidu) est inchangée");
    }

    /// <summary>
    /// Vrai si les signaux produits collent nettement mieux à « regamma remplacée par sRGB » qu'à la base telle qu'envoyée
    /// (gris hors blanc, 3 canaux, écart moyen |ln| ; au moins 2 % d'écart avec la base pour décider).
    /// </summary>
    public static bool IgnoresRegamma(NvBase b, int[] codes, Vec3[] produced, IReadOnlyList<Vec3> expected, Vec3[] ratios)
    {
        double eh = 0, es = 0; int n = 0;
        for (int i = 0; i < codes.Length - 1; i++)
        {
            var s = NvPortable.SrgbCard8(b, codes[i]);
            for (int k = 0; k < 3; k++)
            {
                double p = produced[i][k], e = expected[i][k], q = s[k];
                double r = ratios[i][k];
                if (r <= 0.501 || r >= 1.999 || r == 1) continue;   // rapport écrêté, inconnu (modèle non inversible) ou dans le bruit
                if (p <= 1e-6 || e <= 1e-6 || q <= 1e-6) continue;
                eh += Math.Abs(Math.Log(p / e)); es += Math.Abs(Math.Log(p / q)); n++;
            }
        }
        if (n == 0) return false;
        eh /= n; es /= n;
        return eh > 0.02 && es < 0.6 * eh;
    }

    /// <summary>Position (0..1) où une table monotone atteint la valeur v (interpolation linéaire entre entrées).</summary>
    public static double ReadPosition(double[] table, double v)
    {
        int n = table.Length;
        if (v <= table[0]) return 0;
        if (v >= table[n - 1]) return 1;
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (table[mid] < v) lo = mid; else hi = mid; }
        double span = table[hi] - table[lo];
        return (lo + (span > 1e-12 ? (v - table[lo]) / span : 0)) / (n - 1);
    }
}
