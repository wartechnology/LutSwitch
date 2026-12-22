using LutSwitch.Core.Localization;
using LutSwitch.Core.Dwm;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Modes;

/// <summary>Pipeline NVIDIA de l'écran piloté.</summary>
public interface INvBackend
{
    BaseCheck ApplyBase(NvBase b);
    void Neutral();
    bool IsActive();
}

/// <summary>Moteur LUT 3D dans DWM.</summary>
public interface IDwmBackend
{
    bool? IsLoaded();
    void Inject(IReadOnlyList<DwmLutAssignment> luts, bool forceComposition);
    bool Remove();
    bool SetComposition(bool force);
}

/// <summary>
/// Exécute un <see cref="EnginePlan"/> : calcule la transition depuis l'état appliqué et la joue dans l'ordre sûr
/// (retraits avant ajouts → jamais de double correction). Mémorise l'état pour ne rien refaire inutilement.
/// </summary>
public sealed class ModeController
{
    readonly INvBackend _nv;
    readonly IDwmBackend _dwm;
    readonly Action<string> _log;

    public string? AppliedNvBase { get; private set; }
    public string? AppliedNvHash { get; private set; }
    public ModePlanner.DwmState AppliedDwm { get; private set; } = ModePlanner.DwmState.Empty;
    bool _adopted;
    public EnginePlan? AppliedPlan { get; private set; }
    public BaseCheck? LastCheck { get; private set; }

    public ModeController(INvBackend nv, IDwmBackend dwm, Action<string> log)
    {
        _nv = nv; _dwm = dwm; _log = log;
    }

    bool _nvUnknown;

    /// <summary>
    /// Oublie l'état appliqué (changement de mode ou d'affichage, mesure…) : tout sera réappliqué. Le pipeline NVIDIA devient
    /// « inconnu » (relu au prochain passage) ; <paramref name="nvUnknown"/> = false le déclare neutre (ex. effacé par le passage en HDR).
    /// </summary>
    public void Invalidate(bool nvUnknown = true) { AppliedNvBase = null; AppliedNvHash = null; AppliedPlan = null; _nvUnknown = nvUnknown; }

    public static ModePlanner.DwmState DwmTarget(EnginePlan plan, DwmLutAssignment? pilotedLut, IEnumerable<DwmLutAssignment> otherMonitors) =>
        new(otherMonitors.Concat(pilotedLut != null ? new[] { pilotedLut } : Array.Empty<DwmLutAssignment>()).ToList(), plan.ForceComposition);

    /// <summary>Applique le plan. Renvoie les étapes jouées.</summary>
    public List<ModePlanner.Step> Apply(EnginePlan plan, ModePlanner.DwmState dwmTarget, Func<string, NvBase> loadBase)
    {
        if (plan.IsDoubleCorrection) throw new InvalidOperationException(Loc.Pick("double correction refusée", "double correction refused"));
        NvBase? target = plan.NvBase != null ? loadBase(plan.NvBase) : null;
        var targetKey = target != null ? $"{plan.NvBase}|{target.Hash()}" : null;

        // Premier passage : un moteur DWM déjà chargé (session précédente du tray, qui l'y laisse en quittant) est repris
        // comme « LUT inconnues » : la transition le retire si aucune LUT n'est voulue, ou le remplace.
        if (!_adopted)
        {
            _adopted = true;
            if (!AppliedDwm.HasLuts && _dwm.IsLoaded() == true)
            {
                _log("Moteur DWM déjà chargé (session précédente) : repris pour être mis à jour.");
                AppliedDwm = new ModePlanner.DwmState(new[] { new DwmLutAssignment(int.MinValue, int.MinValue, false, "(session précédente)") }, false);
            }
        }

        // Base « appliquée » mais pipeline relu neutre (pilote réinitialisé, autre logiciel) → réappliquer.
        if (AppliedNvBase != null && !_nv.IsActive()) { _log("Pipeline NVIDIA relu neutre : réapplication de la base."); AppliedNvBase = null; }

        // État NVIDIA inconnu (après Invalidate) : une cible neutre doit neutraliser si une base est encore active
        // (sinon « Aucune correction » laissait l'ancienne base en place).
        var nvNow = AppliedNvBase;
        if (_nvUnknown)
        {
            _nvUnknown = false;
            if (targetKey != null || _nv.IsActive()) nvNow = "?inconnu";
        }
        var steps = ModePlanner.Transition(nvNow, AppliedDwm, targetKey, dwmTarget);
        foreach (var s in steps)
        {
            _log($"→ {s}");
            switch (s.Kind)
            {
                case ModePlanner.StepKind.DwmRemove:
                    if (!_dwm.Remove())
                    {
                        // Arrêt demandé (export DwmLutShutdown : LUT désactivées) mais DLL encore mappée par DWM : elle reste
                        // dormante jusqu'à la prochaine ouverture de session. On ne boucle pas sur un retrait impossible.
                        if (DwmIpc.QueryStatus(1500) is { LutCount: > 0 }) throw new InvalidOperationException(Loc.Pick("retrait du moteur DWM incomplet (LUT encore actives)", "DWM engine not fully removed (LUTs still active)"));
                        _log("  module DWM dormant (LUT désactivées) jusqu'à la prochaine ouverture de session.");
                    }
                    AppliedDwm = ModePlanner.DwmState.Empty;
                    break;
                case ModePlanner.StepKind.NvNeutral:
                    _nv.Neutral();
                    AppliedNvBase = null; AppliedNvHash = null; LastCheck = null;
                    break;
                case ModePlanner.StepKind.NvApplyBase:
                    LastCheck = _nv.ApplyBase(target!);
                    AppliedNvBase = targetKey; AppliedNvHash = target!.Hash();
                    _log($"  vérification : {LastCheck.Detail}");
                    break;
                case ModePlanner.StepKind.DwmInject:
                    _dwm.Inject(dwmTarget.Luts, dwmTarget.ForceComposition);
                    AppliedDwm = dwmTarget;
                    break;
                case ModePlanner.StepKind.DwmSetComposition:
                    if (!_dwm.SetComposition(dwmTarget.ForceComposition))
                    {
                        // Ancienne DLL ou pipe indisponible : ré-injection avec le fichier-drapeau.
                        _log("  IPC sans réponse : ré-injection avec la nouvelle composition.");
                        _dwm.Remove();
                        _dwm.Inject(dwmTarget.Luts, dwmTarget.ForceComposition);
                    }
                    AppliedDwm = dwmTarget;
                    break;
            }
        }
        AppliedPlan = plan;
        return steps;
    }
}
