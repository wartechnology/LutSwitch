using System.Globalization;
using System.Text;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;

namespace LutSwitch.Core.Fit;

public sealed record GroupStats(string Group, int Count, double Mean, double P95, double Max, double RawMean);

public sealed class GeneratedProfile
{
    public required ProfileDef Def { get; init; }
    public required string CalPath { get; init; }
    public required string CubePath { get; init; }
    public required List<GroupStats> Stats { get; init; }
    public required string GrayReport { get; init; }
    public required Mat3 Matrix { get; init; }
    public required double Gamma { get; init; }
    public required double Toe { get; init; }
    public required string ReferenceLabel { get; init; }
}

/// <summary>Génère les calibrations NVAPI (degamma → matrice → regamma) des profils SDR + rapport ΔE.</summary>
public sealed class Generator
{
    readonly Settings _s;
    readonly Action<string> _log;
    readonly IccDisplayModel _model;
    readonly CubeLut _sdrRef;
    readonly Vec3 _wRef, _bRef;
    readonly double[] _refGrayY; // Y du gris de la LUT de référence SDR, échantillonné sur u ∈ [0,1]
    const int RefGrayN = 4097;

    public Generator(Settings s, Action<string> log)
    {
        _s = s;
        _log = log;
        if (!s.LegacyGeneration)
            throw new InvalidOperationException("Ancienne génération non configurée (displayIcc et sdrReferenceCube dans lutswitch.json, fichiers dans inputs) : utilisez l'assistant « Calibrer mon écran ».");
        var iccPath = s.InputPath(s.DisplayIcc);
        _log($"Modèle écran : {iccPath}");
        _model = new IccDisplayModel(IccFile.Load(iccPath));
        _log($"  blanc natif {_model.WhiteNits:0.0} cd/m², xy {Fmt(Xy.FromXYZ(_model.ToXyz(Vec3.All(1))))}");
        var cubePath = s.InputPath(s.SdrReferenceCube);
        _log($"Référence SDR : {cubePath}");
        _sdrRef = CubeLut.Load(cubePath);
        _wRef = _model.ToXyz(_sdrRef.Sample(Vec3.All(1)));
        _bRef = _model.ToXyz(_sdrRef.Sample(Vec3.All(0)));
        _log($"  blanc référence {_wRef.Y * _model.WhiteNits:0.0} cd/m², xy {Fmt(Xy.FromXYZ(_wRef))}, noir {_bRef.Y * _model.WhiteNits:0.0000} cd/m²");
        _refGrayY = new double[RefGrayN];
        for (int i = 0; i < RefGrayN; i++)
        {
            double u = (double)i / (RefGrayN - 1);
            _refGrayY[i] = _model.ToXyz(_sdrRef.Sample(Vec3.All(u))).Y;
            if (i > 0 && _refGrayY[i] < _refGrayY[i - 1]) _refGrayY[i] = _refGrayY[i - 1];
        }
        NativePrimaries = MeasureNativePrimaries();
        _log($"  primaires natives R {Fmt(NativePrimaries.Red)} V {Fmt(NativePrimaries.Green)} B {Fmt(NativePrimaries.Blue)}");
    }

    public Primaries NativePrimaries { get; }

    Primaries MeasureNativePrimaries()
    {
        var k = _model.ToXyz(Vec3.All(0));
        Xy P(Vec3 rgb) => Xy.FromXYZ(_model.ToXyz(rgb) - k);
        return new(P(new(1, 0, 0)), P(new(0, 1, 0)), P(new(0, 0, 1)), Xy.FromXYZ(_wRef));
    }

    static string Fmt(Xy v) => string.Create(CultureInfo.InvariantCulture, $"({v.x:0.0000}, {v.y:0.0000})");

