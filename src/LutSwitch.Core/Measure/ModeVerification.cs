using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Modes;

namespace LutSwitch.Core.Measure;

/// <summary>Un palier de gris vérifié : code 8 bits, Y visé / mesuré (cd/m²), xy mesuré, tolérance, verdict.</summary>
public sealed record StepCheck(int Code, double Target, double Y, double X, double Yxy, double Tol, bool Counted, bool Ok)
{
    public double Deviation => Target > 0 ? Y / Target - 1 : double.NaN;
}

/// <summary>Bilan des paliers comptés : nombre hors tolérance et plus grand écart de luminance (signé) avec son niveau (0..1).</summary>
public sealed record StepSummary(int Counted, int Bad, double WorstDeviation, double WorstLevel)
{
    public static StepSummary Of(IEnumerable<StepCheck> steps)
    {
        var l = steps.Where(s => s.Counted).ToList();
        var w = l.Where(s => double.IsFinite(s.Deviation)).OrderByDescending(s => Math.Abs(s.Deviation)).FirstOrDefault();
        return new(l.Count, l.Count(s => !s.Ok), w?.Deviation ?? 0, (w?.Code ?? 0) / 255.0);
    }

    /// <summary>« +19 % à 5 % » : écart de luminance et niveau de gris.</summary>
    public static string Worst(double deviation, double level) =>
        Loc.F("verify.steps.worst", (deviation * 100).ToString("+0.#;-0.#;0", Loc.Culture), (level * 100).ToString("0", Loc.Culture));

    public string Text => Counted == 0 ? Loc.T("verify.steps.none")
        : Bad == 0 ? Loc.F("verify.steps.ok", Worst(WorstDeviation, WorstLevel)) : Loc.F("verify.steps.bad", Bad, Worst(WorstDeviation, WorstLevel));
}

/// <summary>Résultat de la vérification d'un mode : gris palier par palier, blanc, couleurs.</summary>
public sealed class ModeCheck
{
    public AppMode Mode { get; init; }
    public string Name { get; init; } = "";
    public List<StepCheck> Steps { get; } = new();
    public required ScoreResult Score { get; init; }
    public double WhiteDxy { get; init; }
    /// <summary>Mode non mesuré (moteur DWM refusé, base refusée…) : message, sinon null.</summary>
    public string? Error { get; init; }
    public bool GraysOk => Error == null && Steps.All(s => s.Ok);
    public bool WhiteOk => Error == null && WhiteDxy <= ModeVerification.WhiteTol;
    public bool ColorsOk => Error == null && (double.IsNaN(Score.PrimStats.Mean) || Score.PrimStats.Mean <= ModeVerification.ColorMeanTol);
    public bool Ok => GraysOk && WhiteOk && ColorsOk;
    /// <summary>Ce qu'une correction automatique peut rattraper (gris et blanc) ; les couleurs se refont par une calibration complète.</summary>
    public bool Correctable => Error == null && (!GraysOk || !WhiteOk);
    /// <summary>Paliers hors tolérance (pour comparer avant / après une correction).</summary>
    public int BadCount => Error != null ? int.MaxValue / 4 : Steps.Count(s => !s.Ok) + (WhiteOk ? 0 : 1);
    public string? Note { get; set; }

    public static ModeCheck Failed(AppMode mode, string name, string error) => new() { Mode = mode, Name = name, Score = new ScoreResult(), Error = error };

    public string Verdict => Error != null ? Loc.F("verify.v.error", Error) : Ok ? Loc.T("verify.v.ok") :
        string.Join(", ", new[] { GraysOk ? null : Loc.F("verify.v.grays", Steps.Count(s => !s.Ok)), WhiteOk ? null : Loc.T("verify.v.white"),
            ColorsOk ? null : Loc.T("verify.v.colors") }.Where(s => s != null));
}

