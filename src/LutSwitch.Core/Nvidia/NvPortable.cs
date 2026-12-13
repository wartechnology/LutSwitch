using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;

namespace LutSwitch.Core.Nvidia;

/// <summary>
/// Base GPU « portable » : regamma = courbe sRGB standard, tous les gris portés par la degamma.
/// Constaté sur RTX 3080 (pilote 621) : la carte applique la degamma et la matrice mais <b>ignore la regamma</b>
/// envoyée et la remplace par la courbe sRGB ; une base classique y sort des ombres trop sombres et bleutées.
/// Une base portable donne le même résultat sur une carte qui applique la regamma (5080) et sur une qui l'ignore.
/// Les gris sont exacts par construction ; les couleurs saturées bougent un peu (le résidu DWM du mode Hybride les reprend).
/// </summary>
public static class NvPortable
{
    public const string Marker = "regamma sRGB standard (portable)";

    public static double SrgbEncode(double l) => l <= 0.0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
    public static double SrgbDecode(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    public static bool IsPortable(NvBase b) => b.Comments.Any(c => c.Contains(Marker, StringComparison.Ordinal));

    /// <summary>Sortie d'une carte qui ignore la regamma (la remplace par sRGB) pour un code 8 bits gris.</summary>
    public static Vec3 SrgbCard8(NvBase b, int code)
    {
        var l = b.Linear8(code, code, code);
        return new Vec3(SrgbEncode(l.X), SrgbEncode(l.Y), SrgbEncode(l.Z));
    }

    static double[] SrgbTable() => Enumerable.Range(0, NvBase.N).Select(i => SrgbEncode(i / (NvBase.N - 1.0))).ToArray();

    /// <summary>
    /// Même gris (signal envoyé à l'écran pour chaque index de degamma) que <paramref name="b"/>, avec une regamma sRGB :
    /// degamma(i) = M⁻¹ · (décodage sRGB du gris voulu − décalage). Si un canal doit dépasser 1, la matrice est agrandie d'autant.
    /// </summary>
    public static NvBase ToPortable(NvBase b, string? comment = null)
    {
        int n = NvBase.N;
        var m = b.Matrix;
        var inv = Invert3(m);
        var deg = new double[3][];
        for (int k = 0; k < 3; k++) deg[k] = new double[n];
        double peak = 1;
        for (int i = 0; i < n; i++)
        {
            // gris voulu à cet index : sortie de la base d'origine telle que simulée (regamma voulue)
            double l0 = Math.Clamp(m[0] * b.Degamma[0][i] + m[1] * b.Degamma[1][i] + m[2] * b.Degamma[2][i] + m[3], 0, 1);
            double l1 = Math.Clamp(m[4] * b.Degamma[0][i] + m[5] * b.Degamma[1][i] + m[6] * b.Degamma[2][i] + m[7], 0, 1);
            double l2 = Math.Clamp(m[8] * b.Degamma[0][i] + m[9] * b.Degamma[1][i] + m[10] * b.Degamma[2][i] + m[11], 0, 1);
            var want = new[]
            {
                SrgbDecode(NvBase.Interp(b.Regamma[0], l0)) - m[3],
                SrgbDecode(NvBase.Interp(b.Regamma[1], l1)) - m[7],
                SrgbDecode(NvBase.Interp(b.Regamma[2], l2)) - m[11],
            };
            for (int k = 0; k < 3; k++)
            {
                double d = inv[k * 3] * want[0] + inv[k * 3 + 1] * want[1] + inv[k * 3 + 2] * want[2];
                deg[k][i] = d;
                peak = Math.Max(peak, d);
            }
        }
        var matrix = (double[])m.Clone();
        if (peak > 1 + 1e-9)
        {
            for (int k = 0; k < 3; k++) for (int j = 0; j < 3; j++) matrix[k * 4 + j] *= peak;
            for (int k = 0; k < 3; k++) for (int i = 0; i < n; i++) deg[k][i] /= peak;
        }
        for (int k = 0; k < 3; k++)
        {
            double run = 0;
            for (int i = 0; i < n; i++) { run = Math.Max(run, Math.Clamp(deg[k][i], 0, 1)); deg[k][i] = run; }
        }
        var notes = b.Comments.Where(c => !c.Contains(Marker, StringComparison.Ordinal)).ToList();
        notes.Add(comment ?? $"{Marker} : gris repris dans la degamma (cartes qui ignorent la regamma, ex. RTX 3080)");
        if (peak > 1 + 1e-9) notes.Add($"matrice agrandie de {peak:0.0000} (degamma ramenée sous 1)");
        var reg = SrgbTable();
        return new NvBase(deg, matrix, new[] { reg, (double[])reg.Clone(), (double[])reg.Clone() }, notes) { SourcePath = b.SourcePath };
    }

    /// <summary>
    /// Correction mesurée d'une base portable : pour chaque gris, le linéaire voulu / linéaire produit (décodage sRGB des signaux)
    /// est interpolé sur le niveau (PCHIP) et appliqué au linéaire écran, puis reporté dans la degamma via M⁻¹. Rendue monotone.
    /// </summary>
    public static NvBase CorrectDegamma(NvBase b, double[] levels, Vec3[] produced, Vec3[] expected, double damping, int pass)
    {
        int n = NvBase.N;
        var m = b.Matrix;
        var inv = Invert3(m);
        var f = new Pchip[3];
        for (int k = 0; k < 3; k++)
        {
            var xs = new List<double> { 0 }; var ys = new List<double>();
            var q = new double[levels.Length];
            for (int i = 0; i < levels.Length; i++)
            {
                double want = SrgbDecode(expected[i][k]), got = SrgbDecode(produced[i][k]);
                double r = got > 1e-9 ? Math.Clamp(want / got, 0.5, 2.0) : 1;
                q[i] = 1 + (r - 1) * damping;
            }
            ys.Add(q[0]);
            for (int i = 0; i < levels.Length; i++) if (levels[i] > xs[^1] + 1e-9) { xs.Add(levels[i]); ys.Add(q[i]); }
            if (xs[^1] < 1) { xs.Add(1); ys.Add(1); }
            f[k] = new Pchip(xs, ys);
        }
        var deg = new double[3][];
        for (int k = 0; k < 3; k++) deg[k] = new double[n];
        for (int i = 0; i < n; i++)
        {
            double v = i / (n - 1.0);
            var lin = new double[3];
            for (int k = 0; k < 3; k++)
                lin[k] = (m[k * 4] * b.Degamma[0][i] + m[k * 4 + 1] * b.Degamma[1][i] + m[k * 4 + 2] * b.Degamma[2][i]) * f[k].Eval(v);
            for (int k = 0; k < 3; k++) deg[k][i] = inv[k * 3] * lin[0] + inv[k * 3 + 1] * lin[1] + inv[k * 3 + 2] * lin[2];
        }
        for (int k = 0; k < 3; k++)
        {
            double run = 0;
            for (int i = 0; i < n; i++) { run = Math.Max(run, Math.Clamp(deg[k][i], 0, 1)); deg[k][i] = run; }
        }
        return new NvBase(deg, m, b.Regamma, b.Comments.Append($"degamma corrigée à la sonde (passe {pass})")) { SourcePath = b.SourcePath };
    }

    /// <summary>Inverse de la partie 3×3 d'une matrice 3×4 (ligne par ligne).</summary>
    public static double[] Invert3(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
        double det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("matrice de la base non inversible");
        return new[]
        {
            (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det,
            (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det,
            (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det,
        };
    }
}
