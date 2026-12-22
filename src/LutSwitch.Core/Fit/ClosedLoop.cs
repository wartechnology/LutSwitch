using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

/// <summary>Réglages de la boucle fermée (§3 de la spec).</summary>
public sealed record ClosedLoopOptions
{
    /// <summary>Amortissement : fraction de la correction calculée réellement appliquée (0,7 = 70 %).</summary>
    public double Damping { get; init; } = 0.7;
    /// <summary>Bruit de la sonde sur OLED : en dessous, on ne corrige pas un palier (ne jamais « corriger du bruit »).</summary>
    public double NoiseY { get; init; } = 0.01;
    public double NoiseXy { get; init; } = 0.001;
    /// <summary>Le blanc n'est corrigé que si son xy s'écarte de la cible de plus que ce seuil.</summary>
    public double WhiteXyTolerance { get; init; } = 0.001;
    /// <summary>Raccord doux de la correction du blanc à partir de ce code 8 bits (230 ≈ 90 %).</summary>
    public int WhiteBlendFromCode8 { get; init; } = 230;
    public ColorTarget Target { get; init; } = ColorTarget.Rec709G24;
    /// <summary>Profondeur des mires de mesure (10 = codes 10 bits, indexation directe de la degamma).</summary>
    public int PatternBits { get; init; } = 10;
    /// <summary>Gamma local de l'écran près du blanc (signal → luminance) pour la correction du blanc.</summary>
    public double DisplayGamma { get; init; } = 2.4;
    /// <summary>Variation max. du signal de blanc par canal et par itération (0,02 = 2 %) : jamais de grand saut.</summary>
    public double WhiteMaxStep { get; init; } = 0.02;
    /// <summary>Sensibilité minimale retenue près du blanc (WOLED mesuré ~0,25) : en dessous, le pas serait démesuré.</summary>
    public double MinSensitivity { get; init; } = 0.25;
    /// <summary>Variation relative d'une primaire en dessous de laquelle la mesure est du bruit (sensibilité non mise à jour).</summary>
    public double SensitivityNoise { get; init; } = 0.004;
}

/// <summary>Diagnostic d'un palier de gris.</summary>
public sealed record GrayStepInfo(double Level, Vec3 Signal, Vec3 Effective, Vec3 Wanted, Vec3 Ratio, bool WithinNoise, double ErrY, double ErrXy);

/// <summary>Correction du blanc calculée (signal de sortie au blanc avant → après).</summary>
public sealed record WhiteStepInfo(Vec3 Before, Vec3 After, Vec3 LinearRatio, Vec3 Sensitivity, Xy Measured, bool Skipped);

/// <summary>
/// Boucle fermée gris/blanc — portage de <c>fitH3.py</c> (gris) et <c>make_v4.py</c>/<c>make_v5.py</c> (blanc).
/// <list type="bullet">
/// <item>Gris : signal effectif = modèle⁻¹(mesure), signal voulu = modèle⁻¹(cible) ; ratio = voulu / effectif par canal,
/// interpolé en PCHIP sur le signal de sortie, amorti, multiplié à la regamma, regamma gardée monotone.</item>
/// <item>Blanc : traité à part avec les primaires natives (la matrice sature), raccord smoothstep depuis 90 % ;
/// la sensibilité réelle de l'écran près du maximum est mesurée entre deux itérations et utilisée pour extrapoler.</item>
/// </list>
/// </summary>
public static class ClosedLoop
{
    /// <summary>Signal envoyé à l'écran par la base pour une mire grise (même quantification que les mires).</summary>
    public static Vec3 OutputSignal(NvBase b, double level, int bits)
    {
        if (bits == 8) { int c = (int)Math.Round(level * 255, MidpointRounding.AwayFromZero); return b.Simulate8(c, c, c); }
        int k = (int)Math.Round(level * 1023, MidpointRounding.AwayFromZero);
        return b.Simulate10(k, k, k);
    }

    /// <summary>
    /// Étalon modèle ↔ sonde (facultatif) : pour chaque palier, rapport modèle(signal connu) / mesure(signal connu), par composante XYZ.
    /// fitH3 utilisait la LUT 3D seule mesurée à HCFR ; ici n'importe quelle série « signal connu → mesure » convient
    /// (ex. gris natifs mesurés base neutre). Sans étalon : simple facteur d'échelle cd/m² → unités du modèle.
    /// </summary>
    public sealed class ModelCalibration
    {
        readonly double[] _levels; readonly Vec3[] _factors;
        public double Scale { get; }
        ModelCalibration(double[] levels, Vec3[] factors, double scale) { _levels = levels; _factors = factors; Scale = scale; }

