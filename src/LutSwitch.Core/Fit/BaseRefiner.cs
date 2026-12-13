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
    /// <summary>Vrai si une passe corrigée a fait mieux que la base de départ.</summary>
    public bool Improved => History.Count > 1 && GrayMean < History[0].GrayMean - 1e-9;

    public string Markdown()
    {
        var sb = new System.Text.StringBuilder("# Base GPU mesurée à travers la carte (sonde)\n\n" +
            "Gris envoyés tels quels, base GPU appliquée par le pilote : ce que la carte affiche vraiment.\n\n" +
            "| Passe | Gris + blanc ΔE00 moy. / max | Y blanc | Blanc xy | ΔE blanc | Décision |\n|---|---|---|---|---|---|\n");
        foreach (var h in History) sb.AppendLine($"| {h.Index} | {h.GrayMean:0.00} / {h.GrayMax:0.00} | {h.WhiteY:0.0} | {h.WhiteX:0.0000} ; {h.WhiteYxy:0.0000} | {h.WhiteDe:0.00} | {h.Decision} |");
        sb.AppendLine().AppendLine("Arrêt : " + StopReason);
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
    readonly Action<string> _log;

    public double[] Levels => _analyser.Levels;
    public int MaxIterations { get; init; } = 4;
    public double Damping { get; init; } = 0.85;
    public double MinGain { get; init; } = 0.03;

    public BaseRefiner(IDisplayModel model, ColorTarget target, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
        // écarts possibles bien plus grands que sur la LUT (−60 % de luminance vu à 10 %) : bornes larges
        _analyser = new GrayRefiner(model, target) { RatioMin = 0.5, RatioMax = 2.0, Damping = 1 };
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
        NvBase? best = null; double bestMean = double.MaxValue, bestMax = 0, prevMean = double.NaN;
        var hist = new List<GrayRefineIteration>();
        string stop = "";
        for (int it = 0; it <= MaxIterations; it++)
        {
            ct.ThrowIfCancellationRequested();
            await apply(cur, ct);
            var xyz = await measure(raw, ct);
            // signal que la base devrait envoyer à l'écran pour chaque gris (simulation exacte du pipeline)
            var expected = codes.Select(c => cur.Simulate8(c, c, c)).ToList();
            var (mean, max, ratios, wDe) = _analyser.Analyse(expected, xyz, xyz[^1]);
            var wxy = Xy.FromXYZ(xyz[^1]);
            _log($"base GPU : passe {it} : ΔE00 {mean:0.00} / {max:0.00}, blanc {xyz[^1].Y:0.0} cd/m² xy ({wxy.x:0.0000} ; {wxy.y:0.0000})");
            string decision;
            if (mean < bestMean - 1e-9) { best = cur; bestMean = mean; bestMax = max; decision = it == 0 ? "base de départ" : "meilleure jusqu'ici"; }
            else decision = "moins bonne : écartée";
            hist.Add(new GrayRefineIteration(it, mean, max, xyz[^1].Y, decision, wxy.x, wxy.y, wDe));
            bool whiteOk = ratios[^1] == Vec3.All(1);
            if (!double.IsNaN(prevMean) && mean > prevMean + MinGain) { stop = $"la passe {it} dégrade les gris : meilleure passe conservée"; break; }
            if (!double.IsNaN(prevMean) && Math.Abs(prevMean - mean) < MinGain && whiteOk) { stop = $"gain < {MinGain} (bruit de mesure)"; break; }
            if (ratios.All(r => r == Vec3.All(1))) { stop = "tous les paliers sont dans le bruit de mesure"; break; }
            if (it == MaxIterations) { stop = $"{MaxIterations} corrections faites"; break; }
            prevMean = mean;
            // signal réellement produit par la carte ≈ signal voulu / rapport (le rapport vaut voulu / effectif)
            var produced = expected.Select((s, i) => new Vec3(s.X / ratios[i].X, s.Y / ratios[i].Y, s.Z / ratios[i].Z)).ToArray();
            cur = Correct(cur, produced, ratios.Select(r => Vec3.All(1) + (r - Vec3.All(1)) * Damping).ToArray(), it + 1);
        }
        var res = new BaseRefineResult { Base = best!, GrayMean = bestMean, GrayMax = bestMax, StopReason = stop };
        res.History.AddRange(hist);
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
