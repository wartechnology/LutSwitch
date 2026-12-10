using LutSwitch.Core.Fit;
using LutSwitch.Core.Windows;

namespace LutSwitch.Core.Nvidia;

/// <summary>Application / remise à neutre sur un écran Windows, avec le contournement de l'erreur -104 des pilotes R616+.</summary>
public static class NvPipeline
{
    public static uint DisplayId(DisplayInfo d) => NvApi.DisplayIdFromGdiName(d.GdiName);

    public static bool IsNvidia(DisplayInfo d)
    {
        try { _ = DisplayId(d); return true; } catch { return false; }
    }

    public static void Apply(DisplayInfo d, NvCalibration cal, Action<string>? log = null) =>
        WithWorkaround(d, id => cal.ApplyTo(id), log);

    public static void Neutral(DisplayInfo d, Action<string>? log = null) =>
        WithWorkaround(d, NvApi.Disable, log);

    /// <summary>Applique une base GPU (.nvbase) puis relit l'état pour vérifier qu'elle est vraiment active.</summary>
    public static BaseCheck ApplyBase(DisplayInfo d, NvBase b, Action<string>? log = null)
    {
        var problems = b.Validate();
        if (problems.Count > 0) throw new InvalidDataException($"{b} : {string.Join(" ; ", problems)}");
        WithWorkaround(d, b.ApplyTo, log);
        return Verify(d, b);
    }

    public static CscState State(DisplayInfo d) => NvApi.Get(DisplayId(d));

    /// <summary>
    /// Relit le pipeline (le pilote ne rend que la partie V1 : espaces + matrice) et compare à la base voulue.
    /// Piège vécu : novideo_srgb « Clamped » décoché → aucune correction sans qu'on s'en rende compte.
    /// </summary>
    public static BaseCheck Verify(DisplayInfo d, NvBase expected) => BaseCheck.Compare(State(d), expected);

    /// <summary>
    /// 1) appel direct ; 2) en cas de -104 : fenêtre-swapchain invisible sur l'écran (composition forcée) puis nouvelles tentatives.
    /// Dans tous les cas un « nudge » après coup pour que la conversion prenne effet (comme msovideo_srgb).
    /// </summary>
    static void WithWorkaround(DisplayInfo d, Action<uint> set, Action<string>? log)
    {
        uint id = DisplayId(d);
        try
        {
            set(id);
            using var after = FlipNudge.Create(d);
            Thread.Sleep(50);
            after?.Present();
            return;
        }
        catch (NvApiException ex) when (ex.Status == -104)
        {
            log?.Invoke($"{d.FriendlyName} : NVAPI -104, nouvelle tentative avec composition forcée…");
        }

        using var nudge = FlipNudge.Create(d);
        if (nudge == null) log?.Invoke("  (fenêtre de contournement impossible à créer)");
        NvApiException? last = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            nudge?.Present();
            Thread.Sleep(60 + attempt * 60);
            try
            {
                set(id);
                nudge?.Present();
                Thread.Sleep(50);
                log?.Invoke($"  réussi à la tentative {attempt + 1}.");
                return;
            }
            catch (NvApiException ex) when (ex.Status == -104) { last = ex; }
        }
        throw last!;
    }
}
