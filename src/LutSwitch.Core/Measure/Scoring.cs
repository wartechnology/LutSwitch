using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Measure;

/// <summary>Power = puissance γ pure ; Bt1886 = γ 2.4 avec le noir de l'écran ; Srgb = courbe sRGB (IEC 61966-2-1, segment linéaire).</summary>
public enum TransferKind { Power, Bt1886, Srgb }

/// <summary>
/// Cible colorimétrique : primaires + blanc D65, courbe (puissance γ ou BT.1886), blanc absolu = blanc mesuré.
/// Même convention que <c>score.py</c> : cible = M_primaires · eotf(signal) · Y_blanc ; Lab rapporté au blanc D65 · Y_blanc.
/// </summary>
public sealed record ColorTarget(Primaries Primaries, double Gamma = 2.4, TransferKind Transfer = TransferKind.Power, string Name = "Rec709 γ2.4")
{
    public static readonly Mat3 Rec709Matrix = Mat3.FromRows(
        new(0.4124564, 0.3575761, 0.1804375), new(0.2126729, 0.7151522, 0.0721750), new(0.0193339, 0.1191920, 0.9503041));

    public static ColorTarget Rec709G24 { get; } = new(Primaries.Rec709, 2.4, TransferKind.Power, "Rec709 γ2.4");
    public static ColorTarget Rec709G26 { get; } = new(Primaries.Rec709, 2.6, TransferKind.Power, "Rec709 γ2.6");
    public static ColorTarget P3G24 { get; } = new(Primaries.P3D65, 2.4, TransferKind.Power, "P3 γ2.4");
    public static ColorTarget P3G26 { get; } = new(Primaries.P3D65, 2.6, TransferKind.Power, "P3 γ2.6");
    public static ColorTarget Srgb { get; } = new(Primaries.Srgb, 2.2, TransferKind.Srgb, "sRGB");
    public static ColorTarget DisplayP3 { get; } = new(Primaries.P3D65, 2.2, TransferKind.Srgb, "Display P3");
    public static ColorTarget AdobeRgb { get; } = new(Primaries.AdobeRgb, 2.2, TransferKind.Power, "Adobe RGB γ2.2");

    /// <summary>
    /// Matrice RGB linéaire → XYZ. Rec709 : matrice sRGB de Lindbloom (blanc 0,95047 / 1 / 1,08883), exactement celle de
    /// score.py et d'HCFR ; autres primaires : calculée depuis les xy.
    /// </summary>
    public Mat3 Matrix { get; } = Primaries == Primaries.Rec709 ? Rec709Matrix : Primaries.RgbToXyz();

    public Vec3 WhiteUnit => Matrix * Vec3.All(1);

    /// <summary>Luminance relative (0..1) d'un signal, noir de l'écran pris en compte en BT.1886.</summary>
    public double Eotf(double v, double blackRel = 0)
    {
        v = Math.Clamp(v, 0, 1);
        if (Transfer == TransferKind.Srgb) return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        if (Transfer == TransferKind.Power || blackRel <= 0) return Math.Pow(v, Gamma);
        double lw = Math.Pow(1, 1 / Gamma), lb = Math.Pow(blackRel, 1 / Gamma);
        double a = Math.Pow(lw - lb, Gamma), b = lb / (lw - lb);
        return a * Math.Pow(Math.Max(v + b, 0), Gamma);
    }

    public Vec3 Xyz(Vec3 rgb, double whiteY, double blackRel = 0) => Matrix * rgb.Map(v => Eotf(v, blackRel)) * whiteY;

    public static ColorTarget Parse(string s) => s.Replace(" ", "").ToLowerInvariant() switch
    {
        "rec709" or "rec709g24" or "709" or "rec709-2.4" => Rec709G24,
        "rec709g26" or "rec709-2.6" => Rec709G26,
        "p3" or "p3g24" or "p3-2.4" => P3G24,
        "p3g26" or "p3-2.6" => P3G26,
        "srgb" => Srgb,
        "displayp3" => DisplayP3,
        "adobergb" or "adobe" => AdobeRgb,
        _ => throw new ArgumentException($"cible inconnue : {s} (rec709, rec709g26, p3, p3g26)"),
    };
}

public sealed record PatchScore(Measurement M, Vec3 TargetXyz, double DeltaE, double? Gamma)
{
    public Xy Measured => Xy.FromXYZ(M.Xyz);
    public Xy Target => Xy.FromXYZ(TargetXyz);
}

