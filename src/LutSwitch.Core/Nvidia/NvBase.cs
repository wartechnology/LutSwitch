using LutSwitch.Core.Localization;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;

namespace LutSwitch.Core.Nvidia;

/// <summary>
/// « Base GPU » : contenu complet du pipeline matériel NVIDIA, format texte <c>.nvbase</c> (patch valentin-base de novideo_srgb) :
/// <code>
/// NVBASE 1
/// # commentaires
/// DEGAMMA   puis 1024 lignes "r g b"           (table indexée sur le signal 10 bits)
/// MATRIX    puis 3 lignes "m0 m1 m2 offset"    (linéaire contenu → linéaire écran)
/// REGAMMA   puis 1024 lignes "r g b"           (table indexée sur le linéaire i/1023)
/// CARD_REGAMMA  (facultatif) 1024 lignes "r g b" : regamma réellement envoyée au pilote, corrigée à la sonde
///               pour une carte qui ne l'applique pas comme la simulation ; REGAMMA reste la table voulue (simulation, résidu).
/// </code>
/// Un code 8 bits c lit la degamma à l'index c*4 + c/64 (réplication 8 → 10 bits).
/// <see cref="Simulate8"/> reproduit exactement le calcul de <c>simhw.py</c>.
/// </summary>
public sealed class NvBase
{
    public const int N = NvApi.LutSize;
    public double[][] Degamma { get; }
    /// <summary>3×4 ligne par ligne : m0 m1 m2 offset.</summary>
    public double[] Matrix { get; }
    public double[][] Regamma { get; }
    /// <summary>Regamma envoyée au pilote si elle diffère de <see cref="Regamma"/> (correction mesurée à travers la carte) ; null sinon.</summary>
    public double[][]? CardRegamma
    {
        get => _card;
        init
        {
            if (value != null && (value.Length != 3 || value.Any(c => c.Length != N))) throw new ArgumentException("regamma carte : 3 × 1024 valeurs attendues");
            _card = value;
        }
    }
    double[][]? _card;
    public List<string> Comments { get; } = new();
    public string? SourcePath { get; init; }

    public NvBase(double[][] degamma, double[] matrix3x4, double[][] regamma, IEnumerable<string>? comments = null)
    {
        if (degamma.Length != 3 || regamma.Length != 3 || degamma.Any(c => c.Length != N) || regamma.Any(c => c.Length != N))
            throw new ArgumentException("degamma/regamma : 3 × 1024 valeurs attendues");
        if (matrix3x4.Length != 12) throw new ArgumentException("matrice 3×4 attendue");
        Degamma = degamma;
        Matrix = matrix3x4;
        Regamma = regamma;
        if (comments != null) Comments.AddRange(comments);
    }

    // ───────────── fichier ─────────────

    public static NvBase Load(string path)
    {
        var b = Parse(File.ReadAllLines(path), Path.GetFileName(path));
        return new NvBase(b.Degamma, b.Matrix, b.Regamma, b.Comments) { SourcePath = path, CardRegamma = b.CardRegamma };
    }

    public static NvBase Parse(IEnumerable<string> rawLines, string name = "(nvbase)")
    {
        var inv = CultureInfo.InvariantCulture;
        var comments = new List<string>();
        var lines = new List<string>();
        foreach (var raw in rawLines)
        {
            var l = raw.Trim();
            if (l.Length == 0) continue;
            if (l[0] == '#') { comments.Add(l[1..].Trim()); continue; }
            lines.Add(l);
        }
        int core = 1 + 1 + N + 1 + 3 + 1 + N;
        bool card = lines.Count == core + 1 + N && lines[core] == "CARD_REGAMMA";
        if ((lines.Count != core && !card) || lines[0] != "NVBASE 1" || lines[1] != "DEGAMMA"
            || lines[2 + N] != "MATRIX" || lines[2 + N + 4] != "REGAMMA")
            throw new InvalidDataException(Loc.Pick($"{name} : fichier .nvbase invalide (structure)", $"{name}: invalid .nvbase file (structure)"));

        double[] Row(string l, int count)
        {
            var p = l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length != count) throw new InvalidDataException(Loc.Pick($"{name} : ligne invalide « {l} »", $"{name}: invalid line “{l}”"));
            var v = p.Select(x => double.Parse(x, NumberStyles.Float, inv)).ToArray();
            if (v.Any(x => !double.IsFinite(x))) throw new InvalidDataException(Loc.Pick($"{name} : valeur non finie « {l} »", $"{name}: non-finite value “{l}”"));
            return v;
        }

