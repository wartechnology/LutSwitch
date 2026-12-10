using System.Globalization;
using System.Text.Json;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

public sealed record Sample(Vec3 Input, double Weight, string Group, string? Label = null);

/// <summary>Ce qu'on veut reproduire : signal d'entrée → XYZ voulu, et gris → signal écran exact.</summary>
public sealed class FitTarget
{
    public required string Name { get; init; }
    public required IDisplayModel Model { get; init; }
    /// <summary>Exposant de la degamma matérielle (vraie loi de puissance).</summary>
    public required double Gamma { get; init; }
    /// <summary>Pied linéaire optionnel de la degamma (signal où il rejoint la puissance), 0 = puissance pure.</summary>
    public double Toe { get; init; }
    /// <summary>Signal écran voulu pour le gris d'entrée v (v, v, v).</summary>
    public required Func<double, Vec3> GrayDevice { get; init; }
    /// <summary>XYZ voulu pour une entrée (même unité que Model).</summary>
    public required Func<Vec3, Vec3> TargetXyz { get; init; }
    public required Vec3 LabWhite { get; init; }
    public required IReadOnlyList<Sample> Samples { get; init; }
    public Mat3 InitialMatrix { get; init; } = Mat3.Identity;
}

/// <summary>
/// Calibration pour le pipeline matériel NVIDIA :
///   degamma  : v → v^γ (vraie puissance, table 1024 points indexée sur le signal, optimisée 8 bits comme novideo_srgb) ;
///   matrice  : 3x3 RGB→RGB linéaire, normalisée pour ne jamais dépasser 1 ;
///   regamma  : 1024 points indexés sur le linéaire (i/1023), interpolation linéaire → signal écran.
/// <see cref="Apply"/> reproduit ce calcul (degamma exacte aux codes 8 bits, regamma interpolée comme le GPU).
/// </summary>
public sealed class NvCalibration
{
    public required string Name { get; init; }
    public required double Gamma { get; init; }
    /// <summary>0 = degamma en puissance pure. Sinon, en dessous de ce signal la degamma est une droite (v·Toe^(γ-1)).</summary>
    public double Toe { get; init; }
    public required Mat3 Matrix { get; init; }

    public static double Degamma(double v, double gamma, double toe)
    {
        v = Math.Clamp(v, 0, 1);
        return v < toe ? v * Math.Pow(toe, gamma - 1) : Math.Pow(v, gamma);
    }

    public static double DegammaInverse(double y, double gamma, double toe)
    {
        y = Math.Clamp(y, 0, 1);
        double yt = Math.Pow(toe, gamma);
        return y < yt ? y / Math.Pow(toe, gamma - 1) : Math.Pow(y, 1 / gamma);
    }
    public required double[][] Regamma { get; init; }

    public Vec3 Apply(Vec3 input)
    {
        var lin = input.Map(v => Degamma(v, Gamma, Toe));
        var y = Matrix * lin;
        return new(Interp(Regamma[0], y.X), Interp(Regamma[1], y.Y), Interp(Regamma[2], y.Z));
    }

    static double Interp(double[] lut, double x)
    {
        x = Math.Clamp(x, 0, 1) * (lut.Length - 1);
        int i = Math.Min((int)x, lut.Length - 2);
        return lut[i] + (lut[i + 1] - lut[i]) * (x - i);
    }

    /// <summary>
    /// Table degamma telle que novideo_srgb la construit (index 0 = 0 ; « 8-bit color optimization » :
    /// certains points sont décalés pour que chaque code 8 bits tombe exactement sur la courbe).
    /// </summary>
    public float[] DegammaTable()
    {
        var t = new float[NvApi.LutSize];
        double nextIndex = -1;
        for (int i = 1; i < NvApi.LutSize; i++)
        {
            double index = i / 1023d;
            int curr = i * 255 % 1023, next = (i + 1) * 255 % 1023;
            if (nextIndex != -1) { index = nextIndex; nextIndex = -1; }
            else if (next < curr)
            {
                nextIndex = (i + 1) * 255 / 1023 / 255d;
                if (next != 0) index = nextIndex;
            }
            t[i] = (float)(index >= 1 ? 1 : Degamma(index, Gamma, Toe));
        }
        return t;
    }

