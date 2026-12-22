using LutSwitch.Core.Localization;
using System.Globalization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Probe;

namespace LutSwitch.Core.Fit;

/// <summary>Réglages de génération de la LUT 3D (cible, courbe, taille, intention).</summary>
public sealed record Lut3DOptions
{
    /// <summary>Profil source Argyll (ref\Rec709.icm, ref\DisplayP3.icm…) : primaires de la cible.</summary>
    public string SourceProfile { get; init; } = "Rec709.icm";
    /// <summary>Gamma effectif de la cible (puissance pure, sans décalage du noir : -I b:0.0:γ).</summary>
    public double Gamma { get; init; } = 2.4;
    /// <summary>Courbe BT.1886 (gamma 2.4 + noir de l'écran) au lieu de la puissance pure.</summary>
    public bool Bt1886 { get; init; }
    /// <summary>Garder la courbe du profil source (sRGB.icm, DisplayP3.icm : courbe sRGB) au lieu d'imposer γ (-I absent).</summary>
    public bool SourceCurve { get; init; }
    public int Size { get; init; } = 65;
    /// <summary>Intention collink : « aw » (colorimétrie absolue, blanc ramené à D65) par défaut.</summary>
    public string Intent { get; init; } = "aw";
    public string Quality { get; init; } = "h";

    public static Lut3DOptions For(ColorTarget t) => new()
    {
        SourceProfile = t.Primaries == Primaries.P3D65 ? "DisplayP3.icm"
            : t.Primaries == Primaries.AdobeRgb ? "ClayRGB1998.icm"          // Adobe RGB (1998) sous un autre nom dans Argyll
            : t.Transfer == TransferKind.Srgb ? "sRGB.icm" : "Rec709.icm",
        Gamma = t.Gamma,
        SourceCurve = t.Transfer == TransferKind.Srgb,
    };
}

/// <summary>
/// Génération de la LUT 3D par ArgyllCMS (processus externes, fichiers seulement — aucune sonde) :
/// mesures .ti3 → <c>colprof</c> (profil XYZ cLUT + matrice) → <c>collink -G</c> (lien inverse A2B, gamut mapping) → .cube 65³.
/// </summary>
public sealed class Lut3DBuilder
{
    readonly string _bin;
    readonly IProcessRunner _run;
    readonly Action<string> _log;

    public Lut3DBuilder(string argyllBin, IProcessRunner? runner = null, Action<string>? log = null)
    {
        _bin = argyllBin; _run = runner ?? new ProcessRunner(); _log = log ?? (_ => { });
    }

    public static List<string> ColprofArgs(string basename, string description) =>
        new() { "-v", "-qh", "-aX", "-bn", "-D", description, basename };

    public static List<string> CollinkArgs(string srcProfile, string dstProfile, string linkName, Lut3DOptions o)
    {
        var g = o.Gamma.ToString("0.0##", CultureInfo.InvariantCulture);
        var a = new List<string> { "-v", $"-q{o.Quality}", "-G", "-i", o.Intent, "-3c", $"-r{o.Size}" };
        if (!o.SourceCurve) a.AddRange(new[] { "-I", o.Bt1886 ? $"b:{g}" : $"b:0.0:{g}" });
        a.AddRange(new[] { srcProfile, dstProfile, linkName });
        return a;
    }

    /// <summary>Chemin d'un profil de référence d'Argyll (dossier ref à côté de bin).</summary>
    public string RefProfile(string name) =>
        Path.IsPathRooted(name) ? name : Path.GetFullPath(Path.Combine(_bin, "..", "ref", name));

