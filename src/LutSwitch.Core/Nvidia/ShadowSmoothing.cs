using LutSwitch.Core.Color;

namespace LutSwitch.Core.Nvidia;

/// <summary>
/// Lissage des ombres d'une base GPU, contre le banding : la base remonte brutalement les ombres de la dalle sur
/// quelques codes (marches ×2,5 vers 9 % de gris). On répartit cette remontée sur plus de codes.
/// <para>
/// Méthode : pour chaque canal, la courbe des gris (code 8 bits → signal de sortie) est lissée sur les codes 1..<c>UpTo</c>
/// (marches lissées par un noyau gaussien, somme conservée : noir et code UpTo inchangés), puis réalisée exactement
/// en réécrivant la degamma de ces codes (lin = regamma⁻¹(sortie), degamma = matrice⁻¹ · lin). La regamma, la matrice
/// et tout le reste de la base sont intacts. La base d'origine n'est jamais modifiée : on produit une copie.
/// </para>
/// </summary>
public static class ShadowSmoothing
{
    /// <summary>Niveaux proposés dans l'application : 0 = désactivé.</summary>
    public static readonly (int Level, string Name, double Sigma)[] Levels =
    {
        (0, "désactivé", 0), (1, "léger", 2), (2, "moyen", 3.5), (3, "fort", 5.5),
    };

    public const int UpTo = 64;      // codes 1..64 (≈ 25 % de gris) : zone où la base remonte les ombres
    const int Taper = 12;            // retour progressif à la courbe d'origine sur les 12 derniers codes

    public static double SigmaOf(int level) =>
        Levels.FirstOrDefault(l => l.Level == level) is { Name: not null } l ? l.Sigma : throw new ArgumentException($"niveau de lissage inconnu : {level} (0 à 3)");

    public static string NameOf(int level) => Levels.FirstOrDefault(l => l.Level == level).Name ?? level.ToString();