    public void ApplyTo(uint displayId)
    {
        var deg = DegammaTable();
        var m = new float[9];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) m[r * 3 + c] = (float)Matrix[r, c];
        NvApi.SetCalibration(displayId, new[] { deg, deg, deg }, m,
            Regamma.Select(ch => ch.Select(v => (float)v).ToArray()).ToArray());
    }

    // ── fichier .nvcal.json ──

    sealed class Dto
    {
        public string Format { get; set; } = "LutSwitch NVAPI calibration v1";
        public string Name { get; set; } = "";
        public double Gamma { get; set; }
        public double Toe { get; set; }
        public double[] Matrix { get; set; } = Array.Empty<double>();
        public double[][] Regamma { get; set; } = Array.Empty<double[]>();
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Save(string path)
    {
        var dto = new Dto { Name = Name, Gamma = Gamma, Toe = Toe, Matrix = (double[])Matrix.M.Clone(), Regamma = Regamma };
        File.WriteAllText(path, JsonSerializer.Serialize(dto, Json));
    }

    public static NvCalibration Load(string path)
    {
        var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("fichier vide");
        if (dto.Matrix.Length != 9 || dto.Regamma.Length != 3 || dto.Regamma.Any(r => r.Length != NvApi.LutSize) || dto.Gamma is < 1 or > 4 || dto.Toe is < 0 or > 0.5)
            throw new InvalidDataException($"{Path.GetFileName(path)} : calibration invalide");
        if (dto.Regamma.SelectMany(r => r).Any(v => !double.IsFinite(v) || v < 0 || v > 1) || dto.Matrix.Any(v => !double.IsFinite(v)))
            throw new InvalidDataException($"{Path.GetFileName(path)} : valeurs hors bornes");
        return new NvCalibration { Name = dto.Name, Gamma = dto.Gamma, Toe = dto.Toe, Matrix = Mat3.FromArray(dto.Matrix), Regamma = dto.Regamma };
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Name} (degamma {Gamma:0.0#}{(Toe > 0 ? $" pied {Toe * 255:0}/255" : "")}, matrice {Matrix})");
}

public static class NvFitter
{
    const int GrayTableSize = 4097;

    /// <summary>Construit la calibration pour une matrice donnée : normalisation + regamma déduite des gris (gris exacts aux points de la table).</summary>
    public static NvCalibration Build(string name, double gamma, double toe, Vec3[] grayTable, Mat3 raw)
    {
        // Normalise pour qu'aucune entrée dans [0,1]^3 ne dépasse 1 après la matrice.
        double h = 0;
        for (int r = 0; r < 3; r++)
            h = Math.Max(h, Math.Max(raw[r, 0], 0) + Math.Max(raw[r, 1], 0) + Math.Max(raw[r, 2], 0));
        var R = raw * (1 / Math.Max(h, 1e-9));

        int n = NvApi.LutSize;
        var lut = new double[3][];
        for (int c = 0; c < 3; c++)
        {
            double m = R[c, 0] + R[c, 1] + R[c, 2];
            lut[c] = new double[n];
            for (int i = 0; i < n; i++)
            {
                double y = (double)i / (n - 1); // entrée de la regamma : linéaire
                double val;
                if (m <= 1e-6) val = 0;
                else
                {
                    double s = y / m; // niveau linéaire du gris équivalent
                    double v = NvCalibration.DegammaInverse(Math.Min(s, 1), gamma, toe);
                    val = s <= 1 ? Gray(grayTable, v)[c] : Math.Min(1, grayTable[^1][c] * Math.Pow(s, 1 / gamma));
                }
                lut[c][i] = Math.Clamp(val, 0, 1);
            }
            for (int i = 1; i < n; i++) if (lut[c][i] < lut[c][i - 1]) lut[c][i] = lut[c][i - 1];
        }
        return new NvCalibration { Name = name, Gamma = gamma, Toe = toe, Matrix = R, Regamma = lut };
    }

    static Vec3 Gray(Vec3[] t, double v)
    {
        double x = Math.Clamp(v, 0, 1) * (t.Length - 1);
        int i = Math.Min((int)x, t.Length - 2);
        double f = x - i;
        return t[i] + (t[i + 1] - t[i]) * f;
    }

    public static Vec3[] GrayTable(FitTarget t) =>
        Enumerable.Range(0, GrayTableSize).Select(i => t.GrayDevice((double)i / (GrayTableSize - 1))).ToArray();

    /// <summary>Ajuste la matrice (9 coefficients) par Levenberg-Marquardt sur le ΔE2000 pondéré.</summary>
    public static NvCalibration Fit(FitTarget t, Action<string>? log = null)
    {
        var gray = GrayTable(t);
        var samples = t.Samples;
        var targetLab = samples.Select(s => Cie.Lab(t.TargetXyz(s.Input), t.LabWhite)).ToArray();
        var sw = samples.Select(s => Math.Sqrt(s.Weight)).ToArray();

        double[] Residuals(double[] q)
        {
            var sol = Build(t.Name, t.Gamma, t.Toe, gray, Mat3.FromArray(q));
            var r = new double[samples.Count];
            for (int i = 0; i < r.Length; i++)
            {
                var lab = Cie.Lab(t.Model.ToXyz(sol.Apply(samples[i].Input)), t.LabWhite);
                r[i] = sw[i] * Cie.DeltaE2000(lab, targetLab[i]);
            }
            return r;
        }

        var q = (double[])t.InitialMatrix.M.Clone();
        var res = Residuals(q);
        double cost = SumSq(res);
        log?.Invoke($"  [{t.Name}] coût initial {cost:0.###}");
        double lambda = 1e-2;
        for (int it = 0; it < 60; it++)
        {
            var J = new double[9][];
            for (int k = 0; k < 9; k++)
            {
                var qq = (double[])q.Clone();
                double hstep = 1e-5 * Math.Max(1, Math.Abs(q[k]));
                qq[k] += hstep;
                var r2 = Residuals(qq);
                J[k] = new double[res.Length];
                for (int i = 0; i < res.Length; i++) J[k][i] = (r2[i] - res[i]) / hstep;
            }
            var A = new double[9, 9];
            var g = new double[9];
            for (int a = 0; a < 9; a++)
            {
                for (int b = a; b < 9; b++)
                {
                    double sum = 0;
                    for (int i = 0; i < res.Length; i++) sum += J[a][i] * J[b][i];
                    A[a, b] = A[b, a] = sum;
                }
                double gs = 0;
                for (int i = 0; i < res.Length; i++) gs += J[a][i] * res[i];
                g[a] = gs;
            }

            bool improved = false;
            while (lambda < 1e10)
            {
                var Ad = (double[,])A.Clone();
                for (int d = 0; d < 9; d++) Ad[d, d] += lambda * (A[d, d] + 1e-9);
                var delta = Solve(Ad, g.Select(v => -v).ToArray());
                var q2 = q.Zip(delta, (x, d) => x + d).ToArray();
                var r2 = Residuals(q2);
                double c2 = SumSq(r2);
                if (c2 < cost)
                {
                    double rel = (cost - c2) / cost;
                    q = q2; res = r2; cost = c2; lambda = Math.Max(lambda / 3, 1e-9);
                    improved = rel > 1e-7;
                    break;
                }
                lambda *= 4;
            }
            if (!improved) break;
        }
        log?.Invoke($"  [{t.Name}] coût final {cost:0.###}");
        return Build(t.Name, t.Gamma, t.Toe, gray, Mat3.FromArray(q));
    }

    static double SumSq(double[] r) { double s = 0; foreach (var v in r) s += v * v; return s; }

    static double[] Solve(double[,] A, double[] b)
    {
        int n = b.Length;
        var M = (double[,])A.Clone();
        var x = (double[])b.Clone();
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(M[r, c]) > Math.Abs(M[piv, c])) piv = r;
            if (piv != c)
            {
                for (int k = 0; k < n; k++) (M[c, k], M[piv, k]) = (M[piv, k], M[c, k]);
                (x[c], x[piv]) = (x[piv], x[c]);
            }
            double d = M[c, c];
            if (Math.Abs(d) < 1e-18) continue;
            for (int r = c + 1; r < n; r++)
            {
                double f = M[r, c] / d;
                if (f == 0) continue;
                for (int k = c; k < n; k++) M[r, k] -= f * M[c, k];
                x[r] -= f * x[c];
            }
        }
        for (int r = n - 1; r >= 0; r--)
        {
            double s = x[r];
            for (int k = r + 1; k < n; k++) s -= M[r, k] * x[k];
            x[r] = Math.Abs(M[r, r]) < 1e-18 ? 0 : s / M[r, r];
        }
        return x;
    }
}