    /// <summary>Profil écran depuis un .ti3 (copié dans <paramref name="workDir"/>). Renvoie le chemin du .icm.</summary>
    public async Task<string> ProfileAsync(string ti3, string workDir, string name = "ecran", CancellationToken ct = default)
    {
        Directory.CreateDirectory(workDir);
        var dest = Path.Combine(workDir, name + ".ti3");
        // dispread écrit déjà le .ti3 dans ce dossier : le copier sur lui-même échoue (« fichier utilisé par un autre processus »)
        if (!string.Equals(Path.GetFullPath(ti3), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) File.Copy(ti3, dest, true);
        _log($"colprof {name}…");
        var r = await _run.RunAsync(ArgyllTools.Exe(_bin, "colprof"), ColprofArgs(name, $"LutSwitch {name}"), workDir, TimeSpan.FromMinutes(15), ct);
        var icm = Path.Combine(workDir, name + ".icm");
        if (r.ExitCode != 0 || !File.Exists(icm)) throw new InvalidOperationException(Loc.Pick("colprof a échoué :\n", "colprof failed:\n") + Tail(r.All));
        var check = r.All.Split('\n').LastOrDefault(l => l.Contains("Profile check complete"))?.Trim();
        if (check != null) _log(check);
        return icm;
    }

    /// <summary>LUT 3D .cube depuis un profil écran. Renvoie le chemin du .cube.</summary>
    public async Task<string> LinkAsync(string displayIcm, string workDir, string name, Lut3DOptions o, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workDir);
        var link = name + ".icm";
        _log($"collink {o.SourceProfile} → {Path.GetFileName(displayIcm)} ({o.Size}³, γ {o.Gamma}, intention {o.Intent})…");
        var r = await _run.RunAsync(ArgyllTools.Exe(_bin, "collink"), CollinkArgs(RefProfile(o.SourceProfile), displayIcm, link, o), workDir, TimeSpan.FromMinutes(15), ct);
        var cube = Path.Combine(workDir, name + ".cube");
        if (r.ExitCode != 0 || !File.Exists(cube)) throw new InvalidOperationException(Loc.Pick("collink a échoué :\n", "collink failed:\n") + Tail(r.All));
        return cube;
    }

    static string Tail(string s) => string.Join('\n', s.Split('\n').TakeLast(12));
}

/// <summary>
/// Évaluation simulée d'une correction (LUT 3D, base GPU, base + résidu…) : signal cible → correction → modèle d'écran,
/// score ΔE2000 contre la cible. Sert à comparer les LUT entre elles sans sonde.
/// </summary>
public static class LutEvaluation
{
    public static ScoreResult Simulate(IDisplayModel model, double nits, Func<Vec3, Vec3>? correction, IEnumerable<Patch> plan, ColorTarget target, int bits = 8)
    {
        var sim = new SimulatedDisplay(model, nits) { Bits = bits, Distort = correction };
        var set = new MeasurementSet { Source = "simulation" };
        foreach (var p in plan)
        {
            sim.ShowAsync(p, default).Wait();
            set.Items.Add(new Measurement(p, sim.Exact(p)));
        }
        return Scoring.Score(set, target);
    }

    /// <summary>Plan d'évaluation standard : gris 10 pas, prim./sec. 25–100 %, ColorChecker, grille 9³.</summary>
    public static List<Patch> StandardPlan()
    {
        var l = MeasurementPlans.Grays10().Concat(MeasurementPlans.PrimariesSecondaries()).Concat(MeasurementPlans.ColorChecker()).ToList();
        for (int r = 0; r < 9; r++) for (int g = 0; g < 9; g++) for (int b = 0; b < 9; b++)
        {
            var v = new Vec3(r, g, b) / 8.0;
            if (r == g && g == b) continue;
            l.Add(new Patch($"grille {r}{g}{b}", v, PatchKind.Other));
        }
        return l;
    }

    /// <summary>ΔE2000 entre les sorties simulées de deux corrections (même modèle), sur une grille n³ ; blanc de référence commun.</summary>
    public static Stats Compare(IDisplayModel model, Func<Vec3, Vec3> a, Func<Vec3, Vec3> b, int n = 17)
    {
        var white = model.ToXyz(a(Vec3.All(1)));
        var l = new List<double>();
        for (int r = 0; r < n; r++) for (int g = 0; g < n; g++) for (int bb = 0; bb < n; bb++)
        {
            var x = new Vec3(r, g, bb) / (n - 1.0);
            l.Add(Cie.DeltaE2000(Cie.Lab(model.ToXyz(a(x)), white), Cie.Lab(model.ToXyz(b(x)), white)));
        }
        return Stats.Of(l);
    }
}