        public static ModelCalibration FromScale(double cdPerModelUnit) => new(Array.Empty<double>(), Array.Empty<Vec3>(), cdPerModelUnit);

        public static ModelCalibration FromReference(IDisplayModel model, IEnumerable<(double Level, Vec3 Signal, Vec3 Measured)> refs)
        {
            var l = refs.OrderBy(r => r.Level).ToList();
            var f = l.Select(r => { var m = model.ToXyz(r.Signal); return new Vec3(m.X / r.Measured.X, m.Y / r.Measured.Y, m.Z / r.Measured.Z); }).ToArray();
            return new(l.Select(r => r.Level).ToArray(), f, double.NaN);
        }

        /// <summary>Mesure (cd/m²) → unités du modèle, au palier donné.</summary>
        public Vec3 ToModel(double level, Vec3 measured)
        {
            if (_levels.Length == 0) return measured / Scale;
            var k = FactorAt(level);
            return new(measured.X * k.X, measured.Y * k.Y, measured.Z * k.Z);
        }

        Vec3 FactorAt(double level)
        {
            if (level <= _levels[0]) return _factors[0];
            if (level >= _levels[^1]) return _factors[^1];
            int i = 0; while (_levels[i + 1] < level) i++;
            double t = (level - _levels[i]) / (_levels[i + 1] - _levels[i]);
            return _factors[i] * (1 - t) + _factors[i + 1] * t;
        }
    }

    /// <summary>Inverse numérique du modèle (Gauss–Newton, jacobienne par différences finies), comme Finv de fitH3.</summary>
    public static Vec3 Invert(IDisplayModel model, Vec3 targetXyz, Vec3 start, int iterations = 30)
    {
        var x = start;
        const double h = 1e-5;
        for (int it = 0; it < iterations; it++)
        {
            var f0 = Eval(model, x);
            var j = new Mat3();
            for (int k = 0; k < 3; k++)
            {
                var xp = k == 0 ? x with { X = x.X + h } : k == 1 ? x with { Y = x.Y + h } : x with { Z = x.Z + h };
                var col = (Eval(model, xp) - f0) / h;
                j[0, k] = col.X; j[1, k] = col.Y; j[2, k] = col.Z;
            }
            var jt = j.Transpose();
            var a = jt * j;
            for (int k = 0; k < 3; k++) a[k, k] += 1e-9;
            var dx = a.Inverse() * (jt * (targetXyz - f0));
            x = (x + dx).Map(v => Math.Clamp(v, 1e-5, 1.2));
            if (Math.Abs(dx.X) + Math.Abs(dx.Y) + Math.Abs(dx.Z) < 1e-12) break;
        }
        return x;
    }

    /// <summary>Modèle prolongé linéairement au-delà de 1 (le profil ICC est borné à [0, 1]).</summary>
    static Vec3 Eval(IDisplayModel m, Vec3 x)
    {
        var c = x.Map(v => Math.Clamp(v, 0, 1));
        var f = m.ToXyz(c);
        const double e = 1e-3;
        for (int k = 0; k < 3; k++)
        {
            double over = x[k] - 1;
            if (over <= 0) continue;
            var lo = k == 0 ? c with { X = 1 - e } : k == 1 ? c with { Y = 1 - e } : c with { Z = 1 - e };
            f += (f - m.ToXyz(lo)) / e * over;
        }
        return f;
    }