/// <summary>
/// Vérification finale dans les modes d'application : mêmes mires (gris par codes 8 bits exacts, ombres incluses, blanc,
/// primaires et secondaires) mesurées à travers le vrai chemin de chaque mode, tolérances palier par palier.
/// Tableau comparable à HCFR (Y visé = blanc mesuré × gamma cible du code affiché).
/// </summary>
public static class ModeVerification
{
    /// <summary>Tolérance de luminance d'un palier (±3 %), élargie vers le noir de <see cref="StepTolNits"/> / Y cd/m².</summary>
    public const double StepTol = 0.03, StepTolNits = 0.01;
    /// <summary>Paliers visés sous ce niveau : affichés, hors verdict (lecture de sonde peu fiable).</summary>
    public const double MinNits = 0.3;
    /// <summary>Teinte d'un gris : écart xy max (≈ ΔE 2 à mi-gris : bruit réel d'une sonde colorimètre + correction), doublé sous 2 cd/m².</summary>
    public const double GrayXyTol = 0.005;
    public const double WhiteTol = 0.003;
    public const double ColorMeanTol = 2.0;

    /// <summary>Niveaux de gris : ceux de l'affinage + paliers d'ombre, en codes 8 bits exacts.</summary>
    public static int[] GrayCodes() => GrayRefiner.DefaultLevels.Concat(BaseRefiner.ShadowLevels).Select(BaseRefiner.Code)
        .Where(c => c > 0 && c < 255).Distinct().OrderBy(c => c).ToArray();

    public static double Tolerance(double targetNits) => StepTol + StepTolNits / Math.Max(targetNits, 1e-6);

    /// <summary>Mires : noir, gris (codes 8 bits), primaires/secondaires à 100 %, puis le blanc en dernier.</summary>
    public static List<Patch> Plan()
    {
        var l = new List<Patch> { new(Loc.Pick("noir", "black"), Vec3.All(0), PatchKind.Black, 0) };
        l.AddRange(GrayCodes().Select(c => new Patch($"{Loc.Pick("gris", "grey")} {c}", Vec3.All(c / 255.0), PatchKind.Gray, c / 255.0)));
        l.AddRange(MeasurementPlans.PrimariesSecondaries(1.0));
        l.Add(new Patch(Loc.Pick("blanc", "white"), Vec3.All(1), PatchKind.White, 1));
        return l;
    }

    public static ModeCheck Evaluate(AppMode mode, string name, MeasurementSet set, ColorTarget target)
    {
        var score = Scoring.Score(set, target);
        var mc = new ModeCheck { Mode = mode, Name = name, Score = score, WhiteDxy = WhiteDxy(score) };
        mc.Steps.AddRange(Steps(score, eightBit: true));
        return mc;
    }

    /// <summary>Écart xy maximal du blanc mesuré à celui de la cible.</summary>
    public static double WhiteDxy(ScoreResult s)
    {
        var tw = Xy.FromXYZ(s.Target.WhiteUnit); var mw = s.WhiteXy;
        return Math.Max(Math.Abs(mw.x - tw.x), Math.Abs(mw.y - tw.y));
    }

    /// <summary>Vrai si gris (palier par palier), blanc et couleurs sont dans les tolérances de la vérification par mode.</summary>
    public static bool Conform(ScoreResult s, StepSummary steps) =>
        steps.Bad == 0 && WhiteDxy(s) <= WhiteTol && (double.IsNaN(s.PrimStats.Mean) || s.PrimStats.Mean <= ColorMeanTol);

    /// <summary>
    /// Verdict de chaque palier de gris d'une série notée. La cible est prise au niveau réellement affiché : code 8 bits exact
    /// (<paramref name="eightBit"/>, vérification par mode) ou mire arrondie à 10 bits (vérifications rapide et complète).
    /// </summary>
    public static List<StepCheck> Steps(ScoreResult s, bool eightBit = false)
    {
        var list = new List<StepCheck>();
        var tw = Xy.FromXYZ(s.Target.WhiteUnit);
        // plancher du verdict : 0,3 cd/m², ou 5 × le noir mesuré (LCD / VA : les paliers proches du noir de la dalle sont inatteignables)
        double floor = Math.Max(MinNits, 5 * Math.Max(s.BlackY, 0));
        foreach (var m in s.Patches.Select(p => p.M).Where(i => i.Patch.Kind == PatchKind.Gray).OrderBy(i => i.Patch.Rgb.X))
        {
            int code = BaseRefiner.Code(m.Patch.Rgb.X);
            double level = eightBit ? code / 255.0 : Math.Round(Math.Clamp(m.Patch.Rgb.X, 0, 1) * 1023) / 1023;
            double t = s.Target.Eotf(level) * s.WhiteY;
            double tol = Tolerance(t);
            var q = Xy.FromXYZ(m.Xyz);
            bool counted = t >= floor;
            double dev = m.Xyz.Y > 0 && t > 0 ? Math.Abs(Math.Log(m.Xyz.Y / t)) : double.PositiveInfinity;
            double dxy = Math.Max(Math.Abs(q.x - tw.x), Math.Abs(q.y - tw.y));
            bool ok = !counted || (dev <= tol && dxy <= GrayXyTol * (t < 2 ? 2 : 1));
            list.Add(new StepCheck(code, t, m.Xyz.Y, q.x, q.y, tol, counted, ok));
        }
        return list;
    }

