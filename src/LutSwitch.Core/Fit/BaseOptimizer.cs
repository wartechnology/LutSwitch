using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;

namespace LutSwitch.Core.Fit;

/// <summary>Réglages de l'optimiseur (valeurs de opt.py / t_gray.py / LISEZMOI).</summary>
public sealed record BaseOptimizerOptions
{
    /// <summary>Pas de sous-échantillonnage de la grille de la LUT (4 → 17³ points sur une 65³, comme STEP=4).</summary>
    public int GridStep { get; init; } = 4;
    /// <summary>Poids du terme gris (WG ; la recette du LISEZMOI utilise 1, opt.py 3 par défaut).</summary>
    public double GrayWeight { get; init; } = 1;
    /// <summary>Poids du terme « pire cas » (racine de la moyenne des carrés).</summary>
    public double WorstWeight { get; init; } = 0.5;
    /// <summary>Pénalité d'atteignabilité (λ) : 0 en 1re phase, 30000 en 2e phase (base + résidu doit pouvoir reproduire la LUT).</summary>
    public double Reach { get; init; }
    /// <summary>Pas de sous-échantillonnage des nœuds pour la pénalité d'atteignabilité.</summary>
    public int ReachStep { get; init; } = 2;
    public int Iterations { get; init; } = 300;
    /// <summary>Offset de la matrice figé à 0 (FREEZE_O).</summary>
    public bool FreezeOffset { get; init; } = true;
    /// <summary>Mise à l'échelle des paramètres (t_gray.py) : matrice 0,01, offset 0,0005, le reste 1.</summary>
    public double MatrixScale { get; init; } = 0.01;
    public double OffsetScale { get; init; } = 0.0005;
    public int Memory { get; init; } = 30;
}

/// <summary>
/// Optimiseur de la base GPU contre une LUT 3D de référence — portage C# de <c>opt.py</c> + <c>t_gray.py</c> :
/// perte = moyenne pondérée des ΔE94 (poids 1 + 4·e^(−C*/8) : les couleurs peu saturées comptent plus)
/// + w·√(moyenne pondérée des ΔE94²) + WG·(ΔE94 moyen des gris + 0,3·max lissé) + λ·pénalité d'atteignabilité.
/// Tout est évalué dans le PCS du profil (comme jF), Lab rapporté au blanc du modèle.
/// Gradient par différences finies (parallèle), minimisation L-BFGS sur les paramètres mis à l'échelle.
/// </summary>
public sealed class BaseOptimizer
{
    readonly IDisplayModel _m;
    readonly Vec3 _w;
    readonly Vec3[] _x, _tLab, _gz, _gLab, _reachL;
    readonly double[] _wn;
    readonly BaseOptimizerOptions _o;
    readonly Action<string> _log;

    public BaseOptimizer(IDisplayModel pcsModel, CubeLut reference, BaseOptimizerOptions? o = null, Action<string>? log = null)
    {
        _m = pcsModel; _o = o ?? new BaseOptimizerOptions(); _log = log ?? (_ => { });
        _w = _m.ToXyz(Vec3.All(1));
        int n = reference.Size, s = Math.Max(1, _o.GridStep);
        var xs = new List<Vec3>(); var tl = new List<Vec3>();
        for (int b = 0; b < n; b += s) for (int g = 0; g < n; g += s) for (int r = 0; r < n; r += s)
        {
            xs.Add(new Vec3(r, g, b) / (n - 1.0));
            tl.Add(Lab(reference.Node(r, g, b)));
        }
        _x = xs.ToArray(); _tLab = tl.ToArray();
        _wn = _tLab.Select(l => 1 + 4 * Math.Exp(-Math.Sqrt(l.Y * l.Y + l.Z * l.Z) / 8)).ToArray();
        double mean = _wn.Average();
        for (int i = 0; i < _wn.Length; i++) _wn[i] /= mean;
        _gz = Enumerable.Range(0, 128).Select(i => Vec3.All(i / 127.0)).ToArray();
        _gLab = _gz.Select(z => Lab(reference.SampleTetra(z))).ToArray();
        int rs = Math.Max(1, _o.ReachStep);
        var rl = new List<Vec3>();
        for (int b = 0; b < n; b += rs) for (int g = 0; g < n; g += rs) for (int r = 0; r < n; r += rs) rl.Add(reference.Node(r, g, b));
        _reachL = rl.ToArray();
    }

    public int Points => _x.Length;

    Vec3 Lab(Vec3 deviceRgb) => LabOf(_m.ToXyz(deviceRgb));