    /// <summary>
    /// Une itération de correction des gris (fitH3). <paramref name="measured"/> : gris mesurés à travers <paramref name="b"/>.
    /// Le palier 100 % ne sert qu'à fixer le blanc de référence ; son ratio vaut <paramref name="whiteRatio"/> (1 = inchangé).
    /// </summary>
    public static (NvBase Base, List<GrayStepInfo> Steps) GrayStep(NvBase b, MeasurementSet measured, IDisplayModel model,
        ModelCalibration cal, ClosedLoopOptions o, Vec3? whiteRatio = null)
    {
        var white = measured.White ?? throw new InvalidDataException(Loc.Pick("blanc (100 %) absent des mesures", "white (100 %) missing from the measurements"));
        double yw = white.Xyz.Y;
        var tgtWhite = o.Target.WhiteUnit;
        var grays = measured.Grays.Where(m => m.Patch.Rgb.X > 0 && m.Patch.Rgb.X < 1).ToList();
        if (grays.Count < 3) throw new InvalidDataException(Loc.Pick("au moins 3 paliers de gris requis", "at least 3 grey steps required"));
        var steps = new List<GrayStepInfo>();
        foreach (var m in grays)
        {
            double lv = m.Patch.Rgb.X;
            var din = OutputSignal(b, lv, o.PatternBits);
            var ideal = tgtWhite * o.Target.Eotf(lv) * yw;
            var deff = Invert(model, cal.ToModel(lv, m.Xyz), din);
            var dstar = Invert(model, cal.ToModel(lv, ideal), din);
            var r = new Vec3(dstar.X / deff.X, dstar.Y / deff.Y, dstar.Z / deff.Z);
            var mx = Xy.FromXYZ(m.Xyz); var tx = Xy.FromXYZ(ideal);
            double errY = m.Xyz.Y / ideal.Y - 1, errXy = Math.Max(Math.Abs(mx.x - tx.x), Math.Abs(mx.y - tx.y));
            bool quiet = Math.Abs(errY) < o.NoiseY && errXy < o.NoiseXy;
            if (quiet) r = Vec3.All(1);
            r = Vec3.All(1) + (r - Vec3.All(1)) * o.Damping;
            steps.Add(new GrayStepInfo(lv, din, deff, dstar, r, quiet, errY, errXy));
        }
        var wOut = OutputSignal(b, 1, o.PatternBits);
        var wr = Vec3.All(1) + ((whiteRatio ?? Vec3.All(1)) - Vec3.All(1)) * o.Damping;
        var reg = new double[3][];
        for (int k = 0; k < 3; k++)
        {
            var pts = new List<(double X, double R)> { (0.0, steps[0].Ratio[k]) };
            pts.AddRange(steps.Select(s => (s.Signal[k], s.Ratio[k])));
            pts.Add((wOut[k], wr[k]));
            pts.Sort((p, q) => p.X.CompareTo(q.X));
            var xs = new List<double>(); var rs = new List<double>();
            foreach (var p in pts)
                if (xs.Count == 0 || p.X - xs[^1] > 1e-6) { xs.Add(p.X); rs.Add(p.R); }
            var f = new Pchip(xs, rs);
            var src = b.Regamma[k];
            var dst = new double[NvBase.N];
            double run = 0;
            for (int i = 0; i < NvBase.N; i++)
            {
                double v = Math.Clamp(src[i] * f.Eval(src[i]), 0, 1);
                run = Math.Max(run, v);
                dst[i] = run;
            }
            reg[k] = dst;
        }
        return (b.WithRegamma(reg, $"boucle fermée gris : {steps.Count(s => !s.WithinNoise)} paliers corrigés, amorti {o.Damping:P0}"), steps);
    }

    /// <summary>
    /// Raccord du blanc (make_v4/make_v5) : la regamma est multipliée par 1 + (r − 1)·smoothstep(t), t allant de 0 au linéaire
    /// du gris <paramref name="fromCode8"/> à 1 au linéaire du blanc, avec r = cible / sortie actuelle au blanc. Monotone, borné.
    /// </summary>
    public static NvBase WhiteBlend(NvBase b, Vec3 targetWhiteSignal, int fromCode8 = 230, string? comment = null)
    {
        var lw = b.Linear8(255, 255, 255);
        var l9 = b.Linear8(fromCode8, fromCode8, fromCode8);
        var ow = b.RegammaOf(lw);
        var reg = new double[3][];
        for (int k = 0; k < 3; k++)
        {
            double r = targetWhiteSignal[k] / ow[k];
            var src = b.Regamma[k];
            var dst = new double[NvBase.N];
            double run = double.NegativeInfinity;
            for (int i = 0; i < NvBase.N; i++)
            {
                double x = i / 1023.0;
                double t = Math.Clamp((x - l9[k]) / Math.Max(lw[k] - l9[k], 1e-6), 0, 1);
                double s = t * t * (3 - 2 * t);
                double v = Math.Clamp(src[i] * (1 + (r - 1) * s), 0, 1);
                run = Math.Max(run, v);
                dst[i] = run;
            }
            reg[k] = dst;
        }
        return b.WithRegamma(reg, comment ?? $"blanc → {targetWhiteSignal.X:0.000000} {targetWhiteSignal.Y:0.000000} {targetWhiteSignal.Z:0.000000}, raccord depuis {fromCode8}");
    }

