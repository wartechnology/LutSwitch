using LutSwitch.Core.Localization;
using System.Globalization;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Measure;

/// <summary>
/// Fichier de mesures Argyll (.ti3, produit par dispread) : RGB_R/G/B en % et XYZ_X/Y/Z.
/// Si NORMALIZED_TO_Y_100 = YES, les XYZ sont relatifs (blanc Y = 100) et LUMINANCE_XYZ_CDM2 donne le blanc absolu.
/// </summary>
public sealed class Ti3File
{
    public string Path { get; private init; } = "";
    public CgatsTable Table { get; private init; } = null!;
    /// <summary>Table de calibration (CAL) éventuelle, contenue dans le même fichier.</summary>
    public CgatsTable? Calibration { get; private init; }
    public Vec3? WhiteAbsolute { get; private init; }
    public bool Normalized { get; private init; }
    public List<(Vec3 Rgb, Vec3 Xyz)> Patches { get; } = new();

    public static Ti3File Load(string path) => Parse(File.ReadAllText(path), path);

    public static Ti3File Parse(string text, string name = "(mémoire)")
    {
        var tables = Cgats.Parse(text);
        var t = tables.FirstOrDefault(x => x.Has("RGB_R") && x.Has("XYZ_X"))
            ?? throw new InvalidDataException(Loc.Pick($"{name} : table RGB_XYZ introuvable", $"{name}: RGB_XYZ table not found"));
        var lum = t.Keyword("LUMINANCE_XYZ_CDM2");
        Vec3? white = null;
        if (lum != null)
        {
            var p = lum.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (p.Length == 3) white = new(p[0], p[1], p[2]);
        }
        var f = new Ti3File
        {
            Path = name,
            Table = t,
            Calibration = tables.FirstOrDefault(x => x.Type == "CAL" || x.Has("RGB_I")),
            WhiteAbsolute = white,
            Normalized = string.Equals(t.Keyword("NORMALIZED_TO_Y_100"), "YES", StringComparison.OrdinalIgnoreCase),
        };
        int r = t.Field("RGB_R"), g = t.Field("RGB_G"), b = t.Field("RGB_B"), x = t.Field("XYZ_X"), y = t.Field("XYZ_Y"), z = t.Field("XYZ_Z");
        foreach (var row in t.Rows)
            f.Patches.Add((new(t.Num(row, r) / 100, t.Num(row, g) / 100, t.Num(row, b) / 100), new(t.Num(row, x), t.Num(row, y), t.Num(row, z))));
        return f;
    }

    /// <summary>Facteur relatif → cd/m² (1 si les valeurs sont déjà absolues ou si la luminance est inconnue).</summary>
    public double AbsoluteScale => Normalized && WhiteAbsolute is { } w ? w.Y / 100 : 1;

    /// <summary>Moyenne des XYZ (absolus) des patchs de même RGB (dispread répète souvent le blanc).</summary>
    public Vec3? Average(Vec3 rgb, double tol = 1e-6)
    {
        var m = Patches.Where(p => Math.Abs(p.Rgb.X - rgb.X) < tol && Math.Abs(p.Rgb.Y - rgb.Y) < tol && Math.Abs(p.Rgb.Z - rgb.Z) < tol).ToList();
        if (m.Count == 0) return null;
        var s = m.Aggregate(new Vec3(0, 0, 0), (a, p) => a + p.Xyz);
        return s / m.Count * AbsoluteScale;
    }

    public MeasurementSet ToSet()
    {
        var set = new MeasurementSet { Source = Path, Instrument = Table.Keyword("TARGET_INSTRUMENT") };
        foreach (var grp in Patches.GroupBy(p => (Math.Round(p.Rgb.X, 6), Math.Round(p.Rgb.Y, 6), Math.Round(p.Rgb.Z, 6))))
        {
            var rgb = grp.First().Rgb;
            var xyz = grp.Aggregate(new Vec3(0, 0, 0), (a, p) => a + p.Xyz) / grp.Count() * AbsoluteScale;
            set.Items.Add(new(new Patch(MeasurementPlans.Label(rgb), rgb, MeasurementPlans.KindOf(rgb), rgb.X == rgb.Y && rgb.Y == rgb.Z ? rgb.X : double.NaN), xyz, grp.Count()));
        }
        return set;
    }
}
