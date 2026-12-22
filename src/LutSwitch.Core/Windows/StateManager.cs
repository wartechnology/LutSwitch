using LutSwitch.Core.Localization;
using System.Text.Json;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core.Windows;

/// <summary>État d'un écran au premier lancement (pour « Tout restaurer » et pour information).</summary>
public sealed class DisplayBackup
{
    public string FriendlyName { get; set; } = "";
    public string? InitialCsc { get; set; }
    public bool InitialCscActive { get; set; }
    public string InitialColorMode { get; set; } = "";
    public bool TouchedByLutSwitch { get; set; }
    /// <summary>Tramage NVIDIA avant LutSwitch : « état,bits,mode » (codes NVAPI), null = pas encore lu.</summary>
    public string? InitialDither { get; set; }
    public bool DitherTouchedByLutSwitch { get; set; }
}

public sealed class SavedState
{
    public int Version { get; set; } = 2;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public Dictionary<string, DisplayBackup> Displays { get; set; } = new();
    public bool DwmLutRunningAtStart { get; set; }
    public bool DwmLutStoppedByLutSwitch { get; set; }
    public List<string> LegacyProfilesRemoved { get; set; } = new();
}

/// <summary>
/// Sauvegarde de l'état initial et remise à neutre. LutSwitch ne touche qu'à : la conversion couleur NVAPI des écrans
/// qu'il calibre, l'état HDR de l'écran (bascule SDR/HDR), DwmLutGUI (coupé/relancé), sa tâche de démarrage.
/// Le pipeline NVAPI ne survit pas forcément à un redémarrage : il n'y a rien d'écrit sur disque côté pilote.
/// </summary>
public sealed class StateManager
{
    readonly string _file;
    public SavedState State { get; private set; }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public StateManager(string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        _file = Path.Combine(backupDir, "etat-initial.json");
        // Archive l'ancienne sauvegarde de la version MHC2 (format différent), sans la supprimer.
        if (File.Exists(_file) && !File.ReadAllText(_file).Contains("\"Version\": 2"))
            File.Move(_file, Path.Combine(backupDir, $"etat-initial-mhc2-{DateTime.Now:yyyyMMdd-HHmmss}.json"));
        State = File.Exists(_file)
            ? JsonSerializer.Deserialize<SavedState>(File.ReadAllText(_file), Json) ?? new SavedState()
            : new SavedState();
    }

    public bool Exists => File.Exists(_file);