    Vec3 LabOf(Vec3 xyz)
    {
        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(Math.Max(t, 1e-12)) : (24389.0 / 27 * t + 16) / 116;
        double fx = F(xyz.X / _w.X), fy = F(xyz.Y / _w.Y), fz = F(xyz.Z / _w.Z);
        return new(116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    /// <summary>ΔE94 « lissé » de opt.py (cible T, prédiction P).</summary>
    public static double De94(Vec3 t, Vec3 p)
    {
        double c1 = Math.Sqrt(t.Y * t.Y + t.Z * t.Z), c2 = Math.Sqrt(p.Y * p.Y + p.Z * p.Z + 1e-6);
        double sc = 1 + 0.045 * c1, sh = 1 + 0.015 * c1;
        double dL = p.X - t.X, da = p.Y - t.Y, db = p.Z - t.Z, dC = c2 - c1;
        double e2 = dL * dL + dC * dC / (sc * sc) + Math.Max(da * da + db * db - dC * dC, 0) / (sh * sh);
        return Math.Sqrt(e2 + 1e-8);
    }

    /// <summary>Valeur de la perte pour des paramètres θ.</summary>
    public double Loss(double[] th, bool parallel = false)
    {
        var u = BaseParams.Unpack(th);
        int n = _x.Length;
        var d = new double[n];
        if (parallel) Parallel.For(0, n, i => d[i] = De94(_tLab[i], Lab(u.Base(_x[i]))));
        else for (int i = 0; i < n; i++) d[i] = De94(_tLab[i], Lab(u.Base(_x[i])));
        double s1 = 0, s2 = 0;
        for (int i = 0; i < n; i++) { s1 += _wn[i] * d[i]; s2 += _wn[i] * d[i] * d[i]; }
        double loss = s1 / n + _o.WorstWeight * Math.Sqrt(s2 / n);
        // gris
        var dg = new double[_gz.Length];
        for (int i = 0; i < dg.Length; i++) dg[i] = De94(_gLab[i], Lab(u.Base(_gz[i])));
        double mg = dg.Average();
        double mx = dg.Max(), se = 0;
        foreach (var v in dg) se += Math.Exp(8 * (v - mx));
        double smax = mx + Math.Log(se / dg.Length) / 8;
        loss += _o.GrayWeight * (mg + 0.3 * smax);
        if (_o.Reach > 0) loss += _o.Reach * ReachPenalty(u, parallel);
        return loss;
    }

    /// <summary>
    /// Pénalité d'atteignabilité (opt.py reach) : pour chaque sortie de la LUT, signal linéaire requis (regamma⁻¹) puis
    /// entrée de matrice requise (M⁻¹) ; on pénalise ce qui sort de [0, 1] et ce qui est sous le minimum de la regamma.
    /// </summary>
    public double ReachPenalty(BaseParams.Unpacked u, bool parallel = false)
    {
        var mi = Mat3.FromArray(u.M).Inverse();
        var o = new Vec3(u.O[0], u.O[1], u.O[2]);
        double Pen(Vec3 l)
        {
            var v = new Vec3(BaseParams.Interp(u.Rv[0], BaseParams.KR, l.X), BaseParams.Interp(u.Rv[1], BaseParams.KR, l.Y), BaseParams.Interp(u.Rv[2], BaseParams.KR, l.Z));
            var d = mi * (v - o);
            double s = 0;
            for (int k = 0; k < 3; k++)
            {
                double a = Math.Max(-d[k], 0), b = Math.Max(d[k] - 1, 0), c = Math.Max(u.Rv[k][0] - l[k], 0);
                s += a * a + b * b + c * c;
            }
            return s;
        }
        double sum = 0;
        if (parallel)
        {
            var part = new double[_reachL.Length];
            Parallel.For(0, _reachL.Length, i => part[i] = Pen(_reachL[i]));
            sum = part.Sum();
        }
        else foreach (var l in _reachL) sum += Pen(l);
        return sum / (3.0 * _reachL.Length) * 1e4;
    }

    double[] Scale()
    {
        var s = Enumerable.Repeat(1.0, BaseParams.Count).ToArray();
        for (int i = 0; i < 9; i++) s[BaseParams.OffM + i] = _o.MatrixScale;
        for (int i = 0; i < 3; i++) s[BaseParams.OffO + i] = _o.FreezeOffset ? 0 : _o.OffsetScale;
        return s;
    }

    /// <summary>Minimise la perte à partir de θ₀ ; renvoie θ optimisé.</summary>
    public double[] Optimize(double[] th0, CancellationToken ct = default)
    {
        var th = (double[])th0.Clone();
        if (_o.FreezeOffset) for (int i = 0; i < 3; i++) th[BaseParams.OffO + i] = 0;
        var s = Scale();
        double[] X(double[] y) { var t = new double[y.Length]; for (int i = 0; i < y.Length; i++) t[i] = th[i] + s[i] * y[i]; return t; }
        double F(double[] y) => Loss(X(y), parallel: true);
        double[] G(double[] y, double fy)
        {
            var g = new double[y.Length];
            const double h = 1e-6;
            Parallel.For(0, y.Length, i =>
            {
                if (s[i] == 0) return;
                var yp = (double[])y.Clone(); yp[i] += h;
                g[i] = (Loss(X(yp)) - fy) / h;
            });
            return g;
        }
        var lb = new Lbfgs(_o.Memory) { MaxIterations = _o.Iterations, Log = _log };
        var yBest = lb.Minimize(F, G, new double[th.Length], ct);
        return X(yBest);
    }
}

/// <summary>L-BFGS (récursion à deux boucles, recherche linéaire Armijo + Wolfe faible), sans bornes.</summary>
public sealed class Lbfgs
{
    readonly int _m;
    public int MaxIterations { get; init; } = 300;
    public double FTol { get; init; } = 2.2e-9;     // comme scipy L-BFGS-B (factr 1e7)
    public double GTol { get; init; } = 1e-5;
    public Action<string>? Log { get; init; }
    public int Iterations { get; private set; }
    public double Value { get; private set; }

    public Lbfgs(int memory = 10) => _m = memory;

    public double[] Minimize(Func<double[], double> f, Func<double[], double, double[]> grad, double[] x0, CancellationToken ct = default)
    {
        int n = x0.Length;
        var x = (double[])x0.Clone();
        double fx = f(x);
        var g = grad(x, fx);
        var S = new List<double[]>(); var Y = new List<double[]>(); var rho = new List<double>();
        for (Iterations = 0; Iterations < MaxIterations; Iterations++)
        {
            ct.ThrowIfCancellationRequested();
            if (g.Max(Math.Abs) < GTol) break;
            // direction
            var q = (double[])g.Clone();
            var alpha = new double[S.Count];
            for (int i = S.Count - 1; i >= 0; i--) { alpha[i] = rho[i] * Dot(S[i], q); Axpy(-alpha[i], Y[i], q); }
            double gamma = S.Count > 0 ? Dot(S[^1], Y[^1]) / Dot(Y[^1], Y[^1]) : 1 / Math.Max(Norm(g), 1e-12);
            for (int i = 0; i < n; i++) q[i] *= gamma;
            for (int i = 0; i < S.Count; i++) { double b = rho[i] * Dot(Y[i], q); Axpy(alpha[i] - b, S[i], q); }
            var d = q.Select(v => -v).ToArray();
            double gd = Dot(g, d);
            if (gd >= 0) { S.Clear(); Y.Clear(); rho.Clear(); d = g.Select(v => -v / Math.Max(Norm(g), 1e-12)).ToArray(); gd = Dot(g, d); }
            // recherche linéaire
            double t = 1, fNew = double.NaN; double[] xNew = x, gNew = g;
            for (int ls = 0; ls < 30; ls++)
            {
                xNew = new double[n];
                for (int i = 0; i < n; i++) xNew[i] = x[i] + t * d[i];
                fNew = f(xNew);
                if (double.IsFinite(fNew) && fNew <= fx + 1e-4 * t * gd)
                {
                    gNew = grad(xNew, fNew);
                    if (Dot(gNew, d) >= 0.9 * gd || ls >= 10) break;
                    t *= 2.1;   // pas trop court : on allonge (Wolfe)
                    continue;
                }
                t *= 0.5;
                if (ls == 29) { gNew = g; xNew = x; fNew = fx; }
            }
            if (ReferenceEquals(xNew, x)) break;
            var s = new double[n]; var y = new double[n];
            for (int i = 0; i < n; i++) { s[i] = xNew[i] - x[i]; y[i] = gNew[i] - g[i]; }
            double sy = Dot(s, y);
            if (sy > 1e-12)
            {
                S.Add(s); Y.Add(y); rho.Add(1 / sy);
                if (S.Count > _m) { S.RemoveAt(0); Y.RemoveAt(0); rho.RemoveAt(0); }
            }
            double rel = (fx - fNew) / Math.Max(Math.Max(Math.Abs(fx), Math.Abs(fNew)), 1);
            x = xNew; g = gNew; fx = fNew;
            if (Iterations % 10 == 0) Log?.Invoke($"  L-BFGS {Iterations} : perte {fx:0.00000}");
            if (rel >= 0 && rel <= FTol) break;
        }
        Value = fx;
        return x;
    }

    static double Dot(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }
    static double Norm(double[] a) => Math.Sqrt(Dot(a, a));
    static void Axpy(double a, double[] x, double[] y) { for (int i = 0; i < y.Length; i++) y[i] += a * x[i]; }
}
