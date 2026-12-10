using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

/// <summary>
/// Paramétrage de la base GPU de <c>opt.py</c> (213 paramètres) :
/// degamma par canal = 24 incréments softplus cumulés (25 nœuds KD uniformes, 0 → 1, monotone par construction),
/// matrice 3×3 + offset, regamma par canal = 30 incréments softplus (31 nœuds KR non uniformes) entre lo et hi.
/// </summary>
public static class BaseParams
{
    public const int Count = 72 + 9 + 3 + 90 + 3 + 3;   // 180 + 33 = 213
    public const int OffM = 72, OffO = 81, OffR = 84, OffRlo = 174, OffRhi = 177;

    public static readonly double[] KD = Enumerable.Range(0, 25).Select(i => i / 24.0).ToArray();
    public static readonly double[] KR = new double[] { 0, 1, 2, 3, 4, 5, 6, 8, 10, 12, 16, 20, 24, 32, 40, 48, 64, 80, 96, 128, 160, 192, 256, 320, 384, 448, 512, 640, 768, 896, 1023 }
        .Select(v => v / 1023.0).ToArray();

    public static double Softplus(double x) => x > 30 ? x : double.LogP1(Math.Exp(x));
    public static double SoftplusInv(double y) { y = Math.Max(y, 1e-7); return y > 30 ? y : Math.Log(double.ExpM1(y)); }
    public static double Sigmoid(double x) => 1 / (1 + Math.Exp(-x));

    /// <summary>Paramètres « dépliés » : courbes aux nœuds, matrice, offset.</summary>
    public sealed class Unpacked
    {
        public readonly double[][] Dv = new double[3][];   // 25 valeurs aux nœuds KD
        public readonly double[][] Rv = new double[3][];   // 31 valeurs aux nœuds KR
        public readonly double[] M = new double[9];
        public readonly double[] O = new double[3];

        /// <summary>Sortie de la base pour un signal contenu z (0..1), et linéaire avant écrêtage.</summary>
        public Vec3 Base(Vec3 z, out Vec3 lin)
        {
            double d0 = Interp(KD, Dv[0], z.X), d1 = Interp(KD, Dv[1], z.Y), d2 = Interp(KD, Dv[2], z.Z);
            lin = new(M[0] * d0 + M[1] * d1 + M[2] * d2 + O[0], M[3] * d0 + M[4] * d1 + M[5] * d2 + O[1], M[6] * d0 + M[7] * d1 + M[8] * d2 + O[2]);
            return new(Interp(KR, Rv[0], Math.Clamp(lin.X, 0, 1)), Interp(KR, Rv[1], Math.Clamp(lin.Y, 0, 1)), Interp(KR, Rv[2], Math.Clamp(lin.Z, 0, 1)));
        }

        public Vec3 Base(Vec3 z) => Base(z, out _);
    }

    static double[] CurveVals(double[] th, int off, int n, double lo, double hi)
    {
        var c = new double[n + 1];
        for (int i = 0; i < n; i++) c[i + 1] = c[i] + Softplus(th[off + i]);
        var v = new double[n + 1];
        double last = c[n];
        for (int i = 0; i <= n; i++) v[i] = lo + (hi - lo) * c[i] / last;
        return v;
    }

    public static Unpacked Unpack(double[] th)
    {
        var u = new Unpacked();
        for (int k = 0; k < 3; k++) u.Dv[k] = CurveVals(th, 24 * k, 24, 0, 1);
        Array.Copy(th, OffM, u.M, 0, 9);
        Array.Copy(th, OffO, u.O, 0, 3);
        for (int k = 0; k < 3; k++)
        {
            double lo = Sigmoid(th[OffRlo + k]) * 0.05, hi = 1 + (Sigmoid(th[OffRhi + k]) - 1) * 0.05;
            u.Rv[k] = CurveVals(th, OffR + 30 * k, 30, lo, hi);
        }
        return u;
    }

    /// <summary>np.interp(x, xp, fp) (xp croissant, bornes tenues).</summary>
    public static double Interp(double[] xp, double[] fp, double x)
    {
        if (x <= xp[0]) return fp[0];
        int n = xp.Length;
        if (x >= xp[n - 1]) return fp[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int m = (lo + hi) >> 1; if (xp[m] <= x) lo = m; else hi = m; }
        double t = (x - xp[lo]) / (xp[hi] - xp[lo]);
        return fp[lo] + (fp[hi] - fp[lo]) * t;
    }

