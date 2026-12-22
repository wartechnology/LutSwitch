using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Measure;

/// <summary>Plans de mesure standard (§4 Core.Measure) et conversion vers/depuis les fichiers .ti1 d'Argyll.</summary>
public static class MeasurementPlans
{
    /// <summary>Échelle de gris de 0 à 100 % en <paramref name="steps"/> points (21 → pas de 5 %, 33 → pas de 3,125 %).</summary>
    public static List<Patch> Grays(int steps = 21, bool includeBlack = true)
    {
        if (steps < 2) throw new ArgumentOutOfRangeException(nameof(steps));
        var l = new List<Patch>();
        for (int i = includeBlack ? 0 : 1; i < steps; i++)
        {
            double v = i / (double)(steps - 1);
            l.Add(new Patch(Label(Vec3.All(v)), Vec3.All(v), v <= 0 ? PatchKind.Black : v >= 1 ? PatchKind.White : PatchKind.Gray, v));
        }
        return l;
    }

    /// <summary>Gris 10 … 100 % (10 pas), comme l'échelle HCFR utilisée pour v2 → v5.</summary>
    public static List<Patch> Grays10() => Enumerable.Range(1, 10).Select(k => k / 10.0)
        .Select(v => new Patch(Label(Vec3.All(v)), Vec3.All(v), v >= 1 ? PatchKind.White : PatchKind.Gray, v)).ToList();

    static readonly (string Name, Vec3 Rgb)[] Colors =
    {
        ("Rouge", new(1, 0, 0)), ("Vert", new(0, 1, 0)), ("Bleu", new(0, 0, 1)),
        ("Jaune", new(1, 1, 0)), ("Cyan", new(0, 1, 1)), ("Magenta", new(1, 0, 1)),
    };

    static readonly string[] ColorsEn = { "Red", "Green", "Blue", "Yellow", "Cyan", "Magenta" };

    /// <summary>Primaires et secondaires à plusieurs niveaux de signal (25/50/75/100 % par défaut).</summary>
    public static List<Patch> PrimariesSecondaries(params double[] levels)
    {
        if (levels.Length == 0) levels = new[] { 0.25, 0.5, 0.75, 1.0 };
        var l = new List<Patch>();
        foreach (var lv in levels)
            for (int k = 0; k < Colors.Length; k++)
                l.Add(new Patch($"{(Loc.Lang == "en" ? ColorsEn[k] : Colors[k].Name)} {lv * 100:0}%", Colors[k].Rgb * lv, k < 3 ? PatchKind.Primary : PatchKind.Secondary, lv));
        return l;
    }

    /// <summary>
    /// ColorChecker Classic 24 en valeurs sRGB 8 bits (BabelColor, D50→D65). Le signal est interprété dans l'espace
    /// cible (Rec709/P3) avec son gamma, comme le fait HCFR pour sa mire ColorChecker.
    /// </summary>
    public static readonly (string Name, int R, int G, int B)[] ColorChecker24 =
    {
        ("Dark skin", 115, 82, 68), ("Light skin", 194, 150, 130), ("Blue sky", 98, 122, 157), ("Foliage", 87, 108, 67),
        ("Blue flower", 133, 128, 177), ("Bluish green", 103, 189, 170), ("Orange", 214, 126, 44), ("Purplish blue", 80, 91, 166),
        ("Moderate red", 193, 90, 99), ("Purple", 94, 60, 108), ("Yellow green", 157, 188, 64), ("Orange yellow", 224, 163, 46),
        ("Blue", 56, 61, 150), ("Green", 70, 148, 73), ("Red", 175, 54, 60), ("Yellow", 231, 199, 31),
        ("Magenta", 187, 86, 149), ("Cyan", 8, 133, 161), ("White 9.5", 243, 243, 242), ("Neutral 8", 200, 200, 200),
        ("Neutral 6.5", 160, 160, 160), ("Neutral 5", 122, 122, 121), ("Neutral 3.5", 85, 85, 85), ("Black 2", 52, 52, 52),
    };