    public List<GeneratedProfile> Run(IEnumerable<ProfileDef> defs)
    {
        var outDir = _s.OutputPath;
        Directory.CreateDirectory(outDir);
        var result = new List<GeneratedProfile>();
        foreach (var d in defs.Where(d => !d.IsHdr))
        {
            _log($"--- {d.Name} ---");
            result.Add(GenerateSdr(d, outDir));
        }
        File.WriteAllText(Path.Combine(outDir, "rapport.md"), Report(result), Encoding.UTF8);
        _log($"Rapport : {Path.Combine(outDir, "rapport.md")}");
        return result;
    }

    // ───────────────────────────── SDR ─────────────────────────────

    /// <summary>u tel que Y_ref(u) = y (inversion du gris de la LUT de référence).</summary>
    double RefGrayInverse(double y)
    {
        if (y <= _refGrayY[0]) return 0;
        if (y >= _refGrayY[^1]) return 1;
        int lo = 0, hi = RefGrayN - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (_refGrayY[mid] < y) lo = mid; else hi = mid; }
        double f = (y - _refGrayY[lo]) / Math.Max(_refGrayY[hi] - _refGrayY[lo], 1e-15);
        return (lo + f) / (RefGrayN - 1);
    }

    Primaries SdrPrimaries(ProfileDef d)
    {
        var w = Xy.FromXYZ(_wRef);
        return d.Primaries.ToLowerInvariant() switch
        {
            "rec709" or "srgb" => Primaries.Rec709 with { White = w },
            "p3" or "p3d65" => Primaries.P3D65 with { White = w },
            "native" => NativePrimaries,
            _ => throw new InvalidDataException($"Primaires inconnues : {d.Primaries}"),
        };
    }

    GeneratedProfile GenerateSdr(ProfileDef d, string outDir)
    {
        var prim = SdrPrimaries(d);
        double gamma = d.Gamma;
        FitTarget target;
        string refLabel;
        if (!string.IsNullOrWhiteSpace(d.ReferenceCube))
        {
            var cube = d.ReferenceCube.Equals(_s.SdrReferenceCube, StringComparison.OrdinalIgnoreCase)
                ? _sdrRef : CubeLut.Load(_s.InputPath(d.ReferenceCube));
            refLabel = $"LUT DwmLut « {Path.GetFileName(cube.Path)} »";
            target = new FitTarget
            {
                Name = d.Name, Model = _model, Gamma = gamma, Toe = d.ShadowToe / 255,
                GrayDevice = v => cube.Sample(Vec3.All(v)),
                TargetXyz = v => _model.ToXyz(cube.Sample(v)),
                LabWhite = _model.ToXyz(cube.Sample(Vec3.All(1))),
                Samples = SdrSamples(),
            };
        }
        else
        {
            var mt = prim.RgbToXyz(_wRef - _bRef);
            double yb = _bRef.Y, yw = _wRef.Y;
            refLabel = $"cible {d.Primaries} gamma {gamma:0.0#} (blanc et gris de la LUT DwmLut SDR)";
            target = new FitTarget
            {
                Name = d.Name, Model = _model, Gamma = gamma, Toe = d.ShadowToe / 255,
                GrayDevice = v => _sdrRef.Sample(Vec3.All(RefGrayInverse(yb + (yw - yb) * Math.Pow(v, gamma)))),
                TargetXyz = v => _bRef + mt * v.Map(c => Math.Pow(Math.Clamp(c, 0, 1), gamma)),
                LabWhite = _wRef,
                Samples = SdrSamples(),
            };
        }
        target = WithInitialMatrix(target);
        var sol = NvFitter.Fit(target, _log);
        return Save(d, outDir, sol, target, refLabel);
    }

    FitTarget WithInitialMatrix(FitTarget t)
    {
        // Matrice initiale : linéaire cible → linéaire natif, à partir des primaires mesurées.
        var k = t.Model.ToXyz(Vec3.All(0));
        var nat = Mat3.FromColumns(t.Model.ToXyz(new(1, 0, 0)) - k, t.Model.ToXyz(new(0, 1, 0)) - k, t.Model.ToXyz(new(0, 0, 1)) - k);
        var t0 = t.TargetXyz(Vec3.All(0));
        var tgt = Mat3.FromColumns(t.TargetXyz(new(1, 0, 0)) - t0, t.TargetXyz(new(0, 1, 0)) - t0, t.TargetXyz(new(0, 0, 1)) - t0);
        return new FitTarget
        {
            Name = t.Name, Model = t.Model, Gamma = t.Gamma, Toe = t.Toe, GrayDevice = t.GrayDevice, TargetXyz = t.TargetXyz,
            LabWhite = t.LabWhite, Samples = t.Samples, InitialMatrix = nat.Inverse() * tgt,
        };
    }

    static List<Sample> SdrSamples()
    {
        var s = new List<Sample>();
        const int g = 9;
        for (int r = 0; r < g; r++) for (int gg = 0; gg < g; gg++) for (int b = 0; b < g; b++)
            s.Add(new(new Vec3(r, gg, b) / (g - 1), 1, "grille 9³"));
        foreach (var (name, c) in PrimSec)
            foreach (var lvl in new[] { 0.25, 0.5, 0.75, 1.0 })
                s.Add(new(c * lvl, 3, "primaires/secondaires 25-100 %", $"{name} {lvl:P0}"));
        for (int i = 0; i <= 20; i++) s.Add(new(Vec3.All(i / 20.0), 2, "gris"));
        foreach (var (name, rgb) in ColorChecker) s.Add(new(rgb, 3, "ColorChecker", name));
        return s;
    }

    // ───────────────────────────── sortie ─────────────────────────────

    GeneratedProfile Save(ProfileDef d, string outDir, NvCalibration sol, FitTarget t, string refLabel)
    {
        _diagHook?.Invoke(t, sol);
        var calPath = Path.Combine(outDir, d.FileName);
        sol.Save(calPath);
        var back = NvCalibration.Load(calPath); // relecture de contrôle
        if (Math.Abs(back.Apply(new(0.3, 0.6, 0.9)).X - sol.Apply(new(0.3, 0.6, 0.9)).X) > 1e-9)
            throw new InvalidDataException("Relecture de la calibration incohérente");

        var cubePath = Path.Combine(outDir, d.Description + " (equivalent NVAPI).cube");
        WriteCube(cubePath, d, sol);

        var stats = Evaluate(t, sol);
        foreach (var st in stats)
            _log(string.Create(CultureInfo.InvariantCulture, $"  {st.Group,-38} ΔE00 moy {st.Mean:0.00}  p95 {st.P95:0.00}  max {st.Max:0.00}   (sans correction : {st.RawMean:0.00})"));
        _log($"  → {calPath}");
        return new GeneratedProfile
        {
            Def = d, CalPath = calPath, CubePath = cubePath, Stats = stats,
            GrayReport = GrayReport(t, sol), Matrix = sol.Matrix, Gamma = sol.Gamma, Toe = sol.Toe, ReferenceLabel = refLabel,
        };
    }

    /// <summary>Diagnostic : pires échantillons (entrée, Lab voulu, Lab obtenu, Lab sans correction).</summary>
    public static IEnumerable<string> Worst(FitTarget t, NvCalibration sol, int n)
    {
        return t.Samples.Select(s =>
        {
            var tl = Cie.Lab(t.TargetXyz(s.Input), t.LabWhite);
            var ml = Cie.Lab(t.Model.ToXyz(sol.Apply(s.Input)), t.LabWhite);
            var rl = Cie.Lab(t.Model.ToXyz(s.Input), t.LabWhite);
            return (s, tl, ml, rl, de: Cie.DeltaE2000(ml, tl));
        }).OrderByDescending(x => x.de).Take(n).Select(x =>
            string.Create(CultureInfo.InvariantCulture,
                $"{x.s.Group,-30} {x.s.Label,-14} in {x.s.Input}  ΔE {x.de:0.00}  voulu Lab({x.tl.X:0.0},{x.tl.Y:0.0},{x.tl.Z:0.0})  NVAPI ({x.ml.X:0.0},{x.ml.Y:0.0},{x.ml.Z:0.0})  brut ({x.rl.X:0.0},{x.rl.Y:0.0},{x.rl.Z:0.0})"));
    }

    /// <summary>Accès aux cibles pour le diagnostic.</summary>
    public (FitTarget Target, NvCalibration Solution) Diagnose(ProfileDef d)
    {
        FitTarget? captured = null; NvCalibration? sol = null;
        _diagHook = (t, s) => { captured = t; sol = s; };
        try { _ = GenerateSdr(d, Path.GetTempPath()); }
        finally { _diagHook = null; }
        return (captured!, sol!);
    }
    Action<FitTarget, NvCalibration>? _diagHook;

    static List<GroupStats> Evaluate(FitTarget t, NvCalibration sol)
    {
        var rows = t.Samples.Select(s =>
        {
            var tl = Cie.Lab(t.TargetXyz(s.Input), t.LabWhite);
            var de = Cie.DeltaE2000(Cie.Lab(t.Model.ToXyz(sol.Apply(s.Input)), t.LabWhite), tl);
            var raw = Cie.DeltaE2000(Cie.Lab(t.Model.ToXyz(s.Input), t.LabWhite), tl);
            return (s.Group, de, raw);
        }).ToList();
        var groups = rows.GroupBy(r => r.Group).Select(g => Stat(g.Key, g.Select(x => x.de).ToList(), g.Select(x => x.raw).ToList())).ToList();
        groups.Add(Stat("TOUT", rows.Select(x => x.de).ToList(), rows.Select(x => x.raw).ToList()));
        return groups;
    }

    static GroupStats Stat(string g, List<double> v, List<double> raw)
    {
        var s = v.OrderBy(x => x).ToList();
        return new(g, s.Count, s.Average(), s[(int)Math.Floor(0.95 * (s.Count - 1))], s[^1], raw.Average());
    }

    /// <summary>Gris aux codes 8 bits, y compris le quasi-noir (là où la regamma 1024 points linéaires est la plus grossière).</summary>
    string GrayReport(FitTarget t, NvCalibration sol)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Gris (code 8 bits) | cible cd/m² | obtenu cd/m² | écart Y | ΔE00 |");
        sb.AppendLine("|---:|---:|---:|---:|---:|");
        double nits = _model.WhiteNits;
        foreach (var code in new[] { 1, 2, 4, 6, 8, 12, 16, 24, 32, 51, 77, 128, 179, 230, 255 })
        {
            var v = code / 255.0;
            var tx = t.TargetXyz(Vec3.All(v));
            var mx = t.Model.ToXyz(sol.Apply(Vec3.All(v)));
            var de = Cie.DeltaE2000(Cie.Lab(mx, t.LabWhite), Cie.Lab(tx, t.LabWhite));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {code} | {tx.Y * nits:0.0000} | {mx.Y * nits:0.0000} | {(tx.Y > 0 ? (mx.Y / tx.Y - 1) : 0):+0.0%;-0.0%} | {de:0.00} |"));
        }
        return sb.ToString();
    }

    static void WriteCube(string path, ProfileDef d, NvCalibration sol)
    {
        const int n = 65;
        var sb = new StringBuilder();
        sb.AppendLine($"TITLE \"{d.Description} - equivalent NVAPI\"");
        sb.AppendLine("# SDR, entree signal / sortie signal ecran (meme calcul que le pipeline NVIDIA)");
        sb.AppendLine($"LUT_3D_SIZE {n}");
        for (int b = 0; b < n; b++) for (int g = 0; g < n; g++) for (int r = 0; r < n; r++)
        {
            var o = sol.Apply(new Vec3(r, g, b) / (n - 1));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{o.X:0.000000} {o.Y:0.000000} {o.Z:0.000000}"));
        }
        File.WriteAllText(path, sb.ToString());
    }

    string Report(List<GeneratedProfile> res)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# LutSwitch : rapport de génération (pipeline NVIDIA NVAPI)");
        sb.AppendLine();
        sb.AppendLine($"Généré le {DateTime.Now:yyyy-MM-dd HH:mm}. Modèle écran : `{_s.DisplayIcc}` ({_model.WhiteNits:0} cd/m² natif).");
        sb.AppendLine();
        sb.AppendLine("Pipeline simulé : degamma en vraie puissance γ (exacte aux codes 8 bits) → matrice 3x3 → regamma 1024 points indexés sur le linéaire, interpolation linéaire.");
        sb.AppendLine("ΔE2000 **calculés** avec le modèle de l'écran (profil DisplayCAL) : ce n'est pas une mesure. À valider à la sonde (HCFR/madTPG).");
        sb.AppendLine("« Sans correction » = écran natif recevant directement le signal, pour comparaison.");
        sb.AppendLine();
        foreach (var r in res)
        {
            sb.AppendLine($"## {r.Def.Name}");
            sb.AppendLine();
            sb.AppendLine($"- Référence : {r.ReferenceLabel}");
            sb.AppendLine(FormattableString.Invariant($"- Degamma : puissance {r.Gamma:0.0#}") + (r.Toe > 0 ? FormattableString.Invariant($", pied linéaire jusqu'au code {r.Toe * 255:0}") : " pure"));
            sb.AppendLine($"- Calibration : `{Path.GetFileName(r.CalPath)}` · LUT équivalente (pour comparer dans DwmLut) : `{Path.GetFileName(r.CubePath)}`");
            sb.AppendLine($"- Matrice RGB→RGB : `{r.Matrix}`");
            sb.AppendLine();
            sb.AppendLine("| Groupe | n | ΔE00 moy | p95 | max | sans correction (moy) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            foreach (var st in r.Stats)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {st.Group} | {st.Count} | {st.Mean:0.00} | {st.P95:0.00} | {st.Max:0.00} | {st.RawMean:0.00} |"));
            sb.AppendLine();
            sb.AppendLine(r.GrayReport);
        }
        return sb.ToString();
    }
    static readonly (string, Vec3)[] PrimSec =
    {
        ("rouge", new(1, 0, 0)), ("vert", new(0, 1, 0)), ("bleu", new(0, 0, 1)),
        ("cyan", new(0, 1, 1)), ("magenta", new(1, 0, 1)), ("jaune", new(1, 1, 0)),
    };

    /// <summary>ColorChecker classique, valeurs sRGB 8 bits (BabelColor).</summary>
    static readonly (string, Vec3)[] ColorChecker = new (string, int, int, int)[]
    {
        ("dark skin", 115, 82, 68), ("light skin", 194, 150, 130), ("blue sky", 98, 122, 157), ("foliage", 87, 108, 67),
        ("blue flower", 133, 128, 177), ("bluish green", 103, 189, 170), ("orange", 214, 126, 44), ("purplish blue", 80, 91, 166),
        ("moderate red", 193, 90, 99), ("purple", 94, 60, 108), ("yellow green", 157, 188, 64), ("orange yellow", 224, 163, 46),
        ("blue", 56, 61, 150), ("green", 70, 148, 73), ("red", 175, 54, 60), ("yellow", 231, 199, 31),
        ("magenta", 187, 86, 149), ("cyan", 8, 133, 161), ("white", 243, 243, 242), ("neutral 8", 200, 200, 200),
        ("neutral 6.5", 160, 160, 160), ("neutral 5", 122, 122, 121), ("neutral 3.5", 85, 85, 85), ("black", 52, 52, 52),
    }.Select(c => (c.Item1, new Vec3(c.Item2, c.Item3, c.Item4) / 255)).ToArray();
}