        var deg = new double[3][];
        var reg = new double[3][];
        for (int c = 0; c < 3; c++) { deg[c] = new double[N]; reg[c] = new double[N]; }
        for (int i = 0; i < N; i++)
        {
            var d = Row(lines[2 + i], 3);
            var r = Row(lines[2 + N + 5 + i], 3);
            for (int c = 0; c < 3; c++) { deg[c][i] = d[c]; reg[c][i] = r[c]; }
        }
        var m = new double[12];
        for (int r = 0; r < 3; r++) Array.Copy(Row(lines[2 + N + 1 + r], 4), 0, m, r * 4, 4);
        double[][]? cr = null;
        if (card)
        {
            cr = new double[3][];
            for (int c = 0; c < 3; c++) cr[c] = new double[N];
            for (int i = 0; i < N; i++) { var r = Row(lines[core + 1 + i], 3); for (int c = 0; c < 3; c++) cr[c][i] = r[c]; }
        }
        return new NvBase(deg, m, reg, comments) { CardRegamma = cr };
    }

    public void Save(string path)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("NVBASE 1\r\n");
        foreach (var c in Comments) sb.Append("# ").Append(c).Append("\r\n");
        sb.Append("DEGAMMA\r\n");
        for (int i = 0; i < N; i++) sb.Append(string.Format(inv, "{0:0.00000000} {1:0.00000000} {2:0.00000000}\r\n", Degamma[0][i], Degamma[1][i], Degamma[2][i]));
        sb.Append("MATRIX\r\n");
        for (int r = 0; r < 3; r++) sb.Append(string.Format(inv, "{0:0.00000000} {1:0.00000000} {2:0.00000000} {3:0.00000000}\r\n", Matrix[r * 4], Matrix[r * 4 + 1], Matrix[r * 4 + 2], Matrix[r * 4 + 3]));
        sb.Append("REGAMMA\r\n");
        for (int i = 0; i < N; i++) sb.Append(string.Format(inv, "{0:0.00000000} {1:0.00000000} {2:0.00000000}\r\n", Regamma[0][i], Regamma[1][i], Regamma[2][i]));
        if (CardRegamma is { } cr)
        {
            sb.Append("CARD_REGAMMA\r\n");
            for (int i = 0; i < N; i++) sb.Append(string.Format(inv, "{0:0.00000000} {1:0.00000000} {2:0.00000000}\r\n", cr[0][i], cr[1][i], cr[2][i]));
        }
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Empreinte du contenu (identifie la base appliquée, indépendamment du nom de fichier).</summary>
    public string Hash()
    {
        var arrays = Degamma.Concat(Regamma).Append(Matrix).Concat(CardRegamma ?? Array.Empty<double[]>()).ToList();
        var bytes = new byte[arrays.Sum(a => a.Length) * 8];
        int o = 0;
        foreach (var arr in arrays)
            foreach (var v in arr) { BitConverter.TryWriteBytes(bytes.AsSpan(o), v); o += 8; }
        return Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    /// <summary>Problèmes qui empêchent l'application (valeurs hors [0,1], NaN…). Liste vide = OK.</summary>
    public List<string> Validate()
    {
        var p = new List<string>();
        for (int c = 0; c < 3; c++)
        {
            if (Degamma[c].Any(v => v < -1e-6 || v > 1 + 1e-6)) p.Add($"degamma canal {c} hors [0,1]");
            if (Regamma[c].Any(v => v < -1e-6 || v > 1 + 1e-6)) p.Add($"regamma canal {c} hors [0,1]");
            for (int i = 1; i < N; i++)
                if (Regamma[c][i] < Regamma[c][i - 1] - 1e-7) { p.Add($"regamma canal {c} non monotone (index {i})"); break; }
            if (CardRegamma is { } cr)
            {
                if (cr[c].Any(v => v < -1e-6 || v > 1 + 1e-6)) p.Add($"regamma carte canal {c} hors [0,1]");
                for (int i = 1; i < N; i++)
                    if (cr[c][i] < cr[c][i - 1] - 1e-7) { p.Add($"regamma carte canal {c} non monotone (index {i})"); break; }
            }
        }
        if (Matrix.Any(v => Math.Abs(v) > 4)) p.Add("coefficient de matrice aberrant (|m| > 4)");
        return p;
    }

    // ───────────── simulation du matériel ─────────────

    /// <summary>Index de degamma lu par un code 8 bits (réplication des bits : c&lt;&lt;2 | c&gt;&gt;6).</summary>
    public static int Index8(int code) => code * 4 + code / 64;

    Vec3 LinearFromDegamma(double d0, double d1, double d2)
    {
        var m = Matrix;
        return new Vec3(
            Math.Clamp(m[0] * d0 + m[1] * d1 + m[2] * d2 + m[3], 0, 1),
            Math.Clamp(m[4] * d0 + m[5] * d1 + m[6] * d2 + m[7], 0, 1),
            Math.Clamp(m[8] * d0 + m[9] * d1 + m[10] * d2 + m[11], 0, 1));
    }

    /// <summary>Linéaire écran (après matrice, écrêté) pour un code 8 bits.</summary>
    public Vec3 Linear8(int r, int g, int b) =>
        LinearFromDegamma(Degamma[0][Index8(r)], Degamma[1][Index8(g)], Degamma[2][Index8(b)]);

    /// <summary>Sortie matérielle (signal envoyé à l'écran, 0..1) pour un code 8 bits — identique à simhw.py.</summary>
    public Vec3 Simulate8(int r, int g, int b) => RegammaOf(Linear8(r, g, b));

    /// <summary>Entrée continue 0..1 : codes 8 bits exacts si l'entrée tombe dessus, sinon table lue en 10 bits interpolée.</summary>
    public Vec3 Simulate(Vec3 rgb) => RegammaOf(Linear(rgb));

    /// <summary>Entrée 10 bits (mires D3D11 R10G10B10A2) : la degamma est indexée directement par le code.</summary>
    public Vec3 Simulate10(int r, int g, int b) =>
        RegammaOf(LinearFromDegamma(Degamma[0][Math.Clamp(r, 0, N - 1)], Degamma[1][Math.Clamp(g, 0, N - 1)], Degamma[2][Math.Clamp(b, 0, N - 1)]));

    public Vec3 Linear(Vec3 rgb) => LinearFromDegamma(DegammaAt(0, rgb.X), DegammaAt(1, rgb.Y), DegammaAt(2, rgb.Z));

    public double DegammaAt(int c, double v)
    {
        v = Math.Clamp(v, 0, 1);
        double code = v * 255, rc = Math.Round(code);
        if (Math.Abs(code - rc) < 1e-7) return Degamma[c][Index8((int)rc)];
        return Interp(Degamma[c], v);
    }

    public Vec3 RegammaOf(Vec3 lin) => new(Interp(Regamma[0], lin.X), Interp(Regamma[1], lin.Y), Interp(Regamma[2], lin.Z));

    /// <summary>np.interp(x, arange(1024)/1023, table).</summary>
    public static double Interp(double[] table, double x)
    {
        x = Math.Clamp(x, 0, 1) * (table.Length - 1);
        int i = Math.Min((int)x, table.Length - 2);
        return table[i] + (table[i + 1] - table[i]) * (x - i);
    }

    // ───────────── conversions ─────────────

    /// <summary>Base équivalente à une calibration LutSwitch 1 (.nvcal.json : degamma puissance/pied identique sur 3 canaux, matrice 3×3).</summary>
    public static NvBase FromCalibration(NvCalibration cal)
    {
        var t = cal.DegammaTable().Select(v => (double)v).ToArray();
        var m = new double[12];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) m[r * 4 + c] = cal.Matrix[r, c];
        return new NvBase(new[] { t, (double[])t.Clone(), (double[])t.Clone() }, m,
            cal.Regamma.Select(ch => (double[])ch.Clone()).ToArray(),
            new[] { $"converti depuis {cal.Name} (LutSwitch 1, degamma {cal.Gamma:0.0#}, pied {cal.Toe * 255:0}/255)" });
    }

    public NvBase WithRegamma(double[][] regamma, params string[] extraComments) =>
        new(Degamma, Matrix, regamma, Comments.Concat(extraComments)) { SourcePath = SourcePath };

    internal float[][] DegammaF() => Degamma.Select(c => c.Select(v => (float)Math.Clamp(v, 0, 1)).ToArray()).ToArray();
    /// <summary>Base avec une regamma « carte » (envoyée au pilote) ; la regamma voulue et la simulation restent inchangées.</summary>
    public NvBase WithCardRegamma(double[][]? card, params string[] extraComments) =>
        new(Degamma, Matrix, Regamma, (card == null ? Comments.Where(c => !c.StartsWith("regamma carte corrigée", StringComparison.Ordinal)) : Comments).Concat(extraComments))
        { SourcePath = SourcePath, CardRegamma = card };

    internal float[][] RegammaF() => (CardRegamma ?? Regamma).Select(c => c.Select(v => (float)Math.Clamp(v, 0, 1)).ToArray()).ToArray();
    internal float[] MatrixF() => Matrix.Select(v => (float)v).ToArray();

    /// <summary>Applique la base sur un displayId NVAPI (pas de contournement -104 ici : voir <see cref="NvPipeline.ApplyBase"/>).</summary>
    public void ApplyTo(uint displayId) => NvApi.SetBase(displayId, DegammaF(), MatrixF(), RegammaF());

    public override string ToString() =>
        (SourcePath != null ? Path.GetFileName(SourcePath) : "base GPU") + $" [{Hash()}]";
}
