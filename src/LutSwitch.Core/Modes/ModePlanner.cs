using LutSwitch.Core.Localization;

namespace LutSwitch.Core.Modes;

/// <summary>Les 5 modes d'application (ALLINONE_SPEC §2).</summary>
public enum AppMode
{
    /// <summary>Tout neutre (comparaison / dépannage).</summary>
    None,
    /// <summary>Base GPU seule (NVAPI) : Independent Flip conservé, 0 ms ajoutée.</summary>
    LatencyMin,
    /// <summary>Base GPU partout + LUT résiduelle dans DWM (bureau = LUT complète, jeux en flip natif). Défaut recommandé.</summary>
    Hybrid,
    /// <summary>LUT 3D complète dans DWM, base GPU neutre, composition forcée partout (+3 à 5 ms en jeu).</summary>
    DwmOnly,
    /// <summary>Hybride + composition forcée seulement pendant les jeux de la liste.</summary>
    PerGameRules,
}

public static class AppModes
{
    public static readonly AppMode[] All = { AppMode.LatencyMin, AppMode.Hybrid, AppMode.DwmOnly, AppMode.PerGameRules, AppMode.None };

    public static string Key(AppMode m) => m switch
    {
        AppMode.None => "none",
        AppMode.LatencyMin => "latency",
        AppMode.Hybrid => "hybrid",
        AppMode.DwmOnly => "dwm",
        AppMode.PerGameRules => "rules",
        _ => "none",
    };

    /// <summary>null/vide = comportement LutSwitch 1 (pas de mode v2).</summary>
    public static AppMode? Parse(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "none" or "aucune" => AppMode.None,
        "latency" or "latence" or "latencymin" => AppMode.LatencyMin,
        "hybrid" or "hybride" => AppMode.Hybrid,
        "dwm" or "dwmonly" => AppMode.DwmOnly,
        "rules" or "pergame" or "jeux" => AppMode.PerGameRules,
        _ => throw new FormatException(Loc.Pick($"mode inconnu « {s} » (none, latency, hybrid, dwm, rules)", $"unknown mode “{s}” (none, latency, hybrid, dwm, rules)")),
    };
}

/// <summary>Fichiers d'un profil : base GPU, LUT 3D complète, LUT résiduelle (base⁻¹ ∘ LUT), LUT HDR.</summary>
public sealed record ProfileAssets(string Id, string Name, string? NvBase, string? FullLut, string? ResidualLut, string? HdrLut);

/// <summary>LUT d'un écran dans DWM : coin haut-gauche du bureau (même clé que colordwm), SDR ou HDR.</summary>
/// <summary>Jeux sur l'écran de la LUT : réglage global du mode (écran piloté), toujours composés, ou bureau seulement.</summary>
public enum ScreenComposition { Global, Force, Desk }

public sealed record DwmLutAssignment(int Left, int Top, bool Hdr, string CubePath, ScreenComposition Comp = ScreenComposition.Global)
{
    public string StagedName => $"{Left}_{Top}{(Hdr ? "_hdr" : "")}{Comp switch { ScreenComposition.Force => "_force", ScreenComposition.Desk => "_desk", _ => "" }}.cube";
}

public enum DwmLutKind { None, Full, Residual, Hdr }

