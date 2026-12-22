using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Fit;

/// <summary>Résultat de <see cref="BaseFromLut.Run"/> : fichiers écrits et écarts (ΔE00 moy / max) simulés.</summary>
public sealed record BaseFromLutResult(string BasePath, string ResidualPath, string Summary);

/// <summary>
/// Base GPU d'un écran calculée sans sonde : profil ICC de l'écran (DisplayCAL) + sa LUT 3D de référence.
/// Optimisation en 2 phases (fidélité puis atteignabilité), résidu pour le mode Hybride. Écrit seulement des fichiers.
/// </summary>
public static class BaseFromLut
{
    public static BaseFromLutResult Run(string iccPath, string lutPath, string outBase, string target = "rec709", Action<string>? log = null, CancellationToken ct = default)
    {
        log ??= _ => { };
        var icc = new IccDisplayModel(IccFile.Load(iccPath));
        var pcs = new PcsDisplayModel(icc);
        var lut = CubeLut.Load(lutPath);
        var tgt = ColorTarget.Parse(target);
        var o1 = new BaseOptimizerOptions { GridStep = 4, GrayWeight = 1, Iterations = 300 };
        var th = BaseParams.InitNovideo(icc, tgt.Primaries, tgt.Gamma);
        log(Loc.Pick($"phase 1 : base contre {Path.GetFileName(lutPath)}", $"phase 1: base against {Path.GetFileName(lutPath)}"));
        th = new BaseOptimizer(pcs, lut, o1, log).Optimize(th);
        ct.ThrowIfCancellationRequested();
        log(Loc.Pick("phase 2 : atteignabilité", "phase 2: reachability"));
        th = new BaseOptimizer(pcs, lut, o1 with { Reach = 30000, Iterations = 150 }, log).Optimize(th);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outBase))!);
        var nb = BaseParams.ToNvBase(th, $"base GPU calculée par LutSwitch contre {Path.GetFileName(lutPath)} et {Path.GetFileName(iccPath)} ({DateTime.Now:yyyy-MM-dd})");
        nb.Save(outBase);
        var resid = Residual.Compute(nb, lut);
        var outRes = ScreenLut.ResidualPathFor(outBase);
        resid.Save(outRes, Path.GetFileNameWithoutExtension(outRes));
        var r = HwSim.Run(pcs, nb, lut, resid, 20000);
        var (gr, ps) = HwSim.GameChecks(pcs, nb, lut);
        return new BaseFromLutResult(outBase, outRes, Loc.Pick($"jeu : gris {gr}, prim./sec. {ps} | bureau (base + résidu) : {r.Desktop}", $"game: greys {gr}, prim./sec. {ps} | desktop (base + residual): {r.Desktop}"));
    }
}
