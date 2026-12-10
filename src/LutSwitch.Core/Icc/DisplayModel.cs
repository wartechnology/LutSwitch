using LutSwitch.Core.Color;

namespace LutSwitch.Core.Icc;

/// <summary>Modèle direct de l'écran : signal RGB envoyé à l'écran → XYZ émis.</summary>
public interface IDisplayModel
{
    /// <summary>XYZ absolu, unité arbitraire mais cohérente (SDR : blanc natif Y = 1 ; HDR : Y = cd/m² / 100).</summary>
    Vec3 ToXyz(Vec3 deviceRgb);
}

/// <summary>
/// Modèle SDR à partir d'un profil DisplayCAL/Argyll : A2B1 (colorimétrique) en mft2, PCS D50 relatif,
/// remis en absolu avec le wtpt du profil et la matrice de cônes du tag 'arts' (Bradford par défaut).
/// </summary>
public sealed class IccDisplayModel : IDisplayModel
{
    readonly Lut16 _a2b;
    readonly Mat3 _pcsToAbs;
    public Vec3 MediaWhite { get; }
    /// <summary>Luminance du blanc natif mesuré (tag lumi), cd/m².</summary>
    public double WhiteNits { get; }
    public string Description { get; }

    public IccDisplayModel(IccFile icc)
    {
        if (icc.DeviceClass != "mntr" || icc.ColorSpace != "RGB " || icc.Pcs != "XYZ ")
            throw new NotSupportedException($"{icc.Path} : profil écran RGB/XYZ attendu");
        var tag = icc.Has("A2B1") ? "A2B1" : icc.Has("A2B0") ? "A2B0"
            : throw new NotSupportedException("Profil sans A2B (type matrice seule) : utiliser un profil DisplayCAL XYZLUT");
        _a2b = icc.ReadMft2(tag);
        MediaWhite = icc.ReadXyz("wtpt");
        Mat3? cone = icc.Has("arts") ? Mat3.FromArray(icc.ReadSf32("arts")) : null;
        // v2 Argyll : wtpt = vrai blanc de l'écran ; A2B est relatif (blanc → D50).
        _pcsToAbs = Cie.Adaptation(Cie.D50, MediaWhite, cone);
        WhiteNits = icc.Has("lumi") ? icc.ReadXyz("lumi").Y : 100;
        Description = icc.Description;
    }

    /// <summary>XYZ du PCS (D50 relatif, blanc de l'écran ≈ D50) — l'espace de travail de opt.py (jF).</summary>
    public Vec3 ToPcs(Vec3 rgb) => _a2b.Eval(rgb.Clamp01()) * (65535.0 / 32768.0);

    public Vec3 ToXyz(Vec3 rgb)
    {
        var pcs = _a2b.Eval(rgb.Clamp01()) * (65535.0 / 32768.0);  // lut16 XYZ : 0x8000 = 1.0
        return _pcsToAbs * pcs;
    }
}

/// <summary>Le même modèle exprimé dans le PCS relatif (comme jF dans opt.py / resid.py / simhw.py).</summary>
public sealed class PcsDisplayModel : IDisplayModel
{
    public IccDisplayModel Icc { get; }
    public PcsDisplayModel(IccDisplayModel icc) => Icc = icc;
    public Vec3 ToXyz(Vec3 rgb) => Icc.ToPcs(rgb);
}

/// <summary>Écran HDR idéal : signal PQ BT.2020 → XYZ (Y en cd/m² / 100). Sert à comparer deux signaux HDR.</summary>
public sealed class IdealPqDisplay : IDisplayModel
{
    static readonly Mat3 P = Primaries.Rec2020.RgbToXyz();
    public Vec3 ToXyz(Vec3 rgb) => P * rgb.Map(v => Transfer.PqToNits(Math.Clamp(v, 0, 1)) / 100);
}
