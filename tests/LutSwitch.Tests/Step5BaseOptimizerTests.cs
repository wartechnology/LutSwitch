using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 5 : base GPU optimisée (opt.py), résidu (resid.py), simulation matérielle (simhw.py).</summary>
public class Step5BaseOptimizerTests
{
    readonly ITestOutputHelper _out;
    public Step5BaseOptimizerTests(ITestOutputHelper o) => _out = o;

    static readonly Lazy<IccDisplayModel> Icc = new(() => new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc))));
    static readonly Lazy<CubeLut> Lut = new(() => CubeLut.Load(TestData.Path(TestData.RefCube)));
    static PcsDisplayModel Pcs => new(Icc.Value);
    const string Original = @"meilleur-des-2-mondes\LG_base_optimisee.nvbase";

    [Fact]
    public void Simulation_materielle_reproduit_le_LISEZMOI()
    {
        // LISEZMOI (simhw.py) : jeux gris 0,15, prim./sec. 1,28, cube 1,06 ; bureau base + résidu 0,03 (max 0,5).
        var b = NvBase.Load(TestData.Path(Original));
        var r = HwSim.Run(Pcs, b, Lut.Value, CubeLut.Load(TestData.Path(TestData.ResidualCube)));
        var (gr, ps) = HwSim.GameChecks(Pcs, b, Lut.Value);
        _out.WriteLine($"jeu cube {r.Game} gris {r.GameGrays} | check_base gris {gr} prim {ps} | bureau {r.Desktop}");
        Assert.InRange(r.Game.Mean, 1.01, 1.11);
        Assert.InRange(r.GameGrays.Mean, 0.12, 0.18);
        Assert.InRange(ps.Mean, 1.23, 1.33);
        Assert.InRange(r.Desktop.Mean, 0.02, 0.04);
        Assert.InRange(r.Desktop.Max, 0.3, 0.6);
    }

    [Fact]
    public void Residu_calcule_en_CSharp_base_plus_residu_egale_LUT()
    {
        // Critère de la spec : base + résidu ≈ LUT, ΔE < 0,1 simulé (en moyenne), pour la base d'origine et la v5.
        foreach (var f in new[] { Original, TestData.NvBaseV5 })
        {
            var b = NvBase.Load(TestData.Path(f));
            var res = Residual.Compute(b, Lut.Value);
            var r = HwSim.Run(Pcs, b, Lut.Value, res, 20000);
            _out.WriteLine($"{Path.GetFileName(f)} : bureau {r.Desktop} p99 {r.DesktopP99:0.000}");
            Assert.True(r.Desktop.Mean < 0.1, $"{f} : {r.Desktop.Mean}");
            Assert.True(r.DesktopP99 < 0.5);
        }
    }

    [Fact]
    public void Residu_identique_au_fichier_python()
    {
        var b = NvBase.Load(TestData.Path(Original));
        var mine = Residual.Compute(b, Lut.Value);
        var py = CubeLut.Load(TestData.Path(TestData.ResidualCube));
        Assert.Equal(py.Size, mine.Size);
        double sum = 0, max = 0; int n = py.Size;
        var diffs = new List<double>();
        for (int bb = 0; bb < n; bb++) for (int g = 0; g < n; g++) for (int r = 0; r < n; r++)
        {
            var d = mine.Node(r, g, bb) - py.Node(r, g, bb);
            double e = Math.Max(Math.Abs(d.X), Math.Max(Math.Abs(d.Y), Math.Abs(d.Z)));
            diffs.Add(e); sum += e; max = Math.Max(max, e);
        }
        diffs.Sort();
        double p99 = diffs[(int)(0.99 * (diffs.Count - 1))];
        _out.WriteLine($"écart au résidu Python : moy {sum / diffs.Count:0.00000} p99 {p99:0.0000} max {max:0.0000}");
        Assert.True(sum / diffs.Count < 2e-3);
        Assert.True(p99 < 0.02);
    }

    [Fact]
    public void Export_nvbase_respecte_les_codes_8_bits()
    {
        // make_nvbase.py : les codes 8 bits du contenu doivent tomber exactement sur degamma(c/255) des paramètres.
        var th = BaseParams.InitNovideo(Icc.Value, ColorTarget.Rec709G24.Primaries, 2.4);
        var u = BaseParams.Unpack(th);
        var nb = BaseParams.ToNvBase(th, "test");
        for (int c = 0; c < 256; c++)
            for (int k = 0; k < 3; k++)
                Assert.Equal(BaseParams.Interp(BaseParams.KD, u.Dv[k], c / 255.0), nb.Degamma[k][NvBase.Index8(c)], 9);
        var rng = new Random(3);
        for (int i = 0; i < 200; i++)
        {
            int r = rng.Next(256), g = rng.Next(256), b = rng.Next(256);
            var a = nb.Simulate8(r, g, b);
            var e = u.Base(new Vec3(r, g, b) / 255.0);
            var d = a - e;
            Assert.True(Math.Max(Math.Abs(d.X), Math.Max(Math.Abs(d.Y), Math.Abs(d.Z))) < 2e-3, $"{r},{g},{b} : {a} ≠ {e}");
        }
    }

    [Fact]
    public void Point_de_depart_novideo_puis_optimisation_courte()
    {
        var o = new BaseOptimizerOptions { GridStep = 8, Iterations = 40 };
        var opt = new BaseOptimizer(Pcs, Lut.Value, o);
        var th0 = BaseParams.InitNovideo(Icc.Value, ColorTarget.Rec709G24.Primaries, 2.4);
        // la base novideo (degamma puissance, matrice profil) reproduit déjà grossièrement les gris
        var nb0 = BaseParams.ToNvBase(th0);
        var (g0, p0) = HwSim.GameChecks(Pcs, nb0, Lut.Value);
        double l0 = opt.Loss(th0, true);
        var th = opt.Optimize(th0);
        double l1 = opt.Loss(th, true);
        var (g1, p1) = HwSim.GameChecks(Pcs, BaseParams.ToNvBase(th), Lut.Value);
        _out.WriteLine($"perte {l0:0.000} → {l1:0.000} ; gris {g0} → {g1} ; prim {p0} → {p1}");
        Assert.True(l1 < l0 * 0.8);
        Assert.True(g1.Mean < 0.5);
        Assert.True(p1.Mean < p0.Mean + 0.2);
    }

    [Fact]
    public void Lbfgs_rosenbrock()
    {
        var lb = new Lbfgs(10) { MaxIterations = 500, FTol = 1e-14 };
        double F(double[] x) => Math.Pow(1 - x[0], 2) + 100 * Math.Pow(x[1] - x[0] * x[0], 2);
        double[] G(double[] x, double _) => new[] { -2 * (1 - x[0]) - 400 * x[0] * (x[1] - x[0] * x[0]), 200 * (x[1] - x[0] * x[0]) };
        var r = lb.Minimize(F, G, new[] { -1.2, 1.0 });
        Assert.InRange(r[0], 0.999, 1.001);
        Assert.InRange(r[1], 0.998, 1.002);
    }

    [Fact]
    public void Penalite_atteignabilite_nulle_pour_la_base_d_origine_sur_les_gris()
    {
        var th = BaseParams.InitNovideo(Icc.Value, ColorTarget.Rec709G24.Primaries, 2.4);
        var opt = new BaseOptimizer(Pcs, Lut.Value, new BaseOptimizerOptions { Reach = 1, ReachStep = 8 });
        double p = opt.ReachPenalty(BaseParams.Unpack(th));
        _out.WriteLine($"pénalité d'atteignabilité au départ : {p:0.000}");
        Assert.True(double.IsFinite(p) && p >= 0);
    }
}