public sealed record Stats(double Mean, double Max, int Count)
{
    public static Stats Of(IEnumerable<double> v)
    {
        var a = v.ToArray();
        return a.Length == 0 ? new(double.NaN, double.NaN, 0) : new(a.Average(), a.Max(), a.Length);
    }
    public override string ToString() => Count == 0 ? "—" : $"{Mean:0.00} / {Max:0.00}";
}

/// <summary>Score ΔE2000 d'une série de mesures, à la manière de <c>score.py</c> (référence : blanc mesuré).</summary>
public sealed class ScoreResult
{
    public ColorTarget Target { get; init; } = ColorTarget.Rec709G24;
    public Vec3 WhiteXyz { get; init; }
    public double WhiteY => WhiteXyz.Y;
    public double BlackY { get; init; }
    public List<PatchScore> Patches { get; } = new();

    public IEnumerable<PatchScore> Grays(double minLevel = 0.1) =>
        Patches.Where(p => p.M.Patch.Kind is PatchKind.Gray or PatchKind.White && p.M.Patch.Rgb.X >= minLevel - 1e-9).OrderBy(p => p.M.Patch.Rgb.X);
    public IEnumerable<PatchScore> PrimSec(double level = 1) =>
        Patches.Where(p => p.M.Patch.Kind is PatchKind.Primary or PatchKind.Secondary && Math.Abs(MaxComp(p.M.Patch.Rgb) - level) < 1e-6);
    public IEnumerable<PatchScore> ColorChecker => Patches.Where(p => p.M.Patch.Kind == PatchKind.ColorChecker);

    public Stats GrayStats => Stats.Of(Grays().Select(p => p.DeltaE));
    public Stats PrimStats => Stats.Of(PrimSec().Select(p => p.DeltaE));
    public Stats AllStats => Stats.Of(Patches.Select(p => p.DeltaE));
    public Xy WhiteXy => Xy.FromXYZ(WhiteXyz);
    public double Contrast => BlackY > 0 ? WhiteY / BlackY : double.PositiveInfinity;

    static double MaxComp(Vec3 v) => Math.Max(v.X, Math.Max(v.Y, v.Z));
}

public static class Scoring
{
    /// <summary>
    /// Calcule les ΔE2000 de chaque mesure contre la cible. Blanc de référence = mesure du blanc (100 %) ;
    /// Lab relatif à D65 · Y_blanc (comme score.py : on juge aussi la teinte du blanc).
    /// </summary>
    public static ScoreResult Score(MeasurementSet set, ColorTarget target, bool bt1886Black = false)
    {
        var white = set.White ?? throw new InvalidDataException(Loc.Pick("pas de mesure du blanc (100 %) dans la série", "no white (100 %) measurement in the series"));
        double yw = white.Xyz.Y;
        var black = set.Items.FirstOrDefault(m => m.Patch.Kind == PatchKind.Black);
        double blackRel = bt1886Black && black != null ? black.Xyz.Y / yw : 0;
        var labWhite = target.WhiteUnit * yw;
        var r = new ScoreResult { Target = target, WhiteXyz = white.Xyz, BlackY = black?.Xyz.Y ?? 0 };
        foreach (var m in set.Items)
        {
            if (m.Patch.Kind == PatchKind.Black) continue;
            var t = target.Xyz(m.Patch.Rgb, yw, blackRel);
            double de = Cie.DeltaE2000(Cie.Lab(t, labWhite), Cie.Lab(m.Xyz, labWhite));
            double? g = null;
            if (m.Patch.Kind == PatchKind.Gray && m.Patch.Rgb.X is > 0 and < 1 && m.Xyz.Y > 0)
                g = Math.Log(m.Xyz.Y / yw) / Math.Log(m.Patch.Rgb.X);
            r.Patches.Add(new PatchScore(m, t, de, g));
        }
        return r;
    }

    /// <summary>Écart xy maximal entre deux séries sur les gris communs (critère étape 2 : ±0,002 vs HCFR).</summary>
    public static (double MaxDx, double MaxDy, int Count) CompareGrayXy(MeasurementSet a, MeasurementSet b, double minLevel = 0.1)
    {
        double dx = 0, dy = 0; int n = 0;
        foreach (var m in a.Grays.Where(g => g.Patch.Rgb.X >= minLevel - 1e-9))
        {
            var o = b.Find(m.Patch.Rgb, 1e-3);
            if (o == null) continue;
            var p = m.Chroma; var q = o.Chroma;
            dx = Math.Max(dx, Math.Abs(p.x - q.x)); dy = Math.Max(dy, Math.Abs(p.y - q.y)); n++;
        }
        return (dx, dy, n);
    }
}
