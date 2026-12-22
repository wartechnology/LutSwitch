using System.Windows.Markup;
using LutSwitch.Core;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Wizard;

namespace LutSwitch.App;

/// <summary>État affiché sur l'accueil (instantané fourni par l'application tray).</summary>
public sealed record HostStatus(string Display, AppMode? Mode, string? Profile, BaseCheck? Base, string? Dwm, bool Hdr, bool Busy)
{
    public static HostStatus Empty => new(Loc.T("common.unknown"), null, null, null, null, false, false);
}

/// <summary>Tout ce qu'il faut pour lancer l'assistant sur le profil actif.</summary>
public sealed record WizardSetup(CalibrationWizard Wizard, ColorTarget Target, string OutputDir, string? Icc, NvBase? CurrentBase, string? Lut, ProfileDef Profile)
{
    /// <summary>Écran calibré quand ce n'est pas l'écran piloté (nom), sinon null.</summary>
    public string? Screen { get; init; }
    /// <summary>Faux pour un écran hors carte NVIDIA : profil + LUT DWM seulement, pas de base GPU.</summary>
    public bool Nvidia { get; init; } = true;
    /// <summary>Libère la fenêtre de mires et rend la main à la réconciliation du tray (à disposer à la fin de l'assistant).</summary>
    public IDisposable? Lease { get; init; }
}

/// <summary>Un écran actif : nom, nom GDI, écran piloté (pipeline NVIDIA) ou non, LUT que DwmLutGUI lui donne.</summary>
public sealed record ScreenInfo(string Name, string Gdi, bool Piloted, string? GuiSdrLut, string? GuiHdrLut, bool Nvidia = false, string? PnpId = null);

/// <summary>Résultat d'un test de latence (PresentMon) — rempli à l'étape 7.</summary>
public sealed record LatencyReport(string Summary, bool IndependentFlip, string? CsvPath, LutSwitch.Core.Games.LatencyStats? Stats = null);

/// <summary>
/// Ce que la fenêtre demande à l'application (le tray LutSwitch) : état, changement de mode, assistant, vérification, jeux.
/// La fenêtre ne touche jamais au système directement.
/// </summary>
public interface IAppHost
{
    /// <summary>Annulation demandée hors de la fenêtre (Échap pendant une mesure, menu du tray).</summary>
    event Action? CancelRequested;
    Settings Settings { get; }
    HostStatus Status { get; }
    event EventHandler? StatusChanged;

    Task SelectModeAsync(AppMode? mode);
    /// <summary>« Tout restaurer » (l'hôte demande lui-même confirmation).</summary>
    void RestoreAll();
    void SaveSettings();
    /// <summary>Bilan de santé : état réel relu (GPU, moteur DWM, pilote, fichiers, âge de la calibration).</summary>
    Task<List<HealthItem>> CheckHealthAsync();
    /// <summary>Fichiers du profil ou d'un écran changés : tout est réappliqué à la prochaine réconciliation.</summary>
    void Reapply();
    /// <summary>Écrans actifs (onglet Avancé : mode de correction par écran).</summary>
    IReadOnlyList<ScreenInfo> Screens();
    /// <summary>Passe en HDR (profil HDR) ou revient en SDR (dernier profil SDR), avec la bascule propre. Renvoie le message.</summary>
    Task<string> ToggleHdrAsync();

    /// <summary>
    /// Prépare l'assistant (écran, sonde, fenêtre de mires, NVAPI) et suspend la réconciliation du tray jusqu'à la libération du bail ;
    /// lève InvalidOperationException avec un message lisible.
    /// </summary>
    /// <param name="screen">Nom d'un autre écran à calibrer ; null = écran piloté.</param>
    /// <param name="profileId">Cible (profil SDR) à calibrer ; null = profil actif.</param>
    Task<WizardSetup> CreateWizardAsync(string? screen = null, string? reuseTi3 = null, string? profileId = null);
    /// <summary>Mesures complètes récentes de cet écran (null = écran piloté), réutilisables.</summary>
    LutSwitch.Core.Wizard.ProfilingReuse.Found? PreviousMeasure(string? screen);
    /// <summary>Après l'assistant : profil mis à jour, mode réappliqué.</summary>
    void WizardCommitted(WizardOutcome o);

    Task<VerifyResult> VerifyAsync(bool full, IProgress<MeasureProgress>? progress, CancellationToken ct);
    /// <summary>
    /// Vérification finale de l'écran piloté dans chaque mode disponible pour le profil actif (Latence minimale, Hybride, DWM seul) :
    /// même série de mires à travers le vrai chemin de chaque mode ; rapport unique. Le mode en service est remis à la fin.
    /// </summary>
    /// <param name="profileId">Profil SDR à vérifier ; null = profil actif.</param>
    Task<ModeVerifyResult> VerifyModesAsync(string? profileId, IProgress<string> progress, CancellationToken ct);
    /// <summary>Affine à la sonde les gris de la LUT de cette calibration (et de sa base) ; renvoie la nouvelle calibration (non mise en service).</summary>
    Task<CalibrationRecord> RefineGraysAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct);
    /// <summary>Base GPU appliquée et mesurée à travers la carte ; regamma « carte » corrigée. Nouvelle calibration (même LUT).</summary>
    Task<CalibrationRecord> RefineBaseAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct);
    Task<LatencyReport> LatencyTestAsync(GameEntry game, CancellationToken ct);

    /// <summary>Copie un fichier (.cube, .nvbase, .chc, .ti3) dans le dossier inputs et le rattache au profil actif si c'est une base ou une LUT.</summary>
    string Import(string path);
    /// <summary>Exporte les fichiers du profil actif dans un dossier.</summary>
    string Export(string folder);
    void Open(string path);
    string? ArgyllBin();
}

/// <summary>Texte localisé en XAML : <c>{l:T tab.home}</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) => Key = key;
    [ConstructorArgument("key")] public string Key { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Key);
}

/// <summary>Résultat de la vérification par mode : un contrôle par mode mesuré, rapport écrit.</summary>
public sealed record ModeVerifyResult(IReadOnlyList<LutSwitch.Core.Measure.ModeCheck> Checks, string Report);
