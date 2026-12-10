using System.Buffers.Binary;
using System.Text;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Icc;

/// <summary>Lecture minimale d'un profil ICC (v2/v4) : en-tête, table des tags, types courants.</summary>
public sealed class IccFile
{
    public byte[] Data { get; }
    public string Path { get; }
    public Dictionary<string, (int Offset, int Length)> Tags { get; } = new();

    public uint Version => BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(8));
    public string DeviceClass => Encoding.ASCII.GetString(Data, 12, 4);
    public string ColorSpace => Encoding.ASCII.GetString(Data, 16, 4);
    public string Pcs => Encoding.ASCII.GetString(Data, 20, 4);

    IccFile(string path, byte[] data)
    {
        Path = path;
        Data = data;
        if (data.Length < 132 || Encoding.ASCII.GetString(data, 36, 4) != "acsp")
            throw new InvalidDataException($"{path} : pas un profil ICC");
        int n = (int)U32(128);
        for (int i = 0; i < n; i++)
        {
            int p = 132 + 12 * i;
            var sig = Encoding.ASCII.GetString(data, p, 4);
            Tags.TryAdd(sig, ((int)U32(p + 4), (int)U32(p + 8)));
        }
    }

    public static IccFile Load(string path) => new(path, File.ReadAllBytes(path));
    public static IccFile FromBytes(byte[] data, string name = "(mémoire)") => new(name, data);

    public bool Has(string sig) => Tags.ContainsKey(sig);
    public ReadOnlySpan<byte> Tag(string sig)
    {
        var (o, l) = Tags[sig];
        return Data.AsSpan(o, l);
    }
    public string TagType(string sig) => Encoding.ASCII.GetString(Tag(sig)[..4]);

    uint U32(int off) => BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(off));
    static double S15(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadInt32BigEndian(b) / 65536.0;

    public Vec3 ReadXyz(string sig)
    {
        var t = Tag(sig);
        return new(S15(t[8..]), S15(t[12..]), S15(t[16..]));
    }

    public double[] ReadSf32(string sig)
    {
        var t = Tag(sig);
        int n = (t.Length - 8) / 4;
        var r = new double[n];
        for (int i = 0; i < n; i++) r[i] = S15(t[(8 + 4 * i)..]);
        return r;
    }

    public string? ReadText(string sig)
    {
        if (!Has(sig)) return null;
        var t = Tag(sig);
        switch (TagType(sig))
        {
            case "desc":
                int len = (int)BinaryPrimitives.ReadUInt32BigEndian(t[8..]);
                return Encoding.ASCII.GetString(t.Slice(12, Math.Max(0, len - 1)));
            case "mluc":
                int recOff = 16;
                int slen = (int)BinaryPrimitives.ReadUInt32BigEndian(t[(recOff + 4)..]);
                int soff = (int)BinaryPrimitives.ReadUInt32BigEndian(t[(recOff + 8)..]);
                return Encoding.BigEndianUnicode.GetString(t.Slice(soff, slen)).TrimEnd('\0');
            case "text":
                return Encoding.ASCII.GetString(t[8..]).TrimEnd('\0');
        }
        return null;
    }

    public string Description => ReadText("desc") ?? System.IO.Path.GetFileNameWithoutExtension(Path);

    /// <summary>Lit un tag lut16 ('mft2'), typiquement A2B0 d'un profil DisplayCAL.</summary>
    public Lut16 ReadMft2(string sig)
    {
        var t = Tag(sig);
        if (TagType(sig) != "mft2") throw new NotSupportedException($"{sig} : type {TagType(sig)} non géré (mft2 attendu)");
        return Lut16.Parse(t);
    }
}

/// <summary>Tag lut16Type : courbes d'entrée → CLUT (interpolation tétraédrique) → courbes de sortie. Valeurs normalisées 0..1.</summary>
public sealed class Lut16
{
    public int InChannels, OutChannels, GridPoints, InEntries, OutEntries;
    public double[][] InCurves = null!, OutCurves = null!;
    public double[] Clut = null!;   // [grid^3 * out], premier canal d'entrée = variation la plus lente

