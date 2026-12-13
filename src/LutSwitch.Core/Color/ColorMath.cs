namespace LutSwitch.Core.Color;

public readonly record struct Vec3(double X, double Y, double Z)
{
    public double this[int i] => i switch { 0 => X, 1 => Y, _ => Z };
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public static Vec3 operator *(double k, Vec3 a) => a * k;
    public static Vec3 operator /(Vec3 a, double k) => new(a.X / k, a.Y / k, a.Z / k);
    public Vec3 Map(Func<double, double> f) => new(f(X), f(Y), f(Z));
    public Vec3 Clamp01() => Map(v => Math.Clamp(v, 0, 1));
    public static Vec3 All(double v) => new(v, v, v);
    public double Sum => X + Y + Z;
    public override string ToString() => $"({X:0.#####}, {Y:0.#####}, {Z:0.#####})";
}

/// <summary>Matrice 3x3, stockage ligne par ligne.</summary>
public sealed class Mat3
{
    public readonly double[] M = new double[9];
    public double this[int r, int c] { get => M[r * 3 + c]; set => M[r * 3 + c] = value; }

    public static Mat3 Identity => FromRows(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1));
    public static Mat3 FromRows(Vec3 a, Vec3 b, Vec3 c)
    {
        var m = new Mat3();
        for (int i = 0; i < 3; i++) { m[0, i] = a[i]; m[1, i] = b[i]; m[2, i] = c[i]; }
        return m;
    }
    public static Mat3 FromColumns(Vec3 a, Vec3 b, Vec3 c) => FromRows(a, b, c).Transpose();
    public static Mat3 Diag(Vec3 d) => FromRows(new(d.X, 0, 0), new(0, d.Y, 0), new(0, 0, d.Z));
    public static Mat3 FromArray(double[] v) { var m = new Mat3(); Array.Copy(v, m.M, 9); return m; }

    public Mat3 Clone() => FromArray(M);
    public Vec3 Row(int r) => new(this[r, 0], this[r, 1], this[r, 2]);
    public Vec3 Col(int c) => new(this[0, c], this[1, c], this[2, c]);

    public Mat3 Transpose()
    {
        var t = new Mat3();
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) t[c, r] = this[r, c];
        return t;
    }

    public static Mat3 operator *(Mat3 a, Mat3 b)
    {
        var p = new Mat3();
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                p[r, c] = a[r, 0] * b[0, c] + a[r, 1] * b[1, c] + a[r, 2] * b[2, c];
        return p;
    }

    public static Vec3 operator *(Mat3 a, Vec3 v) => new(
        a[0, 0] * v.X + a[0, 1] * v.Y + a[0, 2] * v.Z,
        a[1, 0] * v.X + a[1, 1] * v.Y + a[1, 2] * v.Z,
        a[2, 0] * v.X + a[2, 1] * v.Y + a[2, 2] * v.Z);

    public static Mat3 operator *(Mat3 a, double k) { var r = a.Clone(); for (int i = 0; i < 9; i++) r.M[i] *= k; return r; }

    public double Det =>
        this[0, 0] * (this[1, 1] * this[2, 2] - this[1, 2] * this[2, 1]) -
        this[0, 1] * (this[1, 0] * this[2, 2] - this[1, 2] * this[2, 0]) +
        this[0, 2] * (this[1, 0] * this[2, 1] - this[1, 1] * this[2, 0]);

    public Mat3 Inverse()
    {
        double d = Det;
        if (Math.Abs(d) < 1e-15) throw new InvalidOperationException("Matrice non inversible");
        var i = new Mat3();
        i[0, 0] = (this[1, 1] * this[2, 2] - this[1, 2] * this[2, 1]) / d;
        i[0, 1] = (this[0, 2] * this[2, 1] - this[0, 1] * this[2, 2]) / d;
        i[0, 2] = (this[0, 1] * this[1, 2] - this[0, 2] * this[1, 1]) / d;
        i[1, 0] = (this[1, 2] * this[2, 0] - this[1, 0] * this[2, 2]) / d;
        i[1, 1] = (this[0, 0] * this[2, 2] - this[0, 2] * this[2, 0]) / d;
        i[1, 2] = (this[0, 2] * this[1, 0] - this[0, 0] * this[1, 2]) / d;
        i[2, 0] = (this[1, 0] * this[2, 1] - this[1, 1] * this[2, 0]) / d;
        i[2, 1] = (this[0, 1] * this[2, 0] - this[0, 0] * this[2, 1]) / d;
        i[2, 2] = (this[0, 0] * this[1, 1] - this[0, 1] * this[1, 0]) / d;
        return i;
    }

    public override string ToString() =>
        string.Join(" | ", Enumerable.Range(0, 3).Select(r => $"{this[r, 0],9:0.00000} {this[r, 1],9:0.00000} {this[r, 2],9:0.00000}"));
}

