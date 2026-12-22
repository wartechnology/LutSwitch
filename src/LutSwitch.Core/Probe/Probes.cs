using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;

namespace LutSwitch.Core.Probe;

/// <summary>Une sonde : lit le XYZ (cd/m²) de ce qui est affiché sous elle.</summary>
public interface IProbe
{
    string Name { get; }
    Task<Vec3> ReadAsync(CancellationToken ct);
}

public sealed class ProbeException : Exception
{
    public ProbeException(string message) : base(message) { }
}

/// <summary>
/// Sonde pilotée par <c>spotread -e -O</c> : une lecture = un lancement (la sonde est réinitialisée à chaque fois, ~1–3 s).
/// Adapté aux vérifications (quelques dizaines de mires) ; le profilage (≥ 1000 patchs) passe par dispread.
/// </summary>
public sealed class SpotreadProbe : IProbe
{
    readonly string _bin;
    readonly ProbeOptions _o;
    readonly IProcessRunner _run;
    public string Name => "ArgyllCMS spotread";
    public string? LastOutput { get; private set; }

    public SpotreadProbe(string argyllBin, ProbeOptions? options = null, IProcessRunner? runner = null)
    {
        _bin = argyllBin;
        _o = options ?? new ProbeOptions();
        _run = runner ?? new ProcessRunner();
    }

    public async Task<Vec3> ReadAsync(CancellationToken ct)
    {
        var r = await _run.RunAsync(ArgyllTools.Exe(_bin, "spotread"), Spotread.Args(_o), null, _o.Timeout, ct);
        LastOutput = r.All;
        if (r.TimedOut) throw new ProbeException(Loc.Pick($"spotread : pas de réponse en {_o.Timeout.TotalSeconds:0} s", $"spotread: no answer within {_o.Timeout.TotalSeconds:0} s"));
        return Spotread.Parse(r.All, out var err) ?? throw new ProbeException("spotread : " + err);
    }
}

/// <summary>
/// Écran simulé pour les tests et l'aperçu : mire affichée (codes 10 bits) → base GPU éventuelle (simulation exacte du pipeline
/// NVIDIA) → modèle d'écran (profil ICC A2B1) → XYZ en cd/m². Bruit optionnel (OLED : ~1 % en luminance, ±0,001 en xy).
/// Sert de « sonde » et d'« afficheur de mires » à la fois.
/// </summary>
public sealed class SimulatedDisplay : IProbe, IPatternDisplay
{
    readonly IDisplayModel _model;
    readonly double _scale;
    readonly Random _rng;
    public NvBase? Base { get; set; }
    /// <summary>Bruit relatif sur Y (écart-type), ex. 0,01.</summary>
    public double NoiseY { get; set; }
    /// <summary>Bruit absolu sur x/y (écart-type), ex. 0,0005.</summary>
    public double NoiseXy { get; set; }
    /// <summary>Transformation supplémentaire du signal envoyé à l'écran (ex. sensibilité réelle ≠ modèle près du blanc).</summary>
    public Func<Vec3, Vec3>? Distort { get; set; }
    /// <summary>Pipeline de carte différent de la simulation (ex. regamma ignorée) : (base, codes 8 bits) → signal. Null = simulation exacte.</summary>
    public Func<NvBase, int, int, int, Vec3>? Card { get; set; }
    public Patch? Current { get; private set; }
    public int Bits { get; set; } = 10;
    public string Name => "Écran simulé";
    public int Shown { get; private set; }

    public SimulatedDisplay(IDisplayModel model, double whiteNits, int seed = 1)
    {
        _model = model;
        var w = model.ToXyz(Vec3.All(1)).Y;
        _scale = whiteNits / (w > 0 ? w : 1);
        _rng = new Random(seed);
    }

    public Task ShowAsync(Patch p, CancellationToken ct) { Current = p; Shown++; return Task.CompletedTask; }
    public void Hide() => Current = null;

    /// <summary>Signal reçu par l'écran pour une mire (après la base GPU).</summary>
    public Vec3 Signal(Patch p)
    {
        int max = (1 << Bits) - 1;
        int r = p.Code(0, Bits), g = p.Code(1, Bits), b = p.Code(2, Bits);
        Vec3 s;
        if (Base == null) s = new Vec3(r, g, b) / max;
        else if (Card != null) s = Card(Base, p.Code(0, 8), p.Code(1, 8), p.Code(2, 8));
        else if (Bits == 10) s = Base.Simulate10(r, g, b);
        else if (Bits == 8) s = Base.Simulate8(r, g, b);
        else s = Base.Simulate(new Vec3(r, g, b) / max);
        return Distort != null ? Distort(s) : s;
    }

    public Vec3 Exact(Patch p) => _model.ToXyz(Signal(p)) * _scale;

    public Task<Vec3> ReadAsync(CancellationToken ct)
    {
        if (Current == null) throw new ProbeException(Loc.Pick("aucune mire affichée", "no patch displayed"));
        var xyz = Exact(Current);
        if (NoiseY > 0 || NoiseXy > 0)
        {
            var xy = Xy.FromXYZ(xyz);
            double y = xyz.Y * (1 + NoiseY * Gauss());
            xyz = new Xy(xy.x + NoiseXy * Gauss(), xy.y + NoiseXy * Gauss()).ToXYZ(y);
        }
        return Task.FromResult(xyz);
    }

    double Gauss()
    {
        double u1 = 1 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
