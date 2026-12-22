using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LutSwitch.Core;

/// <summary>Configuration (lutswitch.json à côté de l'exe).</summary>
public sealed class Settings
{
    /// <summary>Sous-chaîne du nom ou du chemin de l'écran à piloter. Vide = choisi au premier lancement (écran principal NVIDIA).</summary>
    public string Display { get; set; } = "";
    public string InputsDir { get; set; } = "inputs";
    public string OutputDir { get; set; } = "profiles";
    /// <summary>
    /// Ancienne génération (LutSwitch 1, « Générer les calibrations ») : profil DisplayCAL (XYZLUT) de l'écran, dans inputs.
    /// Vide par défaut : l'assistant mesure son propre profil (ecran.icm) et n'en a pas besoin.
    /// </summary>
    public string DisplayIcc { get; set; } = "";
    /// <summary>Ancienne génération : LUT DwmLut SDR de référence (blanc et gris). Vide par défaut.</summary>
    public string SdrReferenceCube { get; set; } = "";
    /// <summary>Vrai si l'ancienne génération est configurée (ses deux fichiers existent dans inputs).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LegacyGeneration =>
        !string.IsNullOrWhiteSpace(DisplayIcc) && File.Exists(InputPath(DisplayIcc)) &&
        !string.IsNullOrWhiteSpace(SdrReferenceCube) && File.Exists(InputPath(SdrReferenceCube));
    /// <summary>Profil choisi (id), réappliqué au démarrage. Null = aucune correction.</summary>
    public string? ActiveProfile { get; set; }
    /// <summary>Dernier profil SDR utilisé : repris au retour du HDR.</summary>
    public string? LastSdrProfile { get; set; }
    /// <summary>
    /// Mode d'application LutSwitch 2 : "latency", "hybrid", "dwm", "rules", "none".
    /// null = comportement LutSwitch 1 (NVAPI en SDR, DwmLutGUI en HDR), inchangé tant qu'aucun mode n'est choisi.
    /// </summary>
    public string? Mode { get; set; } = "none";
    public DwmEngineSettings DwmEngine { get; set; } = new();
    /// <summary>Tramage NVIDIA de l'écran piloté, maintenu tant qu'une base GPU est appliquée. Null = ne pas y toucher.</summary>
    public DitherSettings? Dither { get; set; }
    public HdrSettings Hdr { get; set; } = new();
    public List<ProfileDef> Profiles { get; set; } = ProfileDef.Defaults();
    public HotkeySettings Hotkeys { get; set; } = new();
    public GameModeSettings GameMode { get; set; } = new();
    public List<GameEntry> Games { get; set; } = new();
    /// <summary>Langue de l'interface : "auto" (Windows), "fr" ou "en".</summary>
    public string Language { get; set; } = "auto";
    /// <summary>Apparence de la fenêtre : "auto" (comme Windows), "light" ou "dark".</summary>
    public string Theme { get; set; } = "auto";
    /// <summary>Dernier test de latence en jeu (affiché sur l'accueil).</summary>
    public LatencyRecord? LastLatency { get; set; }
    /// <summary>Pilote NVIDIA et build Windows vus au dernier bilan de santé réussi (détection des mises à jour).</summary>
    public string? SeenDriver { get; set; }
    public string? SeenWindows { get; set; }
    /// <summary>Dépôt GitHub « propriétaire/nom » consulté par « Vérifier les mises à jour » (sur demande uniquement). Vide = désactivé.</summary>
    public string? UpdateRepo { get; set; } = "wartechnology/LutSwitch";
    public CalibrationSettings Calibration { get; set; } = new();
    /// <summary>Dernière vérification mesurée (affichée sur l'accueil).</summary>
    public LastVerification? LastVerification { get; set; }
    /// <summary>Calibrations connues (onglet Calibrations), la plus récente en premier.</summary>
    public List<CalibrationRecord> Calibrations { get; set; } = new();
    /// <summary>Historique déjà initialisé (ce qui était en service + dossiers de l'assistant).</summary>
    public bool CalibrationsSeeded { get; set; }