public readonly record struct Xy(double x, double y)
{
    public Vec3 ToXYZ(double Y = 1) => new(x / y * Y, Y, (1 - x - y) / y * Y);
    public static Xy FromXYZ(Vec3 v) { var s = v.Sum; return s <= 0 ? new(0, 0) : new(v.X / s, v.Y / s); }
}

public sealed record Primaries(Xy Red, Xy Green, Xy Blue, Xy White)
{
    public static readonly Xy D65 = new(0.3127, 0.3290);
    public static Primaries Srgb { get; } = new(new(0.64, 0.33), new(0.30, 0.60), new(0.15, 0.06), D65);
    public static Primaries Rec709 => Srgb;
    public static Primaries P3D65 { get; } = new(new(0.68, 0.32), new(0.265, 0.690), new(0.15, 0.06), D65);
    public static Primaries AdobeRgb { get; } = new(new(0.64, 0.33), new(0.21, 0.71), new(0.15, 0.06), D65);
    public static Primaries Rec2020 { get; } = new(new(0.708, 0.292), new(0.170, 0.797), new(0.131, 0.046), D65);

    /// <summary>Matrice RGB linéaire → XYZ, blanc (1,1,1) → XYZ du blanc avec Y = 1 (méthode Lindbloom, comme MHC2Gen).</summary>
    public Mat3 RgbToXyz() => RgbToXyz(White.ToXYZ());

    /// <summary>Idem mais avec un blanc XYZ arbitraire (chromaticité + luminance).</summary>
    public Mat3 RgbToXyz(Vec3 whiteXyz)
    {
        var p = Mat3.FromColumns(Red.ToXYZ(), Green.ToXYZ(), Blue.ToXYZ());
        var s = p.Inverse() * whiteXyz;
        return p * Mat3.Diag(s);
    }
}

public static class Cie
{
    public static readonly Vec3 D50 = new(0.9642, 1.0, 0.8249);

    static readonly Mat3 BradfordCone = Mat3.FromRows(
        new(0.8951, 0.2664, -0.1614), new(-0.7502, 1.7135, 0.0367), new(0.0389, -0.0685, 1.0296));

    /// <summary>Adaptation chromatique XYZ (blanc source → blanc destination). Cône Bradford par défaut.</summary>
    public static Mat3 Adaptation(Vec3 srcWhite, Vec3 dstWhite, Mat3? cone = null)
    {
        var a = cone ?? BradfordCone;
        var s = a * srcWhite;
        var d = a * dstWhite;
        return a.Inverse() * Mat3.Diag(new(d.X / s.X, d.Y / s.Y, d.Z / s.Z)) * a;
    }

