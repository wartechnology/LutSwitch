using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;

namespace LutSwitch.Core.Fit;

/// <summary>
/// Reprend les gris d'une autre correction dans une LUT 3D, couleurs conservées : une courbe 1D par canal est appliquée
/// à la sortie de la LUT (comme une calibration vcgt sous un profil, à la DisplayCAL), choisie pour que chaque gris de la LUT
/// envoie à l'écran exactement le signal qu'envoie la référence (autre LUT .cube ou base GPU .nvbase).
/// </summary>
public static class GrayAnchor
{
    /// <param name="referenceGray">Signal envoyé à l'écran par la référence pour le gris de niveau g (0..1).</param>
    public static CubeLut Apply(CubeLut lut, Func<double, Vec3> referenceGray, int samples = 1024, string title = "LutSwitch gris repris")
    {
        var curves = new Func<double, double>[3];
        for (int k = 0; k < 3; k++) curves[k] = Curve(lut, referenceGray, k, samples);
        return CubeLut.FromFunction(lut.Size, rgb =>
        {
            var o = lut.SampleTetra(rgb);
            return new Vec3(curves[0](o.X), curves[1](o.Y), curves[2](o.Z)).Map(v => Math.Clamp(v, 0, 1));
        }, title);
    }

    /// <summary>Courbe sortie LUT → sortie voulue pour un canal, monotone, prolongée linéairement vers (0,0) et (1,1).</summary>
    static Func<double, double> Curve(CubeLut lut, Func<double, Vec3> reference, int k, int samples)
    {
        var xs = new List<double> { 0 }; var ys = new List<double> { 0 };
        double runY = 0;
        for (int i = 1; i < samples; i++)
        {
            double g = i / (double)(samples - 1);
            double x = lut.SampleTetra(Vec3.All(g))[k];
            double y = Math.Max(runY, reference(g)[k]);
            if (x - xs[^1] <= 1e-6) continue;          // sortie de la LUT plate : point ignoré (abscisses strictement croissantes)
            xs.Add(x); ys.Add(y); runY = y;
        }
        if (xs.Count < 3) return v => v;               // LUT dégénérée sur ce canal : rien à reprendre
        var f = new Pchip(xs, ys);
        double xl = xs[^1], yl = ys[^1];
        return v =>
        {
            if (v <= xl) return f.Eval(v);
            return xl >= 1 ? yl : yl + (v - xl) * (1 - yl) / (1 - xl);   // au-delà du blanc de la LUT (couleurs saturées)
        };
    }

    /// <summary>Gris d'un fichier de référence : .cube (LUT DwmLut/DisplayCAL) ou .nvbase (base GPU).</summary>
    public static Func<double, Vec3> Reference(string path)
    {
        if (path.EndsWith(".nvbase", StringComparison.OrdinalIgnoreCase))
        {
            var b = Nvidia.NvBase.Load(path);
            return g => b.Simulate(Vec3.All(g));
        }
        var c = CubeLut.Load(path);
        return g => c.SampleTetra(Vec3.All(g));
    }
}
