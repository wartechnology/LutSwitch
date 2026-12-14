using LutSwitch.Core.Color;
using LutSwitch.Core.Measure;

namespace LutSwitch.Core.Patterns;

/// <summary>Affichage de mires (fenêtre D3D11 réelle ou écran simulé).</summary>
public interface IPatternDisplay
{
    Task ShowAsync(Patch p, CancellationToken ct);
    void Hide();
}

public enum BackgroundMode { Black, FixedGray, ConstantApl }

/// <summary>
/// Réglages des mires : taille de la fenêtre (fraction de la surface de l'écran), fond, délai de stabilisation.
/// Sur OLED, fond noir par défaut : APL minimal (mire seule), donc pas d'ABL — conditions identiques à HCFR / DisplayCAL (dispread -F).
/// ConstantApl reste disponible (APL constant d'une mire à l'autre).
/// </summary>
public sealed record PatternSettings
{
    /// <summary>Surface de la mire en fraction de l'écran (0,10 = fenêtre 10 %, centrée).</summary>
    public double WindowArea { get; init; } = 0.10;
    public BackgroundMode Background { get; init; } = BackgroundMode.Black;
    /// <summary>Gris de fond (signal 0..1) en mode FixedGray.</summary>
    public double BackgroundLevel { get; init; } = 0.0;
    /// <summary>APL visé (luminance relative moyenne de l'écran, 0..1) en mode ConstantApl.</summary>
    public double TargetApl { get; init; } = 0.18;
    /// <summary>Gamma utilisé pour convertir signal ↔ luminance relative dans le calcul d'APL.</summary>
    public double Gamma { get; init; } = 2.4;
    /// <summary>Attente entre l'affichage et la lecture (LG WOLED mesuré : 3 s pour rejoindre HCFR).</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(3000);
    /// <summary>Nombre de lectures moyennées par mire.</summary>
    public int Readings { get; init; } = 1;
    /// <summary>Lectures sur les mires sombres (canal max &lt; <see cref="DarkLevel"/>) : la sonde y est moins précise. 0 = comme <see cref="Readings"/>.</summary>
    public int DarkReadings { get; init; }
    public double DarkLevel { get; init; } = 0.2;
    /// <summary>
    /// Lectures adaptatives : après 2 lectures concordantes (luminance à ±0,4 % + 0,004 cd/m², xy à ±0,0006), on s'arrête ;
    /// sinon on continue jusqu'à <see cref="Readings"/> / <see cref="DarkReadings"/>. Faux = toujours le nombre maximal.
    /// </summary>
    public bool Adaptive { get; init; }
    /// <summary>Profondeur de la mire (10 bits : R10G10B10A2).</summary>
    public int Bits { get; init; } = 10;
    /// <summary>
    /// Mire composée par DWM comme une fenêtre de bureau (modèle « blt », 8 bits, comme HCFR en GDI) au lieu d'un flip
    /// plein écran : seul ce chemin passe par la LUT DWM du bureau (mode Hybride : résidu ; jeux en flip = base seule).
    /// </summary>
    public bool Composed { get; init; }
}

public static class Apl
{
    /// <summary>« black » (défaut), « apl » (APL constant), « gray:0.1 » (gris fixe).</summary>
    public static (BackgroundMode Mode, double Level) ParseBackground(string? s)
    {
        s = (s ?? "black").Trim().ToLowerInvariant();
        if (s is "" or "black" or "noir") return (BackgroundMode.Black, 0);
        if (s is "apl") return (BackgroundMode.ConstantApl, 0);
        if (s.StartsWith("gray:") || s.StartsWith("gris:"))
            return (BackgroundMode.FixedGray, double.Parse(s[5..].Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture));
        throw new ArgumentException($"fond inconnu : {s} (black, apl, gray:0.1)");
    }

    static readonly Vec3 W709 = new(0.2126, 0.7152, 0.0722);

    /// <summary>Luminance relative d'un signal (pondération Rec709, courbe puissance γ).</summary>
    public static double Luminance(Vec3 rgb, double gamma) =>
        W709.X * Math.Pow(Math.Clamp(rgb.X, 0, 1), gamma) + W709.Y * Math.Pow(Math.Clamp(rgb.Y, 0, 1), gamma) + W709.Z * Math.Pow(Math.Clamp(rgb.Z, 0, 1), gamma);

    /// <summary>
    /// Niveau de gris du fond (signal 0..1) pour la mire donnée.
    /// ConstantApl : aire·L(mire) + (1 − aire)·L(fond) = APL visé, borné à [0, 1] (si la mire seule dépasse l'APL, fond noir).
    /// </summary>
    public static double BackgroundFor(Patch p, PatternSettings s)
    {
        switch (s.Background)
        {
            case BackgroundMode.Black: return 0;
            case BackgroundMode.FixedGray: return Math.Clamp(s.BackgroundLevel, 0, 1);
        }
        double a = Math.Clamp(s.WindowArea, 0, 1);
        if (a >= 1) return 0;
        double lp = Luminance(p.Rgb, s.Gamma);
        double lb = (s.TargetApl - a * lp) / (1 - a);
        lb = Math.Clamp(lb, 0, 1);
        return Math.Pow(lb, 1 / s.Gamma);
    }

    /// <summary>APL obtenu (luminance relative moyenne) pour une mire et un fond.</summary>
    public static double Resulting(Patch p, double background, PatternSettings s) =>
        s.WindowArea * Luminance(p.Rgb, s.Gamma) + (1 - s.WindowArea) * Math.Pow(Math.Clamp(background, 0, 1), s.Gamma);

    /// <summary>Rectangle centré de la mire (pixels) pour une surface relative donnée, au format de l'écran.</summary>
    public static (int X, int Y, int W, int H) Rect(int width, int height, double area)
    {
        area = Math.Clamp(area, 0.0001, 1);
        double k = Math.Sqrt(area);
        int w = Math.Max(1, (int)Math.Round(width * k)), h = Math.Max(1, (int)Math.Round(height * k));
        return ((width - w) / 2, (height - h) / 2, w, h);
    }

    /// <summary>Pixel R10G10B10A2_UNORM (A = 3).</summary>
    public static uint Pack1010102(Vec3 rgb)
    {
        uint r = (uint)Math.Round(Math.Clamp(rgb.X, 0, 1) * 1023, MidpointRounding.AwayFromZero), g = (uint)Math.Round(Math.Clamp(rgb.Y, 0, 1) * 1023, MidpointRounding.AwayFromZero), b = (uint)Math.Round(Math.Clamp(rgb.Z, 0, 1) * 1023, MidpointRounding.AwayFromZero);
        return r | (g << 10) | (b << 20) | (3u << 30);
    }

    /// <summary>Pixel R8G8B8A8_UNORM.</summary>
    public static uint Pack8888(Vec3 rgb)
    {
        uint r = (uint)Math.Round(Math.Clamp(rgb.X, 0, 1) * 255, MidpointRounding.AwayFromZero), g = (uint)Math.Round(Math.Clamp(rgb.Y, 0, 1) * 255, MidpointRounding.AwayFromZero), b = (uint)Math.Round(Math.Clamp(rgb.Z, 0, 1) * 255, MidpointRounding.AwayFromZero);
        return r | (g << 8) | (b << 16) | (255u << 24);
    }
}
