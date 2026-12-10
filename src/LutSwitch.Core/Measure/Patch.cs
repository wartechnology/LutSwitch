using LutSwitch.Core.Color;

namespace LutSwitch.Core.Measure;

public enum PatchKind { Black, Gray, White, Primary, Secondary, Saturation, ColorChecker, Profile, Other }

/// <summary>
/// Une mire à afficher : signal RGB normalisé 0..1 (dans l'espace cible, avant toute correction),
/// quantifié à <see cref="Bits"/> bits pour l'affichage (10 par défaut).
/// </summary>
public sealed record Patch(string Label, Vec3 Rgb, PatchKind Kind, double Level = double.NaN)
{
    public int Code(int channel, int bits = 10) => (int)Math.Round(Math.Clamp(Rgb[channel], 0, 1) * ((1 << bits) - 1), MidpointRounding.AwayFromZero);
    public Vec3 Quantized(int bits) => new(Code(0, bits) / (double)((1 << bits) - 1), Code(1, bits) / (double)((1 << bits) - 1), Code(2, bits) / (double)((1 << bits) - 1));
}

/// <summary>Résultat d'une mesure : XYZ absolu (cd/m²) moyen + dispersion des lectures.</summary>
public sealed record Measurement(Patch Patch, Vec3 Xyz, int Samples = 1, double StdY = 0)
{
    public Xy Chroma => Xy.FromXYZ(Xyz);
}

/// <summary>Série de mesures (une séance) avec ses métadonnées.</summary>
public sealed class MeasurementSet
{
    public string Source { get; init; } = "";
    public string? Instrument { get; init; }
    public DateTime When { get; init; } = DateTime.Now;
    public List<Measurement> Items { get; } = new();

    public Measurement? White => Items.LastOrDefault(m => m.Patch.Kind == PatchKind.White)
        ?? Items.Where(m => m.Patch.Kind == PatchKind.Gray && m.Patch.Rgb == Vec3.All(1)).LastOrDefault();

    public IEnumerable<Measurement> Grays => Items.Where(m => m.Patch.Kind is PatchKind.Gray or PatchKind.White or PatchKind.Black)
        .OrderBy(m => m.Patch.Rgb.X);

    public Measurement? Find(Vec3 rgb, double tol = 1e-4) =>
        Items.LastOrDefault(m => Math.Abs(m.Patch.Rgb.X - rgb.X) < tol && Math.Abs(m.Patch.Rgb.Y - rgb.Y) < tol && Math.Abs(m.Patch.Rgb.Z - rgb.Z) < tol);
}