/// <summary>Ce qu'on veut sur l'écran piloté (+ LUT inchangées des autres écrans).</summary>
public sealed record EnginePlan(
    AppMode Mode,
    string? NvBase,            // null = pipeline NVIDIA neutre
    DwmLutKind DwmKind,
    string? DwmLut,            // LUT de l'écran piloté dans DWM
    bool ForceComposition,
    IReadOnlyList<string> Notes)
{
    /// <summary>Base GPU + LUT 3D complète = double correction (interdit). Base + résidu = OK.</summary>
    public bool IsDoubleCorrection => NvBase != null && DwmKind == DwmLutKind.Full;

    /// <summary>Résumé affiché dans le menu, dans la langue de l'interface. Ne sert jamais de clé (voir <see cref="Describe"/>).</summary>
    public string Text => Loc.Lang != "en" ? Describe()
        : (NvBase != null ? $"GPU base {Path.GetFileName(NvBase)}" : "NVIDIA pipeline neutral") + " + " + DwmKind switch
        {
            DwmLutKind.Full => $"full 3D LUT in DWM ({Path.GetFileName(DwmLut)})",
            DwmLutKind.Residual => $"residual LUT in DWM ({Path.GetFileName(DwmLut)})",
            DwmLutKind.Hdr => $"HDR LUT in DWM ({Path.GetFileName(DwmLut)})",
            _ => "no DWM LUT",
        } + $"; {(ForceComposition ? "forced" : "native")} composition";

    /// <summary>Description pour le journal et la signature du plan : toujours en français (changer de langue ne réapplique rien).</summary>
    public string Describe()
    {
        var nv = NvBase != null ? $"base GPU {Path.GetFileName(NvBase)}" : "pipeline NVIDIA neutre";
        var dwm = DwmKind switch
        {
            DwmLutKind.None => "pas de LUT DWM",
            DwmLutKind.Full => $"LUT 3D complète dans DWM ({Path.GetFileName(DwmLut)})",
            DwmLutKind.Residual => $"LUT résiduelle dans DWM ({Path.GetFileName(DwmLut)})",
            DwmLutKind.Hdr => $"LUT HDR dans DWM ({Path.GetFileName(DwmLut)})",
            _ => "",
        };
        return $"{nv} + {dwm} ; composition {(ForceComposition ? "forcée" : "native (flips autorisés)")}";
    }
}

public sealed record PlanInput(AppMode Mode, bool Hdr, ProfileAssets? Profile, bool RuleGameRunning = false, string? RuleGame = null, bool HdrLut = true);

/// <summary>Décide quoi appliquer pour un mode — logique pure, testée sans matériel.</summary>
public static class ModePlanner
{
    public static EnginePlan Plan(PlanInput i)
    {
        var notes = new List<string>();
        var p = i.Profile;
        EnginePlan Make(string? nv, DwmLutKind k, string? lut, bool force)
        {
            if (k != DwmLutKind.None && lut == null) { k = DwmLutKind.None; }
            if (force && k == DwmLutKind.None)
            {
                // Le moteur DWM n'est chargé que s'il y a une LUT : sans LUT, rien à composer.
                force = false;
            }
            var plan = new EnginePlan(i.Mode, nv, k, lut, force, notes);
            if (plan.IsDoubleCorrection) throw new InvalidOperationException("double correction : base GPU + LUT 3D complète");
            return plan;
        }

        if (i.Mode == AppMode.None || p == null)
        {
            if (p == null && i.Mode != AppMode.None) notes.Add(Loc.Pick("aucun profil choisi : aucune correction", "no profile selected: no correction"));
            return Make(null, DwmLutKind.None, null, false);
        }

        bool ruleForce = i.Mode == AppMode.PerGameRules && i.RuleGameRunning;
        if (ruleForce) notes.Add(Loc.Pick($"jeu {i.RuleGame ?? "de la liste"} : composition forcée (+3 à 5 ms)", $"game {i.RuleGame ?? "in the list"}: composition forced (+3 to 5 ms)"));

        if (i.Hdr)
        {
            // Le pilote refuse la CSC en HDR : base GPU neutre ; correction éventuelle par LUT HDR dans DWM.
            notes.Add(Loc.Pick("HDR : base GPU désactivée", "HDR: GPU base off"));
            if (!i.HdrLut) { notes.Add(Loc.Pick("LUT HDR du bureau désactivée (choix) : HDR non corrigé", "desktop HDR LUT off (your choice): HDR not corrected")); return Make(null, DwmLutKind.None, null, false); }
            if (p.HdrLut == null) notes.Add(Loc.Pick("pas de LUT HDR pour ce profil : HDR non corrigé", "no HDR LUT for this profile: HDR not corrected"));
            bool force = i.Mode == AppMode.DwmOnly || ruleForce;
            return Make(null, p.HdrLut != null ? DwmLutKind.Hdr : DwmLutKind.None, p.HdrLut, force);
        }

        switch (i.Mode)
        {
            case AppMode.LatencyMin:
                if (p.NvBase == null) notes.Add(Loc.Pick("pas de base GPU pour ce profil : aucune correction en latence minimale", "no GPU base for this profile: no correction in Lowest latency"));
                return Make(p.NvBase, DwmLutKind.None, null, false);

            case AppMode.Hybrid:
            case AppMode.PerGameRules:
                if (p.NvBase == null)
                {
                    // Sans base, le « résidu » n'a pas de sens : on retombe sur la LUT complète dans DWM.
                    notes.Add(Loc.Pick("pas de base GPU : LUT complète dans DWM à la place du résidu (jeux en flip natif non corrigés)", "no GPU base: full LUT in DWM instead of the residual (games in native flip are not corrected)"));
                    return Make(null, DwmLutKind.Full, p.FullLut, ruleForce);
                }
                if (p.ResidualLut == null) notes.Add(Loc.Pick("pas de LUT résiduelle : bureau = base GPU seule", "no residual LUT: desktop = GPU base only"));
                return Make(p.NvBase, DwmLutKind.Residual, p.ResidualLut, ruleForce);

            case AppMode.DwmOnly:
                if (p.FullLut == null)
                {
                    notes.Add(Loc.Pick("pas de LUT 3D complète : base GPU seule", "no full 3D LUT: GPU base only"));
                    return Make(p.NvBase, DwmLutKind.None, null, false);
                }
                return Make(null, DwmLutKind.Full, p.FullLut, true);
        }
        return Make(null, DwmLutKind.None, null, false);
    }

