namespace LutSwitch.Core.Fit;

/// <summary>
/// Interpolation cubique monotone (Fritsch–Carlson), identique à <c>scipy.interpolate.PchipInterpolator</c>
/// (dérivées intérieures par moyenne harmonique pondérée, bords à 3 points bornés, extrapolation par le polynôme du bord).
/// </summary>
public sealed class Pchip
{
    readonly double[] _x, _y, _d;

    public Pchip(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        if (x.Count != y.Count || x.Count < 2) throw new ArgumentException("au moins 2 points de même taille");
        _x = x.ToArray(); _y = y.ToArray();
        for (int i = 1; i < _x.Length; i++) if (!(_x[i] > _x[i - 1])) throw new ArgumentException("abscisses strictement croissantes requises");
        _d = Derivatives(_x, _y);
    }

    static double[] Derivatives(double[] x, double[] y)
    {
        int n = x.Length;
        var h = new double[n - 1]; var m = new double[n - 1];
        for (int i = 0; i < n - 1; i++) { h[i] = x[i + 1] - x[i]; m[i] = (y[i + 1] - y[i]) / h[i]; }
        var d = new double[n];
        if (n == 2) { d[0] = d[1] = m[0]; return d; }
        for (int k = 1; k < n - 1; k++)
        {
            if (Math.Sign(m[k - 1]) != Math.Sign(m[k]) || m[k - 1] == 0 || m[k] == 0) { d[k] = 0; continue; }
            double w1 = 2 * h[k] + h[k - 1], w2 = h[k] + 2 * h[k - 1];
            d[k] = (w1 + w2) / (w1 / m[k - 1] + w2 / m[k]);
        }
        d[0] = Edge(h[0], h[1], m[0], m[1]);
        d[n - 1] = Edge(h[n - 2], h[n - 3], m[n - 2], m[n - 3]);
        return d;
    }

    static double Edge(double h0, double h1, double m0, double m1)
    {
        double d = ((2 * h0 + h1) * m0 - h0 * m1) / (h0 + h1);
        if (Math.Sign(d) != Math.Sign(m0)) return 0;
        if (Math.Sign(m0) != Math.Sign(m1) && Math.Abs(d) > Math.Abs(3 * m0)) return 3 * m0;
        return d;
    }

    public double this[double v] => Eval(v);

    public double Eval(double v)
    {
        int n = _x.Length;
        int i = Array.BinarySearch(_x, v);
        if (i < 0) i = ~i - 1;
        i = Math.Clamp(i, 0, n - 2);
        double h = _x[i + 1] - _x[i], t = (v - _x[i]) / h;
        double t2 = t * t, t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * _y[i] + (t3 - 2 * t2 + t) * h * _d[i] + (-2 * t3 + 3 * t2) * _y[i + 1] + (t3 - t2) * h * _d[i + 1];
    }
}
