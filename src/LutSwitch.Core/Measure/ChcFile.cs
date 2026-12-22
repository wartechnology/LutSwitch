using LutSwitch.Core.Localization;
using System.Buffers.Binary;
using System.Text;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Measure;

/// <summary>
/// Import d'un fichier HCFR (.chc, sérialisation MFC). Même méthode que <c>meilleur-des-2-mondes/outils/chc.py</c> :
/// chaque mesure est un triplet de 3 doubles (X, Y, Z en cd/m²) placé juste avant la balise ASCII <c>taMCCxir</c>.
/// Disposition observée (échelle de gris 10 pas) : gris 10…100 % aux indices 7, 10 … 34 ;
/// primaires/secondaires R G B J C M aux indices 307, 310 … 322 (fichiers complets) ou 163 … 178 (fichiers à 198 triplets).
/// La disposition est vérifiée (gris croissants, chromaticités plausibles) avant usage.
/// </summary>
public sealed class ChcFile
{
    static readonly byte[] Tag = Encoding.ASCII.GetBytes("taMCCxir");
    public const int GrayStart = 7, Stride = 3, GraySteps = 10;
    public static readonly int[] PrimStarts = { 307, 163 };
    public static readonly string[] PrimNames = { "Rouge", "Vert", "Bleu", "Jaune", "Cyan", "Magenta" };
    public static readonly Vec3[] PrimRgb = { new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), new(1, 1, 0), new(0, 1, 1), new(1, 0, 1) };

    public string Path { get; }
    public IReadOnlyList<Vec3> Triplets { get; }
    /// <summary>Indice du premier triplet primaires/secondaires retenu, ou -1 si aucun bloc plausible.</summary>
    public int PrimStart { get; }

    ChcFile(string path, List<Vec3> t)
    {
        Path = path;
        Triplets = t;
        PrimStart = PrimStarts.FirstOrDefault(s => PlausiblePrimaries(t, s), -1);
    }

    public static ChcFile Load(string path) => Parse(File.ReadAllBytes(path), path);

    public static ChcFile Parse(byte[] b, string name = "(mémoire)")
    {
        var list = new List<Vec3>();
        var span = b.AsSpan();
        int i = 0;
        while (true)
        {
            int j = span[i..].IndexOf(Tag);
            if (j < 0) break;
            j += i;
            if (j >= 24)
                list.Add(new(Read(b, j - 24), Read(b, j - 16), Read(b, j - 8)));
            else
                list.Add(new(double.NaN, double.NaN, double.NaN));
            i = j + Tag.Length;
        }
        return new ChcFile(name, list);
    }

    static double Read(byte[] b, int o) => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(o)));

    /// <summary>Valeur « réelle » (non nulle, non aberrante) — même filtre que chc.py pour l'affichage.</summary>
    public static bool IsMeasured(Vec3 v) =>
        !double.IsNaN(v.X) && Math.Abs(v.X) < 1e3 && Math.Abs(v.Y) < 1e3 && Math.Abs(v.Z) < 1e3 &&
        (Math.Abs(v.X) > 1e-6 || Math.Abs(v.Y) > 1e-6 || Math.Abs(v.Z) > 1e-6);

    public bool HasGrays =>
        Triplets.Count > GrayStart + Stride * (GraySteps - 1) &&
        Enumerable.Range(0, GraySteps).All(k => IsMeasured(Triplets[GrayStart + Stride * k])) &&
        Enumerable.Range(1, GraySteps - 1).All(k => Triplets[GrayStart + Stride * k].Y > Triplets[GrayStart + Stride * (k - 1)].Y);

    static bool PlausiblePrimaries(List<Vec3> t, int s)
    {
        if (t.Count <= s + Stride * 5) return false;
        var v = Enumerable.Range(0, 6).Select(k => t[s + Stride * k]).ToArray();
        if (!v.All(IsMeasured) || v.Any(x => x.Y <= 0)) return false;
        var xy = v.Select(Xy.FromXYZ).ToArray();
        return xy[0].x > 0.55 && xy[1].y > 0.5 && xy[2].y < 0.2 && xy[3].x > 0.35 && xy[3].y > 0.4 && xy[4].x < 0.28 && xy[5].y < 0.25;
    }

    /// <summary>Gris 10 … 100 % (niveau, XYZ cd/m²).</summary>
    public IEnumerable<(double Level, Vec3 Xyz)> Grays()
    {
        if (!HasGrays) throw new InvalidDataException(Loc.Pick($"{Path} : échelle de gris 10 pas introuvable (indices {GrayStart}…{GrayStart + Stride * 9})", $"{Path}: 10-step greyscale not found (indices {GrayStart}…{GrayStart + Stride * 9})"));
        for (int k = 0; k < GraySteps; k++)
            yield return ((k + 1) / 10.0, Triplets[GrayStart + Stride * k]);
    }

    /// <summary>Primaires/secondaires 100 % (R G B J C M), vide si absentes.</summary>
    public IEnumerable<(int Index, Vec3 Xyz)> Primaries()
    {
        if (PrimStart < 0) yield break;
        for (int k = 0; k < 6; k++) yield return (k, Triplets[PrimStart + Stride * k]);
    }

    /// <summary>Conversion en série de mesures (gris + primaires/secondaires).</summary>
    public MeasurementSet ToSet()
    {
        var set = new MeasurementSet { Source = Path, Instrument = "HCFR (.chc)" };
        foreach (var (lv, xyz) in Grays())
            set.Items.Add(new(new Patch($"Gris {lv * 100:0}%", Vec3.All(lv), lv >= 1 ? PatchKind.White : PatchKind.Gray, lv), xyz));
        foreach (var (k, xyz) in Primaries())
            set.Items.Add(new(new Patch(PrimNames[k], PrimRgb[k], k < 3 ? PatchKind.Primary : PatchKind.Secondary, 1), xyz));
        return set;
    }
}
