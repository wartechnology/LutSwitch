using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

/// <summary>
/// Résidu = LUT ∘ base⁻¹ (<c>resid.py</c>), calculé directement sur les tables d'un .nvbase :
/// pour chaque nœud de la LUT (sortie voulue L), signal linéaire requis u = regamma⁻¹(L) ; entrée de matrice dp ∈ [0,1]³
/// par gradient projeté (canaux saturés à 0 ou 1 en sortie : seule la bonne demi-droite est contrainte) ;
/// contenu z = degamma⁻¹(dp) sur la courbe vue par les codes 8 bits. Base(z) ≈ L : sur le bureau, base + résidu = LUT.
/// </summary>
public static class Residual
{
    public static CubeLut Compute(NvBase b, CubeLut lut, int iterations = 400)
    {
        var mm = new Mat3();
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) mm[r, c] = b.Matrix[r * 4 + c];
        var o = new Vec3(b.Matrix[3], b.Matrix[7], b.Matrix[11]);
        double lr = 0.5 / SpectralNormSq(mm);
        var mi = mm.Inverse();
        var mt = mm.Transpose();
        // degamma vue par le contenu 8 bits : valeurs aux codes c (indice c*4 + c/64), abscisses c/255
        var dx = Enumerable.Range(0, 256).Select(c => c / 255.0).ToArray();
        var dy = new double[3][];
        for (int k = 0; k < 3; k++) dy[k] = Monotone(Enumerable.Range(0, 256).Select(c => b.Degamma[k][NvBase.Index8(c)]).ToArray());
        var rx = Enumerable.Range(0, NvBase.N).Select(i => i / 1023.0).ToArray();
        var ry = b.Regamma.Select(Monotone).ToArray();
        double[] lo = ry.Select(t => t[0]).ToArray(), hi = ry.Select(t => t[^1]).ToArray();

        return CubeLut.FromFunction(lut.Size, z =>
        {
            int n1 = lut.Size - 1;
            var L = lut.Node((int)Math.Round(z.X * n1), (int)Math.Round(z.Y * n1), (int)Math.Round(z.Z * n1));
            var u = new Vec3(Inverse(ry[0], rx, L.X), Inverse(ry[1], rx, L.Y), Inverse(ry[2], rx, L.Z));
            bool z0 = L.X <= lo[0] + 1e-7, z1 = L.Y <= lo[1] + 1e-7, z2 = L.Z <= lo[2] + 1e-7;
            bool o0 = L.X >= hi[0] - 1e-7, o1 = L.Y >= hi[1] - 1e-7, o2 = L.Z >= hi[2] - 1e-7;
            var dp = (mi * (u - o)).Clamp01();
            for (int it = 0; it < iterations; it++)
            {
                var lin = mm * dp + o;
                var e = lin - u;
                double E(int k, double ek, double lk, bool zero, bool one) => zero ? Math.Max(lk, 0) : one ? Math.Min(lk - 1, 0) : ek;
                e = new Vec3(E(0, e.X, lin.X, z0, o0), E(1, e.Y, lin.Y, z1, o1), E(2, e.Z, lin.Z, z2, o2));
                dp = (dp - mt * e * (2 * lr)).Clamp01();
            }
            return new Vec3(Inverse(dy[0], dx, dp.X), Inverse(dy[1], dx, dp.Y), Inverse(dy[2], dx, dp.Z));
        }, "LutSwitch résidu");
    }

    static double[] Monotone(double[] t)
    {
        var r = new double[t.Length]; double run = double.NegativeInfinity;
        for (int i = 0; i < t.Length; i++) { run = Math.Max(run, t[i]); r[i] = run; }
        return r;
    }

    /// <summary>np.interp(y, v, x) sur table monotone (paliers : premier point atteint).</summary>
    static double Inverse(double[] v, double[] x, double y)
    {
        if (y <= v[0]) return x[0];
        if (y >= v[^1]) return x[^1];
        int lo = 0, hi = v.Length - 1;
        while (hi - lo > 1) { int m = (lo + hi) >> 1; if (v[m] < y) lo = m; else hi = m; }
        double den = v[hi] - v[lo];
        return den <= 0 ? x[hi] : x[lo] + (x[hi] - x[lo]) * (y - v[lo]) / den;
    }

    static double SpectralNormSq(Mat3 m)
    {
        var a = m.Transpose() * m;
        var v = new Vec3(1, 0.7, 0.4);
        for (int i = 0; i < 100; i++) { v = a * v; v /= Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z); }
        var av = a * v;
        return v.X * av.X + v.Y * av.Y + v.Z * av.Z;
    }
}