    [JsonIgnore] public string BaseDir { get; private set; } = AppContext.BaseDirectory;
    [JsonIgnore] public string FilePath => Path.Combine(BaseDir, "lutswitch.json");

    public string ResolveDir(string dir)
    {
        if (Path.IsPathRooted(dir)) return dir;
        // À côté de l'exe, sinon en remontant (exe dans dist/ ou bin/…)
        var d = new DirectoryInfo(BaseDir);
        for (int i = 0; i < 6 && d != null; i++, d = d.Parent)
        {
            var cand = Path.Combine(d.FullName, dir);
            if (Directory.Exists(cand)) return cand;
        }
        return Path.Combine(BaseDir, dir);
    }

    public string InputPath(string file) => Path.IsPathRooted(file) ? file : Path.Combine(ResolveDir(InputsDir), file);
    [JsonIgnore] public string OutputPath => ResolveOutputDir();

    string ResolveOutputDir()
    {
        if (Path.IsPathRooted(OutputDir)) return OutputDir;
        // Les profils vont à côté du dossier inputs.
        var inputs = ResolveDir(InputsDir);
        var parent = Directory.Exists(inputs) ? Path.GetDirectoryName(inputs.TrimEnd('\\', '/'))! : BaseDir;
        return Path.Combine(parent, OutputDir);
    }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Settings LoadOrCreate(string? baseDir = null)
    {
        baseDir ??= AppContext.BaseDirectory;
        var path = Path.Combine(baseDir, "lutswitch.json");
        Settings s;
        if (File.Exists(path))
            s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings();
        else
            s = new Settings();
        s.BaseDir = baseDir;
        ProfileDef.AddMissingDefaults(s.Profiles);
        if (!File.Exists(path)) s.Save();
        return s;
    }