    public static List<Patch> ColorChecker() =>
        ColorChecker24.Select(c => new Patch(c.Name, new Vec3(c.R, c.G, c.B) / 255.0, PatchKind.ColorChecker)).ToList();

    /// <summary>Plan « vérification rapide » : gris 21 pas + primaires/secondaires 100 %.</summary>
    public static List<Patch> QuickVerify() => Grays(21).Concat(PrimariesSecondaries(1.0)).ToList();

    /// <summary>Plan « vérification complète » : gris 33 pas, primaires/secondaires 25…100 %, ColorChecker.</summary>
    public static List<Patch> FullVerify() => Grays(33).Concat(PrimariesSecondaries()).Concat(ColorChecker()).ToList();

    public static PatchKind KindOf(Vec3 rgb)
    {
        if (rgb.X == rgb.Y && rgb.Y == rgb.Z) return rgb.X <= 0 ? PatchKind.Black : rgb.X >= 1 ? PatchKind.White : PatchKind.Gray;
        int nz = (rgb.X > 0 ? 1 : 0) + (rgb.Y > 0 ? 1 : 0) + (rgb.Z > 0 ? 1 : 0);
        var vals = new[] { rgb.X, rgb.Y, rgb.Z }.Where(v => v > 0).Distinct().Count();
        if (nz == 1) return PatchKind.Primary;
        if (nz == 2 && vals == 1) return PatchKind.Secondary;
        return PatchKind.Other;
    }

    public static string Label(Vec3 rgb) =>
        rgb.X == rgb.Y && rgb.Y == rgb.Z ? $"{Loc.Pick("Gris", "Grey")} {rgb.X * 100:0.##}%" : $"RGB {rgb.X * 100:0.##} {rgb.Y * 100:0.##} {rgb.Z * 100:0.##}";

    /// <summary>Lit les patchs d'un .ti1 / .ti2 (targen) : RGB en %.</summary>
    public static List<Patch> FromTi1(string path) => FromTi1Table(Cgats.Load(path).First(t => t.Has("RGB_R")));

    public static List<Patch> FromTi1Table(CgatsTable t)
    {
        int r = t.Field("RGB_R"), g = t.Field("RGB_G"), b = t.Field("RGB_B");
        return t.Rows.Select(row =>
        {
            var rgb = new Vec3(t.Num(row, r) / 100, t.Num(row, g) / 100, t.Num(row, b) / 100);
            return new Patch(Label(rgb), rgb, PatchKind.Profile);
        }).ToList();
    }

    /// <summary>Écrit un .ti1 Argyll (pour dispread) à partir d'un plan. Les XYZ attendus sont ceux d'un écran sRGB idéal.</summary>
    public static string ToTi1(IEnumerable<Patch> patches, string originator = "LutSwitch")
    {
        var t = new CgatsTable { Type = "CTI1" };
        t.Keywords.Add(new("DESCRIPTOR", "Argyll Calibration Target chart information 1"));
        t.Keywords.Add(new("ORIGINATOR", originator));
        t.Keywords.Add(new("CREATED", DateTime.Now.ToString("ddd MMM dd HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture)));
        t.Keywords.Add(new("COLOR_REP", "RGB"));
        t.Keywords.Add(new("APPROX_WHITE_POINT", "95.045781 100.000000 108.905751"));
        t.Fields.AddRange(new[] { "SAMPLE_ID", "RGB_R", "RGB_G", "RGB_B", "XYZ_X", "XYZ_Y", "XYZ_Z" });
        var m = Primaries.Srgb.RgbToXyz();
        int i = 1;
        foreach (var p in patches)
        {
            var xyz = m * p.Rgb.Map(Transfer.SrgbDecode) * 100;
            t.Rows.Add(new[] { (i++).ToString(), Cgats.F(p.Rgb.X * 100), Cgats.F(p.Rgb.Y * 100), Cgats.F(p.Rgb.Z * 100), Cgats.F(xyz.X), Cgats.F(xyz.Y), Cgats.F(xyz.Z) });
        }
        return Cgats.Write(t);
    }
}