    // ───────────── transition ─────────────

    public enum StepKind { DwmRemove, NvNeutral, NvApplyBase, DwmInject, DwmSetComposition }

    public sealed record Step(StepKind Kind, string? Detail = null)
    {
        public override string ToString() => Detail == null ? Kind.ToString() : $"{Kind} ({Detail})";
    }

    /// <summary>État DWM complet voulu : LUT de tous les écrans + composition.</summary>
    public sealed record DwmState(IReadOnlyList<DwmLutAssignment> Luts, bool ForceComposition)
    {
        public static readonly DwmState Empty = new(Array.Empty<DwmLutAssignment>(), false);
        public bool HasLuts => Luts.Count > 0;
        public bool SameLuts(DwmState o) =>
            Luts.Count == o.Luts.Count && Luts.OrderBy(l => l.StagedName).Zip(o.Luts.OrderBy(l => l.StagedName))
                .All(t => t.First.StagedName == t.Second.StagedName && PathEq(t.First.CubePath, t.Second.CubePath));
        static bool PathEq(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Étapes ordonnées pour passer de <paramref name="nvNow"/>/<paramref name="dwmNow"/> à la cible, sans jamais
    /// créer de double correction en cours de route : on retire d'abord (LUT DWM, base), puis on ajoute.
    /// </summary>
    public static List<Step> Transition(string? nvNow, DwmState dwmNow, string? nvTarget, DwmState dwmTarget)
    {
        var steps = new List<Step>();
        bool lutsChange = !dwmNow.SameLuts(dwmTarget);
        bool nvChange = !string.Equals(nvNow, nvTarget, StringComparison.OrdinalIgnoreCase);

        if (lutsChange && dwmNow.HasLuts) steps.Add(new(StepKind.DwmRemove));
        if (nvChange)
            steps.Add(nvTarget == null ? new(StepKind.NvNeutral) : new(StepKind.NvApplyBase, Path.GetFileName(nvTarget)));
        if (lutsChange && dwmTarget.HasLuts)
            steps.Add(new(StepKind.DwmInject, $"{dwmTarget.Luts.Count} LUT, composition {(dwmTarget.ForceComposition ? "forcée" : "native")}"));
        else if (!lutsChange && dwmTarget.HasLuts && dwmNow.ForceComposition != dwmTarget.ForceComposition)
            steps.Add(new(StepKind.DwmSetComposition, dwmTarget.ForceComposition ? "forcée" : "native"));
        return steps;
    }

    /// <summary>Vérifie qu'aucun état intermédiaire de la séquence n'est une double correction.</summary>
    public static bool IsSafe(string? nvNow, DwmLutKind kindNow, List<Step> steps, string? nvTarget, DwmLutKind kindTarget)
    {
        string? nv = nvNow;
        var kind = kindNow;
        foreach (var s in steps)
        {
            switch (s.Kind)
            {
                case StepKind.DwmRemove: kind = DwmLutKind.None; break;
                case StepKind.NvNeutral: nv = null; break;
                case StepKind.NvApplyBase: nv = nvTarget; break;
                case StepKind.DwmInject: kind = kindTarget; break;
            }
            if (nv != null && kind == DwmLutKind.Full) return false;
        }
        return true;
    }
}