    public void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(State, Json));
        File.Move(tmp, _file, overwrite: true);
    }

    /// <summary>Enregistre l'état d'un écran la première fois qu'on le voit (n'écrase jamais).</summary>
    public void Remember(DisplayInfo d, bool dwmLutRunning)
    {
        bool first = !Exists;
        if (first) State.DwmLutRunningAtStart = dwmLutRunning;
        if (!State.Displays.ContainsKey(d.DevicePath))
        {
            var b = new DisplayBackup { FriendlyName = d.FriendlyName, InitialColorMode = Displays.GetColorState(d).Mode.ToString() };
            try
            {
                var csc = NvApi.Get(NvApi.DisplayIdFromGdiName(d.GdiName));
                b.InitialCsc = csc.ToString();
                b.InitialCscActive = csc.IsActive;
            }
            catch (Exception ex) { b.InitialCsc = "illisible : " + ex.Message; }
            State.Displays[d.DevicePath] = b;
            RememberDither(d, b);
            Save();
        }
        else
        {
            // sauvegarde antérieure au réglage du tramage : on l'ajoute une fois, sans toucher au reste
            if (State.Displays[d.DevicePath].InitialDither == null && RememberDither(d, State.Displays[d.DevicePath])) Save();
            else if (first) Save();
        }
    }

    static bool RememberDither(DisplayInfo d, DisplayBackup b)
    {
        try
        {
            var di = NvDither.Get(NvApi.DisplayIdFromGdiName(d.GdiName));
            b.InitialDither = $"{(int)di.State},{(int)di.Bits},{(int)di.Mode}";
            return true;
        }
        catch { return false; }   // écran non NVIDIA
    }

    public void MarkDitherTouched(DisplayInfo d)
    {
        if (State.Displays.TryGetValue(d.DevicePath, out var b) && !b.DitherTouchedByLutSwitch)
        {
            b.DitherTouchedByLutSwitch = true;
            Save();
        }
    }

    /// <summary>Remet le tramage d'origine sur les écrans dont LutSwitch l'a modifié.</summary>
    public List<string> RestoreDither(Action<string> log)
    {
        var errors = new List<string>();
        foreach (var d in Displays.GetActive())
        {
            if (!State.Displays.TryGetValue(d.DevicePath, out var b) || !b.DitherTouchedByLutSwitch || b.InitialDither == null) continue;
            try
            {
                var v = b.InitialDither.Split(',').Select(int.Parse).ToArray();
                var now = NvDither.Set(NvApi.DisplayIdFromGdiName(d.GdiName), (DitherState)v[0], (DitherBits)v[1], (DitherMode)v[2]);
                b.DitherTouchedByLutSwitch = false;
                Save();
                log(Loc.Pick($"{d.FriendlyName} : tramage d'origine remis ({now}).", $"{d.FriendlyName}: original dithering restored ({now})."));
            }
            catch (Exception ex) { errors.Add($"{d.FriendlyName} : {ex.Message}"); log(Loc.Pick($"{d.FriendlyName} : tramage : {ex.Message}", $"{d.FriendlyName}: dithering: {ex.Message}")); }
        }
        return errors;
    }

    public void MarkTouched(DisplayInfo d)
    {
        if (State.Displays.TryGetValue(d.DevicePath, out var b) && !b.TouchedByLutSwitch)
        {
            b.TouchedByLutSwitch = true;
            Save();
        }
    }

    /// <summary>Remet à neutre le pipeline NVAPI de tous les écrans NVIDIA calibrés par LutSwitch (ou de tous si <paramref name="all"/>).</summary>
    public List<string> NeutralizeAll(bool all, Action<string> log)
    {
        var errors = new List<string>();
        foreach (var d in Displays.GetActive())
        {
            if (!all && !(State.Displays.TryGetValue(d.DevicePath, out var b) && b.TouchedByLutSwitch)) continue;
            uint id;
            try { id = NvApi.DisplayIdFromGdiName(d.GdiName); }
            catch { continue; } // écran non NVIDIA
            try
            {
                if (!NvApi.Get(id).IsActive) { log($"{d.FriendlyName} : pipeline NVIDIA déjà neutre."); continue; }
                NvApi.Disable(id);
                log($"{d.FriendlyName} : pipeline NVIDIA remis à neutre.");
            }
            catch (Exception ex) { errors.Add($"{d.FriendlyName} : {ex.Message}"); log($"{d.FriendlyName} : {ex.Message}"); }
        }
        return errors;
    }
}

/// <summary>Profils ICC MHC2 installés par l'ancienne version de LutSwitch (« LutSwitch *.icm » dans le dossier couleur).</summary>
public static class LegacyMhc2
{
    public static List<string> FindInstalled()
    {
        try
        {
            return Directory.GetFiles(ColorProfiles.ColorDirectory, "LutSwitch*.ic?")
                .Select(Path.GetFileName).OfType<string>().ToList();
        }
        catch { return new(); }
    }

    /// <summary>Retire les associations éventuelles puis désinstalle (supprime) les fichiers. À n'appeler qu'après confirmation.</summary>
    public static List<string> Remove(IEnumerable<string> names, Action<string> log)
    {
        var errors = new List<string>();
        var displays = Displays.GetActive();
        foreach (var name in names)
        {
            foreach (var d in displays)
                foreach (var scope in new[] { ProfileScope.CurrentUser, ProfileScope.SystemWide })
                    foreach (var adv in new[] { false, true })
                    {
                        try { ColorProfiles.Dissociate(d, scope, name, adv); log($"  association retirée : {name} / {d.FriendlyName} / {scope} / {(adv ? "avancée" : "SDR")}"); }
                        catch { /* pas associé */ }
                    }
            try { ColorProfiles.Uninstall(name); log($"  désinstallé : {name}"); }
            catch (Exception ex) { errors.Add($"{name} : {ex.Message}"); log($"  échec : {name} : {ex.Message}"); }
        }
        return errors;
    }
}