    public void Save()
    {
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>HDR : pas de NVAPI (le pilote la refuse en HDR) → LUT DwmLut v8 sur le bureau, coupée pendant les jeux.</summary>
public sealed class HdrSettings
{
    public string DwmLutPath { get; set; } = "";
    public string StartArguments { get; set; } = "-apply -minimize";
    public string StopArguments { get; set; } = "-disable -exit";
    public int TimeoutSeconds { get; set; } = 15;
    /// <summary>LutSwitch pilote DwmLutGUI : lancé en HDR bureau, coupé en SDR et pendant les jeux.</summary>
    public bool ManageDwmLut { get; set; }
    /// <summary>
    /// Modes LutSwitch 2 : en HDR, appliquer la LUT HDR de l'écran sur le bureau (moteur DWM de LutSwitch, composition native :
    /// les jeux plein écran en flip natif n'y passent pas). Non = HDR sans correction, aucun moteur DWM pour l'écran piloté.
    /// </summary>
    public bool DesktopLut { get; set; } = true;
    /// <summary>
    /// HDR allumé hors LutSwitch (Win+Alt+B, Paramètres, jeu) alors que la base GPU SDR était appliquée : le pilote NVIDIA la garde
    /// en HDR et refuse de la retirer (pic HDR plafonné, couleurs faussées). Oui = LutSwitch éteint le HDR, retire la base et rallume
    /// le HDR automatiquement (hors jeu). Non = simple avertissement.
    /// </summary>
    public bool ClearStuckBase { get; set; } = true;
}

/// <summary>Tramage NVIDIA (repris de novideo_srgb) : state on|off|default, bits 6|8|10, mode SpatialDynamic|SpatialStatic|SpatialDynamic2x2|SpatialStatic2x2|Temporal.</summary>
public sealed class DitherSettings
{
    public string State { get; set; } = "on";
    public int Bits { get; set; } = 10;
    public string Mode { get; set; } = "Temporal";
}

/// <summary>Moteur LUT 3D intégré dans DWM (lutswitch_dwm.dll), utilisé par les modes LutSwitch 2.</summary>
public sealed class DwmEngineSettings
{
    /// <summary>DLL à injecter ; vide = lutswitch_dwm.dll à côté de l'exe.</summary>
    public string? DllPath { get; set; }
    /// <summary>
    /// Reprendre les LUT des autres écrans déclarées dans le config.xml de DwmLutGUI. Désactivé par défaut : ce fichier peut
    /// lister des LUT que l'utilisateur n'utilise plus (constaté le 10/12/2026 : C49 et Elgato corrigés à tort).
    /// </summary>
    public bool KeepOtherMonitorsFromDwmLutGui { get; set; }
    /// <summary>LUT par écran, choisies explicitement (autres que l'écran piloté). Vide = aucun autre écran touché.</summary>
    public List<ScreenLut> Screens { get; set; } = new();
}

/// <summary>LUT 3D d'un écran pour le moteur DWM. <see cref="Display"/> : nom (ou partie du nom) de l'écran, ou nom GDI \\.\DISPLAYn.</summary>
public sealed class ScreenLut
{
    public string Display { get; set; } = "";
    /// <summary>
    /// Mode de correction de l'écran : « none » aucune, « desk » LUT DWM sur le bureau seulement (jeux en flip natif, 0 ms),
    /// « force » LUT DWM partout (jeux composés, +3 à 5 ms), « follow » LUT DWM qui suit le mode de l'écran piloté,
    /// « gpu » base GPU seule (écran NVIDIA, 0 ms en jeu), « hybrid » base GPU + LUT résiduelle sur le bureau.
    /// Absent = ancien comportement (suit le mode de l'écran piloté).
    /// Sans <see cref="SdrLut"/>/<see cref="HdrLut"/>, les LUT viennent du config.xml de DwmLutGUI pour cet écran.
    /// </summary>
    public string? Mode { get; set; } = "none";
    public string? SdrLut { get; set; }
    public string? HdrLut { get; set; }
    /// <summary>Base GPU (.nvbase) de l'écran pour « gpu » et « hybrid » (écrans NVIDIA seulement).</summary>
    public string? NvBase { get; set; }
    public static readonly string[] Modes = { "none", "desk", "force", "follow" };
    public static readonly string[] NvidiaModes = { "gpu", "hybrid" };
    [System.Text.Json.Serialization.JsonIgnore] public bool UsesBase => Mode is "gpu" or "hybrid";
    /// <summary>LUT résiduelle rangée à côté de la base (« base_residuel.cube »), écrite par l'optimisation.</summary>
    public static string ResidualPathFor(string nvBase) => Path.ChangeExtension(nvBase, null) + "_residuel.cube";
    [System.Text.Json.Serialization.JsonIgnore] public ScreenComposition Composition => Mode switch { "force" => ScreenComposition.Force, "desk" or "hybrid" => ScreenComposition.Desk, _ => ScreenComposition.Global };
    public bool Matches(string friendlyName, string gdiName) =>
        Display.Length > 0 && (friendlyName.Contains(Display, StringComparison.OrdinalIgnoreCase) || gdiName.Equals(Display, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Réglages de l'assistant de calibration et de la sonde (onglet Avancé).</summary>
public sealed class CalibrationSettings
{
    /// <summary>Dossier bin d'ArgyllCMS ; vide = recherche automatique (DisplayCAL, ARGYLL_BIN, PATH).</summary>
    public string? ArgyllBin { get; set; }
    /// <summary>Type d'écran : woled, qdoled, lcd, lcdwide.</summary>
    public string Technology { get; set; } = "";
    /// <summary>Correction spectrale de la sonde (.ccss / .ccmx).</summary>
    public string? Correction { get; set; }
    /// <summary>Type d'affichage Argyll (-y) ; vide = celui de la correction / défaut.</summary>
    public string DisplayType { get; set; } = "r";
    /// <summary>Attente après chaque changement de mire. Mesuré sur le LG WOLED : à 1 s les gris sont encore 2–3 % sous HCFR, à 3 s ils le rejoignent.</summary>
    public int SettleMs { get; set; } = 3000;
    public int Readings { get; set; } = 3;
    /// <summary>Lectures sur les mires sombres (&lt; 20 %) ; 0 = comme Readings.</summary>
    public int DarkReadings { get; set; } = 6;
    /// <summary>Arrêt après 2 lectures concordantes (Readings / DarkReadings = maximum) ; faux = toujours le maximum.</summary>
    public bool AdaptiveReadings { get; set; } = true;
    /// <summary>
    /// Base GPU optimisée pour le mode Hybride : chaque couleur de la LUT doit rester atteignable par base + résidu (bureau exact),
    /// au prix de couleurs moins justes avec la base seule (jeux, Latence minimale). Faux (défaut) : base la plus juste seule ;
    /// en Hybride, les couleurs hors de portée de la base sont alors légèrement écrêtées sur le bureau.
    /// </summary>
    public bool HybridBase { get; set; }
    /// <summary>Fin de l'assistant : vérification dans chaque mode, et correction automatique (gris / blanc) si un mode sort de la tolérance.</summary>
    public bool FinalModeCheck { get; set; } = true;
    /// <summary>Vérifier tous les modes disponibles (Latence, Hybride, DWM seul) ; faux = seulement le mode en service.</summary>
    public bool VerifyAllModes { get; set; } = true;
    public double WindowPercent { get; set; } = 10;
    /// <summary>Fond des mires : « black » (défaut, pas d'ABL sur OLED), « apl » (APL constant), « gray:0.1 ».</summary>
    public string Background { get; set; } = "black";
    /// <summary>spotread lancé une fois par mesure (≈ 1–2 s par lecture au lieu de ≈ 7 s) ; false = un lancement par lecture.</summary>
    public bool FastProbe { get; set; } = true;
    public int LutSize { get; set; } = 65;
    public double Damping { get; set; } = 0.7;
    public int MaxIterations { get; set; } = 6;
    public int ProfilingPatches { get; set; } = 1000;
    /// <summary>Calibration complète : gris et blanc de la LUT affinés à la sonde, puis repris dans la base GPU.</summary>
    public bool RefineGrays { get; set; } = true;
    /// <summary>Après l'affinage des gris : la base GPU est appliquée et mesurée à travers la carte, sa regamma corrigée si besoin.</summary>
    public bool RefineBase { get; set; } = true;
    /// <summary>Inutilisé (gardé pour les anciennes configurations) : l'écran de dispread est déduit de l'écran choisi (ArgyllDisplays).</summary>
    public int ArgyllDisplay { get; set; } = 1;
    /// <summary>Port de la sonde (-c).</summary>
    public int ProbePort { get; set; } = 1;
}

public sealed class LastVerification
{
    public DateTime Date { get; set; }
    public string Profile { get; set; } = "";
    public double GrayMean { get; set; }
    public double GrayMax { get; set; }
    public double ColorMean { get; set; }
    public double ColorMax { get; set; }
    public string? Report { get; set; }
    /// <summary>Correction mesurée (mode, profil, fichiers : <see cref="SignatureOf"/>) ; null = mesure d'une ancienne version.</summary>
    public string? Signature { get; set; }
    /// <summary>Paliers de gris hors tolérance et plus grand écart de luminance (0,19 = +19 %) avec son niveau (0..1).</summary>
    public int? BadSteps { get; set; }
    public double? WorstDeviation { get; set; }
    public double? WorstLevel { get; set; }
    /// <summary>Gris, blanc et couleurs dans les tolérances ; null = inconnu (ancienne version).</summary>
    public bool? Conform { get; set; }

    /// <summary>Ce qui change le résultat à l'écran : mode, profil, base, LUT, lissage. Règles par jeu = Hybride sur le bureau.</summary>
    public static string SignatureOf(Modes.AppMode? mode, ProfileDef p) =>
        string.Join("|", mode == null ? "v1" : Modes.AppModes.Key(mode == Modes.AppMode.PerGameRules ? Modes.AppMode.Hybrid : mode.Value), p.Id, p.NvBase, p.Lut3D, p.ShadowSmoothing);

    public static LastVerification Of(Measure.ScoreResult s, IEnumerable<Measure.StepCheck> steps, Modes.AppMode? mode, ProfileDef p, string? report)
    {
        var sum = Measure.StepSummary.Of(steps);
        return new LastVerification
        {
            Date = DateTime.Now, Profile = p.Name, Report = report, Signature = SignatureOf(mode, p),
            GrayMean = s.GrayStats.Mean, GrayMax = s.GrayStats.Max, ColorMean = s.PrimStats.Mean, ColorMax = s.PrimStats.Max,
            BadSteps = sum.Bad, WorstDeviation = sum.WorstDeviation, WorstLevel = sum.WorstLevel, Conform = Measure.ModeVerification.Conform(s, sum),
        };
    }
}

public sealed class GameModeSettings
{
    public bool Enabled { get; set; } = true;
    public int PollIntervalMs { get; set; } = 2000;
    /// <summary>Attente après la fermeture du jeu avant de rétablir (launchers qui relancent l'exe, etc.).</summary>
    public int RestoreDelaySeconds { get; set; } = 5;
    /// <summary>PresentMon (MIT, programme externe) pour le test de latence ; vide = tools\PresentMon*.exe ou PATH.</summary>
    public string? PresentMonPath { get; set; }
    public int LatencySeconds { get; set; } = 20;
}

/// <summary>Résultat résumé d'un test de latence PresentMon (null = valeur absente de la capture).</summary>
public sealed class LatencyRecord
{
    public string Game { get; set; } = "";
    public string Mode { get; set; } = "";
    public bool IndependentFlip { get; set; }
    public double? InputMs { get; set; }
    public double? P99Ms { get; set; }
    public double? Fps { get; set; }
    public DateTime Date { get; set; }
}

public sealed class GameEntry
{
    /// <summary>Nom de l'exécutable, ex. "cyberpunk2077.exe".</summary>
    public string Exe { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Profil SDR (id) à appliquer pendant le jeu si l'écran est en SDR. Null = garder le profil courant.</summary>
    public string? SdrProfile { get; set; }
    /// <summary>Mode « Règles par jeu » : composition forcée pendant ce jeu (LUT complète, +3 à 5 ms).</summary>
    public bool ForceComposition { get; set; }

    [JsonIgnore] public string ProcessName => System.IO.Path.GetFileNameWithoutExtension(Exe.Trim());
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Exe : $"{Name} ({Exe})";
}

public sealed class HotkeySettings
{
    /// <summary>Raccourci « Aucune correction ».</summary>
    public string? NoCorrection { get; set; }
    public string? NextProfile { get; set; } = "Ctrl+Alt+0";
    public string? ToggleGameMode { get; set; } = "Ctrl+Alt+F11";
    public string? AddForegroundGame { get; set; } = "Ctrl+Alt+F10";
}

public sealed class ProfileDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"sdr" (calibration NVAPI) ou "hdr" (HDR Windows + DwmLut sur le bureau).</summary>
    public string Kind { get; set; } = "sdr";
    /// <summary>SDR : "rec709", "native" (primaires réelles de la dalle, ≈ P3) ou "p3d65".</summary>
    public string Primaries { get; set; } = "rec709";
    /// <summary>Gamma cible = exposant de la degamma matérielle (vraie puissance).</summary>
    public double Gamma { get; set; } = 2.4;
    /// <summary>Courbe : "power" (γ pur, défaut) ou "srgb" (courbe sRGB, sRGB et Display P3).</summary>
    public string? Transfer { get; set; }
    /// <summary>
    /// Pied linéaire de la degamma, en code 8 bits (0 = vraie puissance pure). La regamma NVIDIA a 1024 points
    /// espacés en linéaire : en puissance pure, les codes 1-14 tombent entre ses deux premiers points (noirs écrasés).
    /// </summary>
    public double ShadowToe { get; set; } = 32;
    /// <summary>Si renseigné : on reproduit cette LUT 3D (DwmLut) au lieu d'une cible synthétique.</summary>
    public string? ReferenceCube { get; set; }
    public string? Hotkey { get; set; }
    /// <summary>LutSwitch 2 — base GPU (.nvbase). Vide = calibration générée (.nvcal.json) convertie.</summary>
    public string? NvBase { get; set; }
    /// <summary>
    /// Lissage des ombres de la base GPU contre le banding : 0 = désactivé (base telle quelle), 1 léger, 2 moyen, 3 fort.
    /// La base d'origine n'est jamais modifiée : une copie lissée est écrite dans le dossier de sortie et appliquée à sa place.
    /// </summary>
    public int ShadowSmoothing { get; set; }
    /// <summary>LutSwitch 2 — LUT 3D complète (.cube) pour le mode DWM seul. Vide = ReferenceCube.</summary>
    public string? Lut3D { get; set; }
    /// <summary>LutSwitch 2 — LUT résiduelle (base⁻¹ ∘ LUT) pour le mode Hybride.</summary>
    public string? ResidualLut { get; set; }
    /// <summary>LutSwitch 2 — LUT HDR (PQ) pour le bureau en HDR.</summary>
    public string? HdrLut { get; set; }

    [JsonIgnore] public bool IsHdr => Kind.Equals("hdr", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public string FileName => $"LutSwitch {Name}.nvcal.json";

    /// <summary>Cible colorimétrique du profil (assistant, vérification, affinage).</summary>
    public ColorTarget Target()
    {
        var pr = Primaries.ToLowerInvariant() switch
        {
            "rec709" or "srgb" => LutSwitch.Core.Color.Primaries.Rec709,
            "adobergb" => LutSwitch.Core.Color.Primaries.AdobeRgb,
            _ => LutSwitch.Core.Color.Primaries.P3D65,                 // "p3d65", "native"
        };
        bool srgb = string.Equals(Transfer, "srgb", StringComparison.OrdinalIgnoreCase);
        var label = Primaries.ToLowerInvariant() switch { "rec709" => "Rec709", "srgb" => "sRGB", "adobergb" => "Adobe RGB", _ => srgb ? "Display P3" : "P3" };
        return new ColorTarget(pr, srgb ? 2.2 : Gamma, srgb ? TransferKind.Srgb : TransferKind.Power,
            srgb ? label : FormattableString.Invariant($"{label} γ{Gamma:0.0}"));
    }
    [JsonIgnore] public string Description => $"LutSwitch {Name}";

    public static List<ProfileDef> Defaults() => new()
    {
        new() { Id = "sdr709-24", Name = "SDR Rec709 g2.4", Primaries = "rec709", Gamma = 2.4, ShadowToe = 32, Hotkey = "Ctrl+Alt+1" },
        new() { Id = "sdr709-26", Name = "SDR Rec709 g2.6", Primaries = "rec709", Gamma = 2.6, ShadowToe = 32, Hotkey = "Ctrl+Alt+2" },
        new() { Id = "sdrP3-24", Name = "SDR P3 g2.4", Primaries = "native", Gamma = 2.4, ShadowToe = 32, Hotkey = "Ctrl+Alt+3" },
        new() { Id = "sdrP3-26", Name = "SDR P3 g2.6", Primaries = "native", Gamma = 2.6, ShadowToe = 32, Hotkey = "Ctrl+Alt+4" },
        new() { Id = "sdr-srgb", Name = "SDR sRGB", Primaries = "srgb", Transfer = "srgb", Gamma = 2.2, ShadowToe = 0 },
        new() { Id = "sdr-dp3", Name = "SDR Display P3", Primaries = "p3d65", Transfer = "srgb", Gamma = 2.2, ShadowToe = 0 },
        new() { Id = "sdr-adobe", Name = "SDR Adobe RGB g2.2", Primaries = "adobergb", Gamma = 2.2, ShadowToe = 32 },
        new() { Id = "hdr-desktop", Name = "HDR bureau", Kind = "hdr", Hotkey = "Ctrl+Alt+5" },
    };

    /// <summary>Ajoute les profils par défaut absents d'une configuration plus ancienne (avant les profils HDR).</summary>
    public static void AddMissingDefaults(List<ProfileDef> list)
    {
        foreach (var d in Defaults().Where(d => !d.IsHdr && list.All(p => !p.Id.Equals(d.Id, StringComparison.OrdinalIgnoreCase))))
        {
            int hdr = list.FindIndex(p => p.IsHdr);
            list.Insert(hdr < 0 ? list.Count : hdr, d);
        }
    }
}