    public static Lut16 Parse(ReadOnlySpan<byte> span)
    {
        var t = span.ToArray();
        var l = new Lut16
        {
            InChannels = t[8],
            OutChannels = t[9],
            GridPoints = t[10],
        };
        if (l.InChannels != 3 || l.OutChannels != 3) throw new NotSupportedException("mft2 : 3 entrées / 3 sorties attendues");
        l.InEntries = BinaryPrimitives.ReadUInt16BigEndian(t.AsSpan(48));
        l.OutEntries = BinaryPrimitives.ReadUInt16BigEndian(t.AsSpan(50));
        int p = 52;
        double U16() { var v = BinaryPrimitives.ReadUInt16BigEndian(t.AsSpan(p)) / 65535.0; p += 2; return v; }

        l.InCurves = new double[3][];
        for (int c = 0; c < 3; c++) { l.InCurves[c] = new double[l.InEntries]; for (int i = 0; i < l.InEntries; i++) l.InCurves[c][i] = U16(); }
        int g = l.GridPoints;
        l.Clut = new double[g * g * g * 3];
        for (int i = 0; i < l.Clut.Length; i++) l.Clut[i] = U16();
        l.OutCurves = new double[3][];
        for (int c = 0; c < 3; c++) { l.OutCurves[c] = new double[l.OutEntries]; for (int i = 0; i < l.OutEntries; i++) l.OutCurves[c][i] = U16(); }
        return l;
    }

    static double Curve(double[] c, double x)
    {
        x = Math.Clamp(x, 0, 1) * (c.Length - 1);
        int i = Math.Min((int)x, c.Length - 2);
        double f = x - i;
        return c[i] + (c[i + 1] - c[i]) * f;
    }

    public Vec3 Eval(Vec3 rgb)
    {
        double a = Curve(InCurves[0], rgb.X), b = Curve(InCurves[1], rgb.Y), c = Curve(InCurves[2], rgb.Z);
        var o = Tetra(a, b, c);
        return new(Curve(OutCurves[0], o.X), Curve(OutCurves[1], o.Y), Curve(OutCurves[2], o.Z));
    }

    Vec3 Node(int i, int j, int k)
    {
        int g = GridPoints, idx = ((i * g + j) * g + k) * 3;
        return new(Clut[idx], Clut[idx + 1], Clut[idx + 2]);
    }

    Vec3 Tetra(double a, double b, double c)
    {
        int g1 = GridPoints - 1;
        double x = a * g1, y = b * g1, z = c * g1;
        int i = Math.Min((int)x, g1 - 1), j = Math.Min((int)y, g1 - 1), k = Math.Min((int)z, g1 - 1);
        double fx = x - i, fy = y - j, fz = z - k;
        var c000 = Node(i, j, k); var c111 = Node(i + 1, j + 1, k + 1);
        if (fx >= fy && fy >= fz)
        { var c100 = Node(i + 1, j, k); var c110 = Node(i + 1, j + 1, k); return c000 + (c100 - c000) * fx + (c110 - c100) * fy + (c111 - c110) * fz; }
        if (fx >= fz && fz >= fy)
        { var c100 = Node(i + 1, j, k); var c101 = Node(i + 1, j, k + 1); return c000 + (c100 - c000) * fx + (c101 - c100) * fz + (c111 - c101) * fy; }
        if (fz >= fx && fx >= fy)
        { var c001 = Node(i, j, k + 1); var c101 = Node(i + 1, j, k + 1); return c000 + (c001 - c000) * fz + (c101 - c001) * fx + (c111 - c101) * fy; }
        if (fy >= fx && fx >= fz)
        { var c010 = Node(i, j + 1, k); var c110 = Node(i + 1, j + 1, k); return c000 + (c010 - c000) * fy + (c110 - c010) * fx + (c111 - c110) * fz; }
        if (fy >= fz && fz >= fx)
        { var c010 = Node(i, j + 1, k); var c011 = Node(i, j + 1, k + 1); return c000 + (c010 - c000) * fy + (c011 - c010) * fz + (c111 - c011) * fx; }
        { var c001 = Node(i, j, k + 1); var c011 = Node(i, j + 1, k + 1); return c000 + (c001 - c000) * fz + (c011 - c001) * fy + (c111 - c011) * fx; }
    }
}