    public static string Markdown(IEnumerable<ModeCheck> checks, string? title = null)
    {
        title ??= Loc.Pick("Vérification finale par mode", "Final check in each mode");
        var sb = new System.Text.StringBuilder($"# {title}\n\n" + Loc.Pick(
            "Mêmes mires dans chaque mode, à travers son vrai chemin (base GPU du pilote, moteur DWM). " +
            $"Gris : ±{StepTol * 100:0} % de luminance (plus large sous ~2 cd/m²), teinte ±{GrayXyTol:0.000} en xy ; blanc ±{WhiteTol:0.000} ; " +
            $"couleurs ΔE00 moyen ≤ {ColorMeanTol:0}. Paliers sous {MinNits} cd/m² (ou 5 × le noir mesuré) : indicatifs.\n\n",
            "Same patches in each mode, through its real path (driver GPU base, DWM engine). " +
            $"Greys: ±{StepTol * 100:0} % luminance (wider below ~2 cd/m²), tint ±{GrayXyTol:0.000} in xy; white ±{WhiteTol:0.000}; " +
            $"colours mean ΔE00 ≤ {ColorMeanTol:0}. Steps below {MinNits} cd/m² (or 5 × the measured black): for information only.\n\n"));
        var list = checks.ToList();
        sb.AppendLine(Loc.Pick("| Mode | Verdict | Gris ΔE00 moy. / max | Couleurs ΔE00 moy. / max | Blanc xy | Y blanc |",
            "| Mode | Verdict | Greys ΔE00 mean / max | Colours ΔE00 mean / max | White xy | White Y |") + "\n|---|---|---|---|---|---|");
        foreach (var c in list)
            sb.AppendLine(c.Error != null ? $"| {c.Name} | ✖ {c.Verdict} | — | — | — | — |"
                : $"| {c.Name} | {(c.Ok ? "✔ " : "✖ ")}{c.Verdict} | {c.Score.GrayStats} | {c.Score.PrimStats} | {c.Score.WhiteXy.x:0.0000} ; {c.Score.WhiteXy.y:0.0000} | {c.Score.WhiteY:0.0} |");
        foreach (var c in list.Where(c => c.Error == null))
        {
            sb.AppendLine().AppendLine($"## {c.Name}");
            if (c.Note != null) sb.AppendLine().AppendLine(c.Note);
            sb.AppendLine().AppendLine(Loc.Pick("| Code (8 bits) | % | Y visé | Y mesuré | Écart | Tolérance | xy | |",
                "| Code (8-bit) | % | Target Y | Measured Y | Deviation | Tolerance | xy | |") + "\n|---|---|---|---|---|---|---|---|");
            foreach (var s in c.Steps)
                sb.AppendLine($"| {s.Code} | {s.Code / 2.55:0.0} | {s.Target:0.000} | {s.Y:0.000} | {s.Deviation * 100:+0.0;-0.0;0.0} % | ±{s.Tol * 100:0} % | {s.X:0.0000} ; {s.Yxy:0.0000} | {(!s.Counted ? Loc.Pick("indicatif", "info") : s.Ok ? "✔" : "✖")} |");
            var prim = c.Score.PrimSec().ToList();
            if (prim.Count > 0)
            {
                sb.AppendLine().AppendLine(Loc.Pick("| Couleur 100 % | xy mesuré | xy visé | ΔE00 |", "| Colour 100 % | Measured xy | Target xy | ΔE00 |") + "\n|---|---|---|---|");
                foreach (var p in prim)
                    sb.AppendLine($"| {p.M.Patch.Label} | {p.Measured.x:0.0000} ; {p.Measured.y:0.0000} | {p.Target.x:0.0000} ; {p.Target.y:0.0000} | {p.DeltaE:0.00} |");
            }
        }
        return sb.ToString();
    }
}
