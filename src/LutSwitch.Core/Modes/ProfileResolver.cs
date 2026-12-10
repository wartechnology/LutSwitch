using LutSwitch.Core.Fit;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Modes;

/// <summary>Trouve les fichiers d'un profil (base GPU, LUT complète, résidu, HDR) à partir de la configuration.</summary>
public static class ProfileResolver
{
    public static ProfileAssets Resolve(Settings s, ProfileDef d, string? hdrLutFallback = null, bool autoResidual = true)
    {
        string? F(string? file) => string.IsNullOrWhiteSpace(file) ? null : Existing(s.InputPath(file));
        string? nvbase = F(d.NvBase);
        if (nvbase == null && !d.IsHdr)
        {
            // LutSwitch 1 : calibration .nvcal.json générée → convertie en .nvbase (même contenu matériel).
            var cal = Path.Combine(s.OutputPath, d.FileName);
            if (File.Exists(cal))
            {
                var nb = Path.Combine(s.OutputPath, $"LutSwitch {d.Name}.nvbase");
                if (!File.Exists(nb) || File.GetLastWriteTimeUtc(nb) < File.GetLastWriteTimeUtc(cal))
                    NvBase.FromCalibration(NvCalibration.Load(cal)).Save(nb);
                nvbase = nb;
            }
        }
        if (nvbase != null && d.ShadowSmoothing > 0) nvbase = Smoothed(s, nvbase, d.ShadowSmoothing);
        var full = F(d.Lut3D) ?? F(d.ReferenceCube);
        var hdr = F(d.HdrLut) ?? (hdrLutFallback != null ? Existing(hdrLutFallback) : null);
        // Résidu fourni : seulement pour la base telle quelle (le lissage des ombres change la base, le résidu ne correspond plus).
        var residual = d.ShadowSmoothing > 0 ? null : F(d.ResidualLut);
        // Résidu automatique : depuis la LUT 3D du profil, ou depuis la LUT de référence seulement si la base en est issue
        // (LutSwitch 1). Une base choisie/optimisée par mesure (assistant) n'a rien à voir avec l'ancienne LUT de référence :
        // la combiner ramenait le bureau aux défauts de cette LUT (gamma faussé dans les ombres en Hybride).
        var residualSource = F(d.Lut3D) ?? (string.IsNullOrWhiteSpace(d.NvBase) ? F(d.ReferenceCube) : null);
        if (residual == null && nvbase != null && residualSource != null && autoResidual)
            residual = AutoResidual(s, d, nvbase, residualSource);
        return new ProfileAssets(d.Id, d.Name, nvbase, full, residual, hdr);
    }

    /// <summary>
    /// Copie aux ombres lissées de la base (option du profil), mise en cache dans le dossier de sortie et recalculée si la base
    /// est plus récente. La base d'origine n'est pas modifiée : remettre l'option à 0 la réapplique telle quelle.
    /// </summary>
    public static string Smoothed(Settings s, string nvbase, int level)
    {
        Directory.CreateDirectory(s.OutputPath);
        var outp = Path.Combine(s.OutputPath, $"{Path.GetFileNameWithoutExtension(nvbase)}.ombres-{level}.nvbase");
        if (!File.Exists(outp) || File.GetLastWriteTimeUtc(outp) < File.GetLastWriteTimeUtc(nvbase))
            ShadowSmoothing.Apply(NvBase.Load(nvbase), level).Save(outp);
        return outp;
    }

    /// <summary>
    /// Résidu calculé automatiquement (étape 5) quand un profil a une base GPU et une LUT complète mais pas de résidu :
    /// base + résidu = LUT sur le bureau, jamais base + LUT complète (double correction). Mis en cache dans le dossier de sortie,
    /// recalculé si la base ou la LUT est plus récente.
    /// </summary>
    public static string? AutoResidual(Settings s, ProfileDef d, string nvbase, string full)
    {
        try
        {
            // nom lié au contenu de la base et de la LUT : un résidu n'est jamais réutilisé pour une autre base
            var b = NvBase.Load(nvbase);
            var fi = new FileInfo(full);
            var key = $"{b.Hash()[..8]}-{(fi.Length ^ fi.LastWriteTimeUtc.Ticks) & 0xFFFFFF:x6}";
            var outp = Path.Combine(s.OutputPath, $"LutSwitch {d.Name} residuel {key}.cube");
            if (!File.Exists(outp))
            {
                Directory.CreateDirectory(s.OutputPath);
                Residual.Compute(b, Icc.CubeLut.Load(full)).Save(outp, $"residuel {d.Name}");
            }
            return Path.GetFullPath(outp);
        }
        catch { return null; }   // fichier illisible : le planificateur le signale (« pas de LUT résiduelle »)
    }

    static string? Existing(string p) => File.Exists(p) ? Path.GetFullPath(p) : null;
}
