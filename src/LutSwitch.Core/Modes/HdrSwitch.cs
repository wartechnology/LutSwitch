namespace LutSwitch.Core.Modes;

/// <summary>Accès à l'écran pour la bascule HDR (réel : Displays + NVAPI + moteur ; test : simulation).</summary>
public interface IHdrSwitchTarget
{
    bool IsHdr();
    /// <summary>Allume / éteint le HDR Windows (DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE).</summary>
    void SetHdr(bool on);
    /// <summary>Base GPU encore programmée dans le pipeline NVIDIA (relecture NVAPI).</summary>
    bool BaseActive();
    /// <summary>Applique le plan du mode courant pour l'état HDR donné (base neutre + LUT HDR, ou base SDR + résidu…).</summary>
    void ApplyPlan(bool hdr);
}

public sealed record HdrSwitchResult(bool Ok, bool Hdr, string Message, IReadOnlyList<string> Steps);

/// <summary>
/// Bascule HDR propre (spec §3 HDR) : le pilote NVIDIA refuse de retirer la CSC une fois le HDR allumé, donc
/// SDR → HDR : neutraliser la base (et retirer le résidu SDR) PUIS vérifier la relecture PUIS allumer le HDR PUIS la LUT HDR ;
/// HDR → SDR : éteindre le HDR, attendre le SDR, réappliquer la base et le résidu.
/// Si la base ne se neutralise pas, on n'allume PAS le HDR (sinon elle resterait coincée).
/// </summary>
public static class HdrSwitch
{
    public static async Task<HdrSwitchResult> ToHdrAsync(IHdrSwitchTarget t, TimeSpan timeout, Func<TimeSpan, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var steps = new List<string>();
        if (t.IsHdr()) return new(true, true, "déjà en HDR", steps);
        t.ApplyPlan(hdr: true);                     // base neutre + DWM : LUT HDR (ou rien) — le SDR reste affiché un instant sans correction
        steps.Add("plan HDR appliqué en SDR (base neutralisée)");
        if (t.BaseActive())
        {
            t.ApplyPlan(hdr: false);
            steps.Add("base encore active : HDR NON allumé, plan SDR remis");
            return new(false, false, "la base GPU n'a pas pu être neutralisée : HDR non activé (elle resterait bloquée en HDR)", steps);
        }
        steps.Add("relecture : base neutre");
        t.SetHdr(true);
        steps.Add("HDR Windows allumé");
        if (!await WaitAsync(t, true, timeout, delay))
        {
            t.ApplyPlan(hdr: false);
            steps.Add("HDR non activé (écran ou Windows) : plan SDR remis");
            return new(false, false, "le HDR ne s'est pas activé (écran non compatible ou réglage Windows)", steps);
        }
        t.ApplyPlan(hdr: true);                     // LUT HDR réinjectée une fois le mode réellement HDR (le moteur DWM choisit SDR/HDR selon l'état)
        steps.Add("plan HDR confirmé");
        return new(true, true, "HDR activé, base GPU désactivée", steps);
    }

    public static async Task<HdrSwitchResult> ToSdrAsync(IHdrSwitchTarget t, TimeSpan timeout, Func<TimeSpan, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var steps = new List<string>();
        if (!t.IsHdr()) { t.ApplyPlan(hdr: false); return new(true, false, "déjà en SDR", new[] { "plan SDR réappliqué" }); }
        t.SetHdr(false);
        steps.Add("HDR Windows éteint");
        if (!await WaitAsync(t, false, timeout, delay))
        {
            steps.Add("toujours en HDR : rien réappliqué");
            return new(false, true, "le HDR ne s'est pas éteint", steps);
        }
        t.ApplyPlan(hdr: false);
        steps.Add("plan SDR appliqué (base + résidu)");
        return new(true, false, "SDR : base GPU réappliquée", steps);
    }

    static async Task<bool> WaitAsync(IHdrSwitchTarget t, bool hdr, TimeSpan timeout, Func<TimeSpan, Task> delay)
    {
        var step = TimeSpan.FromMilliseconds(250);
        for (var waited = TimeSpan.Zero; waited <= timeout; waited += step)
        {
            if (t.IsHdr() == hdr) return true;
            await delay(step);
        }
        return t.IsHdr() == hdr;
    }
}