    /// <summary>
    /// Signal de blanc visé pour amener le blanc mesuré sur la cible (xy D65), à partir des primaires natives
    /// (<paramref name="nativePrimaries"/> : colonnes = XYZ de R, G, B pleins). La luminance est conservée sauf si un canal
    /// devait dépasser 1 (on baisse alors le tout). <paramref name="sensitivity"/> : réponse réelle / réponse du modèle, par canal.
    /// </summary>
    public static WhiteStepInfo WhiteTarget(NvBase b, Vec3 measuredWhite, Mat3 nativePrimaries, Xy target, Vec3 sensitivity, ClosedLoopOptions o)
    {
        var ow = OutputSignal(b, 1, 8);
        var mx = Xy.FromXYZ(measuredWhite);
        if (Math.Abs(mx.x - target.x) < o.WhiteXyTolerance && Math.Abs(mx.y - target.y) < o.WhiteXyTolerance)
            return new WhiteStepInfo(ow, ow, Vec3.All(1), sensitivity, mx, true);
        var inv = nativePrimaries.Inverse();
        var w = inv * measuredWhite;
        var wt = inv * target.ToXYZ(measuredWhite.Y);
        var rho = new Vec3(wt.X / w.X, wt.Y / w.Y, wt.Z / w.Z);
        double g = o.DisplayGamma;
        // plafond : aucun canal au-delà de 1
        double cap = 1;
        for (int k = 0; k < 3; k++)
        {
            double maxRho = Math.Pow(1 / Math.Max(ow[k], 1e-9), g);
            if (rho[k] > maxRho) cap = Math.Min(cap, maxRho / rho[k]);
        }
        rho *= cap;
        double Step(int k) => ow[k] * (1 + Math.Clamp((Math.Pow(rho[k], 1 / g) - 1) / Math.Max(sensitivity[k], o.MinSensitivity), -o.WhiteMaxStep, o.WhiteMaxStep));
        var after = new Vec3(Step(0), Step(1), Step(2)).Map(v => Math.Clamp(v, 0, 1));
        return new WhiteStepInfo(ow, after, rho, sensitivity, mx, false);
    }

    /// <summary>
    /// Sensibilité réelle près du blanc entre deux itérations : variation mesurée de la contribution linéaire de chaque primaire
    /// rapportée à la variation attendue du signal (loi γ). Bornée à [min ; 2], moyennée (géométrique) avec la précédente ; inchangée si le signal ou la réponse est dans le bruit.
    /// (Sur le WOLED de la spec : ~0,25, l'écran réagit ~4× moins que le modèle près du maximum.)
    /// </summary>
    public static Vec3 Sensitivity(Vec3 signalBefore, Vec3 whiteBefore, Vec3 signalAfter, Vec3 whiteAfter, Mat3 nativePrimaries, double gamma, Vec3 previous,
        double noise = 0.004, double min = 0.25)
    {
        var inv = nativePrimaries.Inverse();
        var wa = inv * whiteBefore; var wb = inv * whiteAfter;
        double S(int k)
        {
            double expected = Math.Pow(signalAfter[k] / signalBefore[k], gamma) - 1;
            if (Math.Abs(expected) < 5e-4) return previous[k];
            double got = wb[k] / wa[k] - 1;
            // Réponse noyée dans le bruit de la sonde : on garde l'estimation précédente (sinon sensibilité ~0 → pas ×10).
            if (Math.Abs(got) < noise) return previous[k];
            return Math.Clamp(Math.Sqrt(previous[k] * Math.Clamp(got / expected, min, 2)), min, 2);
        }
        return new(S(0), S(1), S(2));
    }

    /// <summary>Primaires natives d'après le modèle (colonnes = XYZ de R, G, B pleins, mis à l'échelle cd/m²).</summary>
    public static Mat3 ModelPrimaries(IDisplayModel model, double cdPerUnit) =>
        Mat3.FromColumns(model.ToXyz(new(1, 0, 0)) * cdPerUnit, model.ToXyz(new(0, 1, 0)) * cdPerUnit, model.ToXyz(new(0, 0, 1)) * cdPerUnit);
}