    /// <summary>
    /// Point de départ = base « novideo_srgb » (opt.py th0) : matrice profil⁻¹ · RGB→PCS(cible, Bradford), degamma puissance γ,
    /// regamma = inverse des TRC déduites du A2B1 (rampe de gris 4096 points, comme rl.load_icc).
    /// </summary>
    public static double[] InitNovideo(IccDisplayModel icc, Primaries target, double gamma = 2.4)
    {
        // primaires du profil (noir soustrait), mises à l'échelle pour que R+G+B = D50 (rl.load_icc)
        var black = icc.ToPcs(Vec3.All(0));
        Vec3 P(Vec3 v) { var p = icc.ToPcs(v) - black; return p / p.Y; }
        var mp = Mat3.FromColumns(P(new(1, 0, 0)), P(new(0, 1, 0)), P(new(0, 0, 1)));
        var s = mp.Inverse() * Cie.D50;
        var mprof = mp * Mat3.Diag(s);
        var minv = mprof.Inverse();
        // TRC : rampe de gris → minv · PCS, bornée, dernier point = 1
        const int n = 4096;
        var trc = new double[3][];
        for (int k = 0; k < 3; k++) trc[k] = new double[n];
        for (int i = 0; i < n; i++)
        {
            var v = minv * icc.ToPcs(Vec3.All(i / (double)(n - 1)));
            for (int k = 0; k < 3; k++) trc[k][i] = Math.Clamp(v[k], 0, 1);
        }
        for (int k = 0; k < 3; k++) trc[k][n - 1] = 1;
        var m0 = minv * RgbToPcs(target);
        var th = new double[Count];
        for (int k = 0; k < 3; k++)
            for (int i = 0; i < 24; i++) th[24 * k + i] = SoftplusInv(Math.Pow(KD[i + 1], gamma) - Math.Pow(KD[i], gamma));
        Array.Copy(m0.M, 0, th, OffM, 9);
        var xs = Enumerable.Range(0, n).Select(i => i / (double)(n - 1)).ToArray();
        for (int k = 0; k < 3; k++)
        {
            var mono = new double[n]; double run = double.NegativeInfinity;
            for (int i = 0; i < n; i++) { run = Math.Max(run, trc[k][i]); mono[i] = run; }
            var r0 = KR.Select(y => InterpInverse(mono, xs, y)).ToArray();
            double span = r0[^1] - r0[0] + 1e-9;
            for (int i = 0; i < 30; i++) th[OffR + 30 * k + i] = SoftplusInv((r0[i + 1] - r0[i]) / span);
            th[OffRlo + k] = -6; th[OffRhi + k] = 6;
        }
        return th;
    }

    /// <summary>np.interp(y, v, x, left=0, right=1) sur une table monotone (non strictement).</summary>
    static double InterpInverse(double[] v, double[] x, double y)
    {
        if (y < v[0]) return 0;
        if (y > v[^1]) return 1;
        int lo = 0, hi = v.Length - 1;
        while (hi - lo > 1) { int m = (lo + hi) >> 1; if (v[m] <= y) lo = m; else hi = m; }
        if (v[hi] == v[lo]) return x[hi];
        return x[lo] + (x[hi] - x[lo]) * (y - v[lo]) / (v[hi] - v[lo]);
    }

    /// <summary>RGB cible → PCS D50 (adaptation Bradford), comme rl.rgb_to_pcs.</summary>
    public static Mat3 RgbToPcs(Primaries p)
    {
        var wt = p.White.ToXYZ();
        var m = p.RgbToXyz(wt);
        return Cie.Adaptation(wt, Cie.D50) * m;
    }

    /// <summary>
    /// Export en .nvbase (make_nvbase.py) : degamma échantillonnée comme novideo_srgb (les codes 8 bits tombent exactement
    /// sur c/255), regamma = interpolation aux 1024 points.
    /// </summary>
    public static NvBase ToNvBase(double[] th, params string[] comments)
    {
        var u = Unpack(th);
        var deg = new double[3][]; var reg = new double[3][];
        for (int k = 0; k < 3; k++) { deg[k] = new double[NvBase.N]; reg[k] = new double[NvBase.N]; }
        double nextIndex = -1;
        for (int i = 1; i < NvBase.N; i++)
        {
            double index = i / 1023.0;
            int curr = i * 255 % 1023, nxt = (i + 1) * 255 % 1023;
            if (nextIndex != -1) { index = nextIndex; nextIndex = -1; }
            else if (nxt < curr)
            {
                nextIndex = ((i + 1) * 255 / 1023) / 255.0;
                if (nxt != 0) index = nextIndex;
            }
            for (int k = 0; k < 3; k++) deg[k][i] = Interp(KD, u.Dv[k], index);
        }
        for (int i = 0; i < NvBase.N; i++)
            for (int k = 0; k < 3; k++) reg[k][i] = Interp(KR, u.Rv[k], i / 1023.0);
        var m = new double[12];
        for (int r = 0; r < 3; r++) { m[r * 4] = u.M[r * 3]; m[r * 4 + 1] = u.M[r * 3 + 1]; m[r * 4 + 2] = u.M[r * 3 + 2]; m[r * 4 + 3] = u.O[r]; }
        return new NvBase(deg, m, reg, comments);
    }
}