    /// <summary>Copie lissée de la base (niveau 1 à 3). Niveau 0 : la base elle-même.</summary>
    public static NvBase Apply(NvBase b, int level)
    {
        double sigma = SigmaOf(level);
        if (sigma <= 0) return b;

        // 1. courbe des gris actuelle, par canal
        var outp = new double[3][];
        for (int k = 0; k < 3; k++) outp[k] = new double[UpTo + 1];
        for (int c = 0; c <= UpTo; c++)
        {
            var o = b.Simulate8(c, c, c);
            outp[0][c] = o.X; outp[1][c] = o.Y; outp[2][c] = o.Z;
        }

        // 2. marches lissées (gaussienne), retour progressif à l'original près de UpTo, somme conservée
        var target = new double[3][];
        for (int k = 0; k < 3; k++)
        {
            var s = new double[UpTo + 1];
            for (int c = 1; c <= UpTo; c++) s[c] = outp[k][c] - outp[k][c - 1];
            var sm = new double[UpTo + 1];
            int r = (int)Math.Ceiling(3 * sigma);
            for (int c = 1; c <= UpTo; c++)
            {
                double acc = 0, wsum = 0;
                for (int j = c - r; j <= c + r; j++)
                {
                    if (j < 1 || j > UpTo) continue;   // pas de réflexion : le noyau se recentre en bord
                    double w = Math.Exp(-0.5 * (j - c) * (j - c) / (sigma * sigma));
                    acc += w * s[j]; wsum += w;
                }
                double blend = c <= UpTo - Taper ? 1 : (UpTo - c) / (double)Taper;
                sm[c] = blend * acc / wsum + (1 - blend) * s[c];
            }
            double total = s.Sum(), got = sm.Sum();
            double scale = got > 0 ? total / got : 1;
            target[k] = new double[UpTo + 1];
            target[k][0] = outp[k][0];
            for (int c = 1; c <= UpTo; c++) target[k][c] = target[k][c - 1] + sm[c] * scale;
        }

        // 3. réalisation exacte par la degamma : lin = regamma⁻¹(cible), degamma = M⁻¹ (lin − offset)
        var m = b.Matrix;
        var M = Mat3.FromArray(new[] { m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10] });
        var inv = M.Inverse();
        var off = new Vec3(m[3], m[7], m[11]);
        var deg = b.Degamma.Select(ch => (double[])ch.Clone()).ToArray();
        var newAt = new Vec3[UpTo + 1];
        newAt[0] = new Vec3(deg[0][0], deg[1][0], deg[2][0]);
        for (int c = 1; c <= UpTo; c++)
        {
            var lin = new Vec3(InverseInterp(b.Regamma[0], target[0][c]), InverseInterp(b.Regamma[1], target[1][c]), InverseInterp(b.Regamma[2], target[2][c]));
            var d = inv * (lin - off);
            newAt[c] = new Vec3(Math.Clamp(d.X, 0, 1), Math.Clamp(d.Y, 0, 1), Math.Clamp(d.Z, 0, 1));
        }
        // degamma 10 bits : codes 8 bits remplacés, indices intermédiaires décalés du même écart (interpolé)
        for (int k = 0; k < 3; k++)
        {
            double Delta(int c) => (k == 0 ? newAt[c].X : k == 1 ? newAt[c].Y : newAt[c].Z) - b.Degamma[k][NvBase.Index8(c)];
            for (int c = 0; c < UpTo; c++)
            {
                int i0 = NvBase.Index8(c), i1 = NvBase.Index8(c + 1);
                double d0 = Delta(c), d1 = Delta(c + 1);
                for (int i = i0; i <= i1; i++)
                    deg[k][i] = Math.Clamp(b.Degamma[k][i] + d0 + (d1 - d0) * (i - i0) / (double)(i1 - i0), 0, 1);
            }
            for (int i = 1; i <= NvBase.Index8(UpTo); i++) deg[k][i] = Math.Max(deg[k][i], deg[k][i - 1]);   // monotone
        }
        return new NvBase(deg, (double[])b.Matrix.Clone(), b.Regamma.Select(ch => (double[])ch.Clone()).ToArray(),
            b.Comments.Append($"ombres lissées : niveau {level} ({NameOf(level)}, σ {sigma} codes, codes 1-{UpTo}) depuis {b}"))
            { SourcePath = b.SourcePath };
    }

    /// <summary>Plus petit x (0..1) tel que regamma(x) = y (regamma monotone, interpolée linéairement).</summary>
    public static double InverseInterp(double[] t, double y)
    {
        int n = t.Length;
        if (y <= t[0]) return 0;
        if (y >= t[n - 1]) return 1;
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (t[mid] < y) lo = mid; else hi = mid; }
        double span = t[hi] - t[lo];
        double f = span > 0 ? (y - t[lo]) / span : 0;
        return (lo + f) / (n - 1);
    }

    /// <summary>Marches de gris 8 bits (luminance du signal), rapportées à la marche native 1/255, codes 1..255.</summary>
    public static double[] StepRatios(NvBase b)
    {
        double Lum(Vec3 v) => 0.2126 * v.X + 0.7152 * v.Y + 0.0722 * v.Z;
        var s = Enumerable.Range(0, 256).Select(i => Lum(b.Simulate8(i, i, i))).ToArray();
        return Enumerable.Range(1, 255).Select(i => (s[i] - s[i - 1]) * 255).ToArray();
    }

    /// <summary>Écart de clarté ΔL* (CIE, blanc = signal 1, sortie supposée en gamma 2,4) entre deux bases, codes gris 1..UpTo.</summary>
    public static double[] LightnessShift(NvBase a, NvBase b)
    {
        double Lum(Vec3 v) => 0.2126 * v.X + 0.7152 * v.Y + 0.0722 * v.Z;
        static double Lstar(double y) => y > 216.0 / 24389 ? 116 * Math.Cbrt(y) - 16 : y * 24389.0 / 27;
        return Enumerable.Range(1, UpTo).Select(c => Lstar(Math.Pow(Lum(b.Simulate8(c, c, c)), 2.4)) - Lstar(Math.Pow(Lum(a.Simulate8(c, c, c)), 2.4))).ToArray();
    }

    /// <summary>Écart de luminance (%, sortie supposée en gamma 2,4) entre deux bases, pour chaque code gris 1..UpTo.</summary>
    public static double[] LuminanceShiftPercent(NvBase a, NvBase b)
    {
        double Lum(Vec3 v) => 0.2126 * v.X + 0.7152 * v.Y + 0.0722 * v.Z;
        return Enumerable.Range(1, UpTo).Select(c =>
        {
            double la = Math.Pow(Lum(a.Simulate8(c, c, c)), 2.4), lb = Math.Pow(Lum(b.Simulate8(c, c, c)), 2.4);
            return la > 0 ? (lb / la - 1) * 100 : 0;
        }).ToArray();
    }
}