    public static Vec3 Lab(Vec3 xyz, Vec3 white)
    {
        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
        double fx = F(xyz.X / white.X), fy = F(xyz.Y / white.Y), fz = F(xyz.Z / white.Z);
        return new(116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    /// <summary>CIEDE2000 (Sharma 2005).</summary>
    public static double DeltaE2000(Vec3 lab1, Vec3 lab2)
    {
        double L1 = lab1.X, a1 = lab1.Y, b1 = lab1.Z, L2 = lab2.X, a2 = lab2.Y, b2 = lab2.Z;
        double C1 = Math.Sqrt(a1 * a1 + b1 * b1), C2 = Math.Sqrt(a2 * a2 + b2 * b2);
        double Cb = (C1 + C2) / 2, Cb7 = Math.Pow(Cb, 7);
        double G = 0.5 * (1 - Math.Sqrt(Cb7 / (Cb7 + 6103515625.0)));
        double a1p = (1 + G) * a1, a2p = (1 + G) * a2;
        double C1p = Math.Sqrt(a1p * a1p + b1 * b1), C2p = Math.Sqrt(a2p * a2p + b2 * b2);
        double h1p = Hue(b1, a1p), h2p = Hue(b2, a2p);
        double dLp = L2 - L1, dCp = C2p - C1p;
        double dhp = 0;
        if (C1p * C2p != 0)
        {
            dhp = h2p - h1p;
            if (dhp > 180) dhp -= 360; else if (dhp < -180) dhp += 360;
        }
        double dHp = 2 * Math.Sqrt(C1p * C2p) * Math.Sin(Rad(dhp / 2));
        double Lbp = (L1 + L2) / 2, Cbp = (C1p + C2p) / 2;
        double hbp = h1p + h2p;
        if (C1p * C2p != 0)
        {
            if (Math.Abs(h1p - h2p) <= 180) hbp /= 2;
            else hbp = h1p + h2p < 360 ? (hbp + 360) / 2 : (hbp - 360) / 2;
        }
        double T = 1 - 0.17 * Math.Cos(Rad(hbp - 30)) + 0.24 * Math.Cos(Rad(2 * hbp))
                   + 0.32 * Math.Cos(Rad(3 * hbp + 6)) - 0.20 * Math.Cos(Rad(4 * hbp - 63));
        double dTheta = 30 * Math.Exp(-Math.Pow((hbp - 275) / 25, 2));
        double Cbp7 = Math.Pow(Cbp, 7);
        double Rc = 2 * Math.Sqrt(Cbp7 / (Cbp7 + 6103515625.0));
        double Sl = 1 + 0.015 * (Lbp - 50) * (Lbp - 50) / Math.Sqrt(20 + (Lbp - 50) * (Lbp - 50));
        double Sc = 1 + 0.045 * Cbp, Sh = 1 + 0.015 * Cbp * T;
        double Rt = -Math.Sin(Rad(2 * dTheta)) * Rc;
        double tl = dLp / Sl, tc = dCp / Sc, th = dHp / Sh;
        return Math.Sqrt(tl * tl + tc * tc + th * th + Rt * tc * th);

        static double Rad(double d) => d * Math.PI / 180;
        static double Hue(double b, double a)
        {
            if (a == 0 && b == 0) return 0;
            var h = Math.Atan2(b, a) * 180 / Math.PI;
            return h < 0 ? h + 360 : h;
        }
    }
}

/// <summary>Fonctions de transfert (signal encodé ↔ linéaire normalisé).</summary>
public static class Transfer
{
    public static double SrgbDecode(double v) =>
        v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    public static double SrgbEncode(double l) =>
        l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;

    const double M1 = 2610.0 / 16384, M2 = 2523.0 / 4096 * 128, C1 = 3424.0 / 4096, C2 = 2413.0 / 4096 * 32, C3 = 2392.0 / 4096 * 32;

    /// <summary>PQ (ST 2084) : signal → linéaire normalisé (1 = 10000 cd/m²).</summary>
    public static double PqDecode(double e)
    {
        if (e <= 0) return 0;
        var p = Math.Pow(e, 1 / M2);
        return Math.Pow(Math.Max(p - C1, 0) / (C2 - C3 * p), 1 / M1);
    }
    public static double PqEncode(double y)
    {
        if (y <= 0) return 0;
        var p = Math.Pow(y, M1);
        return Math.Pow((C1 + C2 * p) / (1 + C3 * p), M2);
    }
    public static double PqToNits(double e) => PqDecode(e) * 10000;
    public static double NitsToPq(double n) => PqEncode(n / 10000);
}