/// <summary>Résultat de la simulation matérielle (simhw.py) : ΔE2000 contre la LUT, en jeu (base seule) et sur le bureau (base + résidu).</summary>
public sealed record HwSimResult(Stats Game, Stats GameGrays, Stats Desktop, double GameP95, double DesktopP95, double DesktopP99, Stats? PrimSec = null, Stats? LowChroma = null);

/// <summary>
/// Portage de <c>simhw.py</c> : codes 8 bits aléatoires + 256 gris ; cible = modèle(LUT tétraédrique(z)) ;
/// jeu = modèle(base(code)) ; bureau = résidu (tétraédrique) → sortie DWM 8 bits tramée (mélange optique des 8 codes voisins
/// pondérés) → base → modèle. ΔE2000 dans le PCS du profil (Lab au blanc du modèle).
/// </summary>
public static class HwSim
{
    public static HwSimResult Run(IDisplayModel pcsModel, NvBase b, CubeLut lut, CubeLut? residual, int samples = 60000, int seed = 1)
    {
        var w = pcsModel.ToXyz(Vec3.All(1));
        Vec3 Lab(Vec3 xyz) => Cie.Lab(xyz, w);
        var rng = new Random(seed);
        var codes = new List<(int R, int G, int B)>(samples + 256);
        for (int i = 0; i < samples; i++) codes.Add((rng.Next(256), rng.Next(256), rng.Next(256)));
        for (int c = 0; c < 256; c++) codes.Add((c, c, c));
        int n = codes.Count;
        var dg = new double[n]; var dd = new double[n];
        Parallel.For(0, n, i =>
        {
            var (r, g, bb) = codes[i];
            var z = new Vec3(r, g, bb) / 255.0;
            var t = Lab(pcsModel.ToXyz(lut.SampleTetra(z)));
            dg[i] = Cie.DeltaE2000(t, Lab(pcsModel.ToXyz(b.Simulate8(r, g, bb))));
            if (residual != null)
            {
                var rz = residual.SampleTetra(z) * 255;
                int lr = (int)Math.Floor(rz.X), lg = (int)Math.Floor(rz.Y), lb = (int)Math.Floor(rz.Z);
                double fr = rz.X - lr, fg = rz.Y - lg, fb = rz.Z - lb;
                lr = Math.Clamp(lr, 0, 255); lg = Math.Clamp(lg, 0, 255); lb = Math.Clamp(lb, 0, 255);
                var xd = new Vec3(0, 0, 0);
                for (int m = 0; m < 8; m++)
                {
                    bool br = (m & 1) != 0, bg = (m & 2) != 0, bbb = (m & 4) != 0;
                    double wgt = (br ? fr : 1 - fr) * (bg ? fg : 1 - fg) * (bbb ? fb : 1 - fb);
                    if (wgt == 0) continue;
                    xd += pcsModel.ToXyz(b.Simulate8(br ? Math.Min(lr + 1, 255) : lr, bg ? Math.Min(lg + 1, 255) : lg, bbb ? Math.Min(lb + 1, 255) : lb)) * wgt;
                }
                dd[i] = Cie.DeltaE2000(t, Lab(xd));
            }
        });
        double P(double[] a, double q) { var s = a.OrderBy(v => v).ToArray(); return s[(int)Math.Min(s.Length - 1, Math.Round(q * (s.Length - 1)))]; }
        return new HwSimResult(Stats.Of(dg), Stats.Of(dg.Skip(samples)), residual != null ? Stats.Of(dd) : new Stats(double.NaN, double.NaN, 0),
            P(dg, 0.95), residual != null ? P(dd, 0.95) : double.NaN, residual != null ? P(dd, 0.99) : double.NaN);
    }

    /// <summary>check_base.py : gris 21 pas et primaires/secondaires 100/75/50 % en jeu (base seule) contre la LUT.</summary>
    public static (Stats Grays, Stats PrimSec) GameChecks(IDisplayModel pcsModel, NvBase b, CubeLut lut)
    {
        var w = pcsModel.ToXyz(Vec3.All(1));
        double De(Vec3 z) => Cie.DeltaE2000(Cie.Lab(pcsModel.ToXyz(lut.SampleTetra(z)), w), Cie.Lab(pcsModel.ToXyz(b.Simulate(z)), w));
        var grays = Enumerable.Range(0, 21).Select(i => De(Vec3.All(i / 20.0)));
        var cols = new[] { new Vec3(1, 0, 0), new(0, 1, 0), new(0, 0, 1), new(0, 1, 1), new(1, 0, 1), new(1, 1, 0) };
        var ps = new[] { 1.0, 0.75, 0.5 }.SelectMany(l => cols.Select(c => De(c * l)));
        return (Stats.Of(grays), Stats.Of(ps));
    }
}
