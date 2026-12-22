using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using LutSwitch.Core;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Windows;
using Microsoft.Win32;

namespace LutSwitch;

/// <summary>
/// Icône de barre des tâches.
/// SDR : calibration dans le pipeline matériel NVIDIA (NVAPI : degamma → matrice → regamma), coût nul en jeu.
/// HDR : HDR Windows + LUT DwmLut v8 sur le bureau, DwmLutGUI coupé pendant les jeux listés.
/// L'état voulu (profil choisi, jeu en cours, mode de l'écran) est réconcilié toutes les 2 s.
/// </summary>
sealed partial class TrayApp : ApplicationContext
{
    Settings _cfg;
    readonly StateManager _state;
    readonly DwmLutController _dwm;
    readonly NotifyIcon _tray;
    readonly Hotkeys _hotkeys = new();
    readonly System.Windows.Forms.Timer _poll = new();
    readonly SemaphoreSlim _op = new(1, 1);
    readonly Icon _iconOn, _iconOff, _iconGame, _iconWarn;

    // état observé / appliqué
    DisplayInfo? _display;
    ColorMode _mode = ColorMode.Unknown;
    bool _cscActive;
    string? _appliedId;            // profil SDR programmé par LutSwitch dans le pipeline NVIDIA
    GameEntry? _game;              // jeu en cours (ou fermé depuis moins de RestoreDelaySeconds)
    DateTime? _gameGoneAt;
    bool _dwmRunning, _dwmStoppedForGame;
    DateTime _nvRetryAfter, _dwmRetryAfter;
    readonly HashSet<string> _warned = new();
    bool _busy, _exiting;

    public TrayApp(Settings cfg)
    {
        _cfg = cfg;
        _state = new StateManager(Path.Combine(cfg.BaseDir, "sauvegarde"));
        _dwm = new DwmLutController(() => _cfg.Hdr);
        _iconOn = MakeIcon(Color.FromArgb(255, 80, 80), Color.FromArgb(80, 200, 90), Color.FromArgb(70, 130, 255));
        _iconOff = MakeIcon(Color.Gray, Color.DarkGray, Color.DimGray);
        _iconGame = MakeIcon(Color.FromArgb(255, 160, 0), Color.FromArgb(255, 160, 0), Color.FromArgb(255, 160, 0));
        _iconWarn = MakeIcon(Color.FromArgb(220, 50, 50), Color.FromArgb(220, 50, 50), Color.FromArgb(220, 50, 50));

        _tray = new NotifyIcon { Visible = true, Icon = _iconOff, Text = "LutSwitch" };
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        _tray.DoubleClick += (_, _) => OpenWindow();
        BuildMenu();
        RegisterHotkeys();

        if (!NvApi.IsAvailable) Notify(Loc.Pick("NVAPI indisponible (pilote NVIDIA ?) : les profils SDR ne peuvent pas être appliqués.", "NVAPI unavailable (NVIDIA driver?): SDR profiles cannot be applied."), ToolTipIcon.Error);
        if (_cfg.Hdr.ManageDwmLut && !string.IsNullOrWhiteSpace(_cfg.Hdr.DwmLutPath) && !_dwm.Exists)
            Notify(Loc.Pick($"DwmLutGUI introuvable :\n{_cfg.Hdr.DwmLutPath}\nCorrigez « hdr.dwmLutPath » dans lutswitch.json.", $"DwmLutGUI not found:\n{_cfg.Hdr.DwmLutPath}\nCorrect “hdr.dwmLutPath” in lutswitch.json."), ToolTipIcon.Warning);

        try
        {
            if (Display() is { } d) _state.Remember(d, DwmLutController.IsRunning());
            Log.Info($"État initial : {Path.Combine(_cfg.BaseDir, "sauvegarde", "etat-initial.json")}");
        }
        catch (Exception ex) { Log.Error($"Sauvegarde de l'état initial : {ex.Message}"); }

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        _poll.Interval = Math.Max(500, _cfg.GameMode.PollIntervalMs);
        _poll.Tick += (_, _) => _ = ReconcileAsync();
        _poll.Start();
        _ = ReconcileAsync();
        var health = new System.Windows.Forms.Timer { Interval = 30000 };
        health.Tick += async (_, _) => { health.Stop(); health.Dispose(); await StartupHealthAsync(); };
        health.Start();
    }

    void OnDisplayChanged(object? sender, EventArgs e)
    {
        Log.Info("Changement de configuration d'affichage : réapplication.");
        _appliedId = null;
        _nvRetryAfter = DateTime.MinValue;
        _ = ReconcileAsync();
    }

    DisplayInfo? Display()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_cfg.Display)) return Displays.Find(_cfg.Display);
            // premier lancement : écran principal s'il est sur la carte NVIDIA, sinon le premier écran NVIDIA, sinon le principal
            var all = Displays.GetActive();
            var prim = Screen.PrimaryScreen?.DeviceName;
            bool Nv(DisplayInfo x) { try { return NvPipeline.IsNvidia(x); } catch { return false; } }
            bool Prim(DisplayInfo x) => x.GdiName.Equals(prim, StringComparison.OrdinalIgnoreCase);
            var pick = all.FirstOrDefault(x => Prim(x) && Nv(x)) ?? all.FirstOrDefault(Nv) ?? all.FirstOrDefault(Prim) ?? all.FirstOrDefault();
            if (pick == null) return null;
            _cfg.Display = string.IsNullOrWhiteSpace(pick.FriendlyName) ? pick.DevicePath : pick.FriendlyName;
            Log.Info($"Écran piloté choisi automatiquement : {_cfg.Display} ({pick.GdiName})");
            SaveConfig();
            return pick;
        }
        catch (Exception ex) { Log.Error($"Lecture des écrans : {ex.Message}"); return null; }
    }

    ProfileDef? Def(string? id) => id == null ? null : _cfg.Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    string CalPath(ProfileDef d) => Path.Combine(_cfg.OutputPath, d.FileName);
    /// <summary>Profil utilisable : calibration LutSwitch 1 générée, ou base GPU / LUT 3D (assistant, import) présentes.</summary>
    bool Generated(ProfileDef d) => d.IsHdr || File.Exists(CalPath(d))
        || V2Mode != null && (Has(d.NvBase) || Has(d.Lut3D));
    bool Has(string? f) => !string.IsNullOrWhiteSpace(f) && File.Exists(_cfg.InputPath(f));

    // ───────────────────────── réconciliation ─────────────────────────

    async Task ReconcileAsync()
    {
        if (_exiting || !await _op.WaitAsync(0)) return;
        try { await ReconcileCoreAsync(); }
        catch (Exception ex) { Log.Error($"Réconciliation : {ex}"); }
        finally { _op.Release(); UpdateTray(); }
    }

    async Task ReconcileCoreAsync()
    {
        DetectGame();
        _dwmRunning = DwmLutController.IsRunning();
        var d = _display = Display();
        if (d == null) { _mode = ColorMode.Unknown; return; }
        _mode = Displays.GetColorState(d).Mode;
        try { _cscActive = NvPipeline.State(d).IsActive; } catch { _cscActive = false; }

        // LutSwitch 2 : un mode d'application est choisi → moteurs unifiés (base GPU + moteur DWM intégré).
        if (V2Mode is { } v2) { await ReconcileV2Async(d, v2); return; }

        // ── DwmLut ──
        // HDR : actif si une correction est choisie et pas de jeu (LUT HDR bureau).
        // SDR : si DwmLutGUI a encore une LUT SDR pour cet écran → coupé (sinon double correction avec NVIDIA) ;
        //       sinon laissé tel quel (il peut servir à d'autres écrans), seulement coupé pendant les jeux.
        if (_cfg.Hdr.ManageDwmLut && _dwm.Exists && DateTime.Now >= _dwmRetryAfter)
        {
            bool? want;
            if (_mode == ColorMode.Hdr)
            {
                want = _cfg.ActiveProfile != null && _game == null;
                var mon = DwmLutConfig.For(_cfg.Hdr.DwmLutPath, d.DevicePath);
                if (mon?.HdrLut == null) WarnOnce("dwm-hdr", Loc.Pick($"Aucune LUT HDR configurée pour {d.FriendlyName} dans DwmLutGUI.", $"No HDR LUT set for {d.FriendlyName} in DwmLutGUI."));
                else if (_warned.Add("dwm-hdr-info")) Log.Info($"LUT HDR DwmLut de {d.FriendlyName} : {mon.HdrLut}");
            }
            else
            {
                var mon = DwmLutConfig.For(_cfg.Hdr.DwmLutPath, d.DevicePath);
                if (mon?.SdrLut != null)
                {
                    want = false;
                    WarnOnce("dwm-sdr", Loc.Pick(
                        $"DwmLutGUI applique encore une LUT SDR à {d.FriendlyName} ({Path.GetFileName(mon.SdrLut)}) : LutSwitch coupe donc DwmLut en SDR, " +
                        "ce qui coupe aussi les LUT des autres écrans. Retirez la LUT SDR de cet écran dans DwmLutGUI pour garder les autres.",
                        $"DwmLutGUI still applies an SDR LUT to {d.FriendlyName} ({Path.GetFileName(mon.SdrLut)}): LutSwitch therefore stops DwmLut in SDR, " +
                        "which also stops the LUTs of the other displays. Remove this display's SDR LUT in DwmLutGUI to keep the others."));
                }
                else want = _game != null ? false : _dwmStoppedForGame ? true : null;
            }
            if (want == true && !_dwmRunning)
            {
                if (await _dwm.StartAsync()) _dwmStoppedForGame = false;
                else { _dwmRetryAfter = DateTime.Now.AddSeconds(60); Notify(Loc.Pick("Impossible de lancer DwmLut. Voir le journal.", "Could not start DwmLut. See the log."), ToolTipIcon.Error); }
            }
            else if (want == false && _dwmRunning)
            {
                if (await _dwm.StopAsync())
                {
                    _dwmStoppedForGame = _game != null;
                    if (!_state.State.DwmLutStoppedByLutSwitch) { _state.State.DwmLutStoppedByLutSwitch = true; _state.Save(); }
                }
                else { _dwmRetryAfter = DateTime.Now.AddSeconds(60); Notify(Loc.Pick("DwmLut ne s'est pas fermé. Voir le journal.", "DwmLut did not close. See the log."), ToolTipIcon.Error); }
            }
            else if (want == null) _dwmStoppedForGame = false;
            _dwmRunning = DwmLutController.IsRunning();
        }

        // ── SDR : pipeline NVIDIA ──
        switch (_mode)
        {
            case ColorMode.Sdr:
            {
                var eff = Def(_game?.SdrProfile) ?? Def(_cfg.ActiveProfile);
                if (eff != null && !eff.IsHdr && File.Exists(CalPath(eff)))
                {
                    if ((_appliedId != eff.Id || !_cscActive) && DateTime.Now >= _nvRetryAfter)
                        await ApplyNvAsync(d, eff);
                }
                else if (_cscActive && (_appliedId != null || TouchedByUs(d)) && DateTime.Now >= _nvRetryAfter)
                {
                    await NeutralNvAsync(d);
                }
                break;
            }
            case ColorMode.Wcg:
                WarnOnce("acm", Loc.Pick("ACM (gestion automatique des couleurs) est actif sur l'écran : la calibration NVIDIA ne peut pas s'appliquer. Menu → Désactiver ACM.", "ACM (automatic colour management) is on for this display: the NVIDIA calibration cannot be applied. Menu → Turn off ACM."));
                break;
            case ColorMode.Hdr:
                if (_cscActive)
                    WarnOnce("hdr-csc", Loc.Pick(
                        "La calibration SDR NVIDIA est restée active alors que le HDR est allumé (le pilote refuse de la retirer en HDR). " +
                        "Passez en HDR avec Ctrl+Alt+5 : LutSwitch neutralise avant d'allumer le HDR.",
                        "The NVIDIA SDR calibration stayed active while HDR is on (the driver refuses to remove it in HDR). " +
                        "Turn HDR on with Ctrl+Alt+5: LutSwitch resets the pipeline before turning HDR on."));
                break;
        }
    }

    bool TouchedByUs(DisplayInfo d) => _state.State.Displays.TryGetValue(d.DevicePath, out var b) && b.TouchedByLutSwitch;

    async Task ApplyNvAsync(DisplayInfo d, ProfileDef def)
    {
        try
        {
            var cal = NvCalibration.Load(CalPath(def));
            _state.MarkTouched(d);
            await Task.Run(() => NvPipeline.Apply(d, cal, Log.Info));
            _appliedId = def.Id;
            _cscActive = true;
            _warned.Remove("nv-fail");
            Log.Info($"Appliqué : {cal}");
            if (_game?.SdrProfile == def.Id) Notify(Loc.Pick($"{def.Name} (jeu {_game.DisplayName})", $"{def.Name} (game {_game.DisplayName})"));
        }
        catch (Exception ex)
        {
            _nvRetryAfter = DateTime.Now.AddSeconds(30);
            Log.Error($"Application {def.Name} : {ex.Message}");
            WarnOnce("nv-fail", Loc.Pick($"Impossible d'appliquer {def.Name} : {ex.Message}\nNouvel essai automatique toutes les 30 s.", $"Could not apply {def.Name}: {ex.Message}\nRetrying every 30 s."), ToolTipIcon.Error);
        }
    }

    async Task NeutralNvAsync(DisplayInfo d)
    {
        try
        {
            await Task.Run(() => NvPipeline.Neutral(d, Log.Info));
            _appliedId = null;
            _cscActive = false;
            Log.Info(Loc.Pick($"{d.FriendlyName} : pipeline NVIDIA neutre.", $"{d.FriendlyName}: NVIDIA pipeline neutral."));
        }
        catch (Exception ex)
        {
            _nvRetryAfter = DateTime.Now.AddSeconds(30);
            Log.Error($"Remise à neutre : {ex.Message}");
            WarnOnce("nv-fail", Loc.Pick($"Remise à neutre impossible : {ex.Message}", $"Could not reset to neutral: {ex.Message}"), ToolTipIcon.Error);
        }
    }

    void DetectGame()
    {
        if (!_cfg.GameMode.Enabled || _cfg.Games.Count == 0) { EndGame(); return; }
        var byName = _cfg.Games.GroupBy(g => g.ProcessName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        GameEntry? found = null;
        foreach (var p in Process.GetProcesses())
            using (p)
                if (found == null && byName.TryGetValue(p.ProcessName, out var g)) found = g;

        if (found != null)
        {
            if (_game == null) Log.Info($"Jeu détecté : {found.DisplayName}");
            _game = found;
            _gameGoneAt = null;
        }
        else if (_game != null)
        {
            _gameGoneAt ??= DateTime.Now;
            if ((DateTime.Now - _gameGoneAt.Value).TotalSeconds >= _cfg.GameMode.RestoreDelaySeconds) EndGame();
        }
    }

    void EndGame()
    {
        if (_game == null) return;
        Log.Info($"Jeu fermé : {_game.DisplayName}");
        _game = null;
        _gameGoneAt = null;
    }

    // ───────────────────────── actions ─────────────────────────

    void Activate(ProfileDef def) => _ = ActivateAsync(def);

    /// <summary>Active un profil (et bascule le HDR Windows si besoin). Renvoie le message affiché.</summary>
    async Task<string> ActivateAsync(ProfileDef def)
    {
        string msg = "";
        if (!Generated(def)) { msg = Loc.Pick($"« {def.Name} » n'est pas encore généré : menu → Générer les profils.", $"“{def.Name}” has no correction yet: use “Calibrate my display”."); Notify(msg, ToolTipIcon.Warning); return msg; }
        await _op.WaitAsync();
        _busy = true; UpdateTray();
        try
        {
            var previous = Def(_cfg.ActiveProfile);
            _cfg.ActiveProfile = def.Id;
            if (!def.IsHdr) _cfg.LastSdrProfile = def.Id;
            SaveConfig();
            _warned.Clear();
            _nvRetryAfter = _dwmRetryAfter = DateTime.MinValue;
            var d = Display();
            if (d == null) { msg = Loc.Pick($"Écran « {_cfg.Display} » non détecté.", $"Display “{_cfg.Display}” not detected."); Notify(msg, ToolTipIcon.Warning); return msg; }
            var mode = Displays.GetColorState(d).Mode;

            if (V2Mode is { } v2 && def.IsHdr != (mode == ColorMode.Hdr))
            {
                // LutSwitch 2 : bascule propre (base neutralisée et relue avant le HDR, réappliquée au retour)
                var sdrDef = def.IsHdr ? (previous is { IsHdr: false } ? previous : Def(_cfg.LastSdrProfile)) : def;
                var hdrDef = def.IsHdr ? def : (previous is { IsHdr: true } ? previous : _cfg.Profiles.FirstOrDefault(p => p.IsHdr));
                var r = await SwitchHdrV2Async(d, v2, def.IsHdr, sdrDef, hdrDef);
                if (!r.Ok)
                {
                    _cfg.ActiveProfile = previous?.Id;
                    SaveConfig();
                    msg = Loc.Pick($"Échec : {r.Message}.", $"Failed: {r.Message}.");
                    Notify(msg, ToolTipIcon.Warning);
                    return msg;
                }
                msg = $"{def.Name} : {r.Message}";
                Notify(msg);
                return msg;
            }

            if (def.IsHdr && mode != ColorMode.Hdr)
            {
                // Le pilote refuse de retirer la calibration une fois en HDR : neutre d'abord.
                if (NvPipeline.State(d).IsActive) await Task.Run(() => NvPipeline.Neutral(d, Log.Info));
                _appliedId = null;
                Log.Info("Activation du HDR Windows.");
                Displays.SetAdvancedColor(d, true);
                if (!await WaitModeAsync(d, ColorMode.Hdr)) Notify(Loc.Pick("Le HDR ne s'est pas activé (écran non compatible ou réglage Windows).", "HDR did not turn on (display not compatible, or a Windows setting)."), ToolTipIcon.Warning);
            }
            else if (!def.IsHdr && mode == ColorMode.Hdr)
            {
                if (_cfg.Hdr.ManageDwmLut && DwmLutController.IsRunning()) await _dwm.StopAsync();
                Log.Info("Désactivation du HDR Windows.");
                Displays.SetAdvancedColor(d, false);
                await WaitModeAsync(d, ColorMode.Sdr);
                _appliedId = null;
            }
            else if (!def.IsHdr) _appliedId = null; // réapplication forcée
            msg = def.IsHdr ? Loc.Pick($"{def.Name} : HDR Windows + LUT DwmLut sur le bureau", $"{def.Name}: Windows HDR + DwmLut LUT on the desktop") : Loc.Pick($"{def.Name} : calibration NVIDIA", $"{def.Name}: NVIDIA calibration");
            Notify(msg);
        }
        catch (Exception ex) { Log.Error($"Activation {def.Name} : {ex}"); msg = Loc.Pick($"Échec : {ex.Message}", $"Failed: {ex.Message}"); Notify(msg, ToolTipIcon.Error); }
        finally { _busy = false; _op.Release(); }
        await ReconcileAsync();
        return msg;
    }

    /// <summary>Bouton HDR / SDR de la fenêtre : profil HDR, ou dernier profil SDR au retour.</summary>
    async Task<string> ToggleHdrAsync()
    {
        var d = Display() ?? throw new InvalidOperationException(Loc.Pick($"Écran « {_cfg.Display} » non détecté.", $"Display “{_cfg.Display}” not detected."));
        bool hdr = Displays.GetColorState(d).Mode == ColorMode.Hdr;
        var target = hdr
            ? Def(_cfg.LastSdrProfile) ?? _cfg.Profiles.FirstOrDefault(p => !p.IsHdr && Generated(p))
            : _cfg.Profiles.FirstOrDefault(p => p.IsHdr);
        if (target == null) throw new InvalidOperationException(hdr ? Loc.Pick("aucun profil SDR disponible", "no SDR profile available") : Loc.Pick("aucun profil HDR dans la configuration", "no HDR profile in the settings"));
        return await ActivateAsync(target);
    }

    static async Task<bool> WaitModeAsync(DisplayInfo d, ColorMode wanted)
    {
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            var m = Displays.GetColorState(Displays.Find(d.DevicePath) ?? d).Mode;
            if (m == wanted || (wanted == ColorMode.Sdr && m == ColorMode.Wcg)) { await Task.Delay(500); return true; }
        }
        return false;
    }

    async void NoCorrection()
    {
        _cfg.ActiveProfile = null;
        SaveConfig();
        _warned.Clear();
        _nvRetryAfter = _dwmRetryAfter = DateTime.MinValue;
        Notify(Loc.Pick("Aucune correction : pipeline NVIDIA neutre, DwmLut coupé.", "No correction: NVIDIA pipeline neutral, DWM LUTs off."));
        await ReconcileAsync();
    }

    void NextProfile()
    {
        bool hdr = _mode == ColorMode.Hdr;
        var list = _cfg.Profiles.Where(p => p.IsHdr == hdr && Generated(p)).ToList();
        if (list.Count == 0) { Notify(Loc.Pick("Aucun profil disponible pour ce mode.", "No profile available for this mode.")); return; }
        int i = list.FindIndex(p => p.Id == _cfg.ActiveProfile);
        Activate(list[(i + 1) % list.Count]);
    }

    async void ToggleHdrLut()
    {
        _cfg.Hdr.DesktopLut = !_cfg.Hdr.DesktopLut;
        SaveConfig();
        Notify(_cfg.Hdr.DesktopLut ? Loc.Pick("LUT HDR du bureau activée (appliquée en HDR).", "Desktop HDR LUT on (applied in HDR).") : Loc.Pick("LUT HDR du bureau désactivée : HDR sans correction.", "Desktop HDR LUT off: HDR without correction."));
        await ReconcileAsync();
    }

    async void DisableAcm()
    {
        var d = Display();
        if (d == null) return;
        try
        {
            Displays.SetAdvancedColor(d, false);
            await WaitModeAsync(d, ColorMode.Sdr);
            var m = Displays.GetColorState(d).Mode;
            Notify(m == ColorMode.Sdr ? Loc.Pick("ACM désactivé.", "ACM turned off.") : Loc.Pick("ACM toujours actif : désactivez « Gestion automatique des couleurs » dans Paramètres → Affichage.", "ACM still on: turn off “Automatically manage color for apps” in Settings → Display."), m == ColorMode.Sdr ? ToolTipIcon.Info : ToolTipIcon.Warning);
            _warned.Remove("acm");
            _appliedId = null;
        }
        catch (Exception ex) { Notify(Loc.Pick($"Échec : {ex.Message}", $"Failed: {ex.Message}"), ToolTipIcon.Error); }
        await ReconcileAsync();
    }

    async void RestoreAll()
    {
        var legacy = LegacyMhc2.FindInstalled();
        bool autostart = Autostart.IsEnabled();
        var text = Loc.Pick(
                   "Tout restaurer :\n" +
                   "• pipeline couleur NVIDIA remis à neutre sur tous les écrans NVIDIA ;\n" +
                   "• tramage NVIDIA remis comme avant LutSwitch (si LutSwitch l'a modifié) ;\n" +
                   "• moteur DWM intégré (lutswitch_dwm.dll) retiré de DWM s'il est chargé ;\n" +
                   "• DwmLutGUI relancé s'il tournait au premier lancement de LutSwitch ;\n" +
                   (autostart ? "• tâche de démarrage auto LutSwitch supprimée ;\n" : "") +
                   (legacy.Count > 0 ? $"• anciens profils MHC2 désinstallés : {string.Join(", ", legacy)} ;\n" : "") +
                   "• sélection remise sur « Aucune correction ».\n\n" +
                   "Le HDR/ACM de Windows et vos propres profils ne sont pas modifiés.\nContinuer ?",
                   "Restore everything:\n" +
                   "• NVIDIA colour pipeline reset to neutral on every NVIDIA display;\n" +
                   "• NVIDIA dithering back to what it was before LutSwitch (if LutSwitch changed it);\n" +
                   "• integrated DWM engine (lutswitch_dwm.dll) removed from DWM if loaded;\n" +
                   "• DwmLutGUI restarted if it was running when LutSwitch was first started;\n" +
                   (autostart ? "• LutSwitch startup task removed;\n" : "") +
                   (legacy.Count > 0 ? $"• old MHC2 profiles uninstalled: {string.Join(", ", legacy)};\n" : "") +
                   "• selection set to “No correction”.\n\n" +
                   "Windows HDR/ACM and your own profiles are not changed.\nContinue?");
        if (MessageBox.Show(DialogOwner(), text, Loc.Pick("LutSwitch — Tout restaurer", "LutSwitch — Restore everything"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        bool deleteFiles = MessageBox.Show(DialogOwner(), 
            Loc.Pick($"Supprimer aussi les fichiers générés par LutSwitch dans\n{_cfg.OutputPath}\n(calibrations .nvcal.json, LUT .cube équivalentes, rapport) ?\n\nNon = les garder.", $"Also delete the files LutSwitch 1 generated in\n{_cfg.OutputPath}\n(.nvcal.json calibrations, equivalent .cube LUTs, report)?\n\nNo = keep them."),
            Loc.Pick("LutSwitch — Tout restaurer", "LutSwitch — Restore everything"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        await _op.WaitAsync();
        var msgs = new List<string>();
        try
        {
            _cfg.ActiveProfile = null;
            SaveConfig();
            var errors = await Task.Run(() =>
            {
                var errs = new List<string>();
                foreach (var d in Displays.GetActive())
                {
                    if (!NvPipeline.IsNvidia(d)) continue;
                    try
                    {
                        if (NvPipeline.State(d).IsActive) { NvPipeline.Neutral(d, Log.Info); msgs.Add(Loc.Pick($"{d.FriendlyName} : pipeline NVIDIA neutre.", $"{d.FriendlyName}: NVIDIA pipeline neutral.")); }
                        else msgs.Add(Loc.Pick($"{d.FriendlyName} : déjà neutre.", $"{d.FriendlyName}: already neutral."));
                    }
                    catch (Exception ex) { errs.Add($"{d.FriendlyName} : {ex.Message}"); }
                }
                errs.AddRange(_state.RestoreDither(m => { Log.Info(m); msgs.Add(m); }));
                return errs;
            });
            _appliedId = null;
            if (await Task.Run(RemoveIntegratedDwmEngine) is { } dwmMsg) msgs.Add(dwmMsg);
            _ctl?.Invalidate(); _planSig = null;
            if (legacy.Count > 0) { errors.AddRange(LegacyMhc2.Remove(legacy, Log.Info)); msgs.Add(Loc.Pick("Anciens profils MHC2 désinstallés.", "Old MHC2 profiles uninstalled.")); }
            if (autostart) { if (Autostart.Disable()) msgs.Add(Loc.Pick("Démarrage auto supprimé.", "Start with Windows removed.")); else errors.Add(Loc.Pick("Suppression du démarrage auto échouée.", "Could not remove the startup task.")); }
            if (_state.State.DwmLutRunningAtStart && !DwmLutController.IsRunning() && _dwm.Exists)
            {
                if (await _dwm.StartAsync()) msgs.Add(Loc.Pick("DwmLutGUI relancé (il tournait au départ).", "DwmLutGUI restarted (it was running at the start).")); else errors.Add(Loc.Pick("DwmLutGUI n'a pas pu être relancé.", "DwmLutGUI could not be restarted."));
            }
            if (deleteFiles)
            {
                foreach (var f in Directory.Exists(_cfg.OutputPath) ? Directory.GetFiles(_cfg.OutputPath) : Array.Empty<string>())
                {
                    var n = Path.GetFileName(f);
                    if (n.EndsWith(".nvcal.json", StringComparison.OrdinalIgnoreCase) || n.EndsWith("(equivalent NVAPI).cube", StringComparison.OrdinalIgnoreCase) || n == "rapport.md")
                        try { File.Delete(f); } catch (Exception ex) { errors.Add($"{n} : {ex.Message}"); }
                }
                msgs.Add(Loc.Pick("Fichiers générés supprimés.", "Generated files deleted."));
            }
            foreach (var m in msgs) Log.Info($"Restauration : {m}");
            foreach (var e in errors) Log.Error($"Restauration : {e}");
            MessageBox.Show(DialogOwner(), string.Join("\n", msgs) + (errors.Count > 0 ? Loc.Pick("\n\nErreurs :\n", "\n\nErrors:\n") + string.Join("\n", errors) : ""),
                "LutSwitch", MessageBoxButtons.OK, errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex) { Log.Error(ex.ToString()); MessageBox.Show(DialogOwner(), Loc.Pick($"Échec : {ex.Message}", $"Failed: {ex.Message}"), "LutSwitch", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { _op.Release(); }
        await ReconcileAsync();
    }

    async void Generate()
    {
        if (_busy) return;
        _busy = true;
        UpdateTray();
        try
        {
            var cfg = _cfg;
            var res = await Task.Run(() => new Generator(cfg, Log.Info).Run(cfg.Profiles));
            var summary = string.Join("\n", res.Select(r =>
            {
                var all = r.Stats.First(s => s.Group == "TOUT");
                return Loc.Pick($"{r.Def.Name} : ΔE00 moy {all.Mean:0.00}, max {all.Max:0.00}", $"{r.Def.Name}: ΔE00 mean {all.Mean:0.00}, max {all.Max:0.00}");
            }));
            Notify(Loc.Pick("Calibrations générées (ΔE calculés, à valider à la sonde) :\n", "Calibrations generated (computed ΔE, to be checked with a probe):\n") + summary);
            _appliedId = null; // recharge la nouvelle version
        }
        catch (Exception ex)
        {
            Log.Error($"Génération : {ex}");
            Notify(Loc.Pick($"Échec de la génération : {ex.Message}", $"Generation failed: {ex.Message}"), ToolTipIcon.Error);
        }
        finally { _busy = false; }
        await ReconcileAsync();
    }

    void ToggleGameMode()
    {
        _cfg.GameMode.Enabled = !_cfg.GameMode.Enabled;
        SaveConfig();
        Notify(Loc.Pick($"Mode jeu auto {(_cfg.GameMode.Enabled ? "activé" : "désactivé")}.", $"Automatic game mode {(_cfg.GameMode.Enabled ? "on" : "off")}."));
        _ = ReconcileAsync();
    }

    void AddForegroundGame()
    {
        var exe = ForegroundExe();
        if (exe == null) { Notify(Loc.Pick("Aucune fenêtre au premier plan exploitable.", "No usable foreground window.")); return; }
        var name = Path.GetFileName(exe);
        var excluded = new[] { "explorer.exe", "LutSwitch.exe", "DwmLutGUI.exe", "ShellExperienceHost.exe", "SearchHost.exe" };
        if (excluded.Contains(name, StringComparer.OrdinalIgnoreCase)) { Notify(Loc.Pick($"{name} ignoré.", $"{name} ignored.")); return; }
        AddGame(name);
    }

    void AddGame(string exeName)
    {
        if (_cfg.Games.Any(g => g.Exe.Equals(exeName, StringComparison.OrdinalIgnoreCase))) { Notify(Loc.Pick($"{exeName} est déjà dans la liste.", $"{exeName} is already in the list.")); return; }
        _cfg.Games.Add(new GameEntry { Exe = exeName });
        SaveConfig();
        Log.Info($"Jeu ajouté : {exeName}");
        Notify(Loc.Pick($"{exeName} ajouté aux jeux surveillés.", $"{exeName} added to the game list."));
    }

    void RemoveGame(GameEntry g)
    {
        if (MessageBox.Show(DialogOwner(), Loc.Pick($"Retirer {g.DisplayName} des jeux surveillés ?", $"Remove {g.DisplayName} from the game list?"), "LutSwitch", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _cfg.Games.Remove(g);
        SaveConfig();
        Log.Info($"Jeu retiré : {g.Exe}");
    }

    void SetGameProfile(GameEntry g, string? profileId)
    {
        g.SdrProfile = profileId;
        SaveConfig();
        _ = ReconcileAsync();
    }

    void BrowseGame()
    {
        using var dlg = new System.Windows.Forms.OpenFileDialog { Filter = Loc.Pick("Exécutables (*.exe)|*.exe", "Programs (*.exe)|*.exe"), Title = Loc.Pick("Choisir l'exe du jeu", "Choose the game's exe") };
        if (dlg.ShowDialog() == DialogResult.OK) AddGame(Path.GetFileName(dlg.FileName));
    }

    void ReloadConfig()
    {
        try
        {
            _cfg = Settings.LoadOrCreate(_cfg.BaseDir);
            _poll.Interval = Math.Max(500, _cfg.GameMode.PollIntervalMs);
            RegisterHotkeys();
            _appliedId = null;
            Notify(Loc.Pick("Configuration rechargée.", "Settings reloaded."));
        }
        catch (Exception ex) { Notify(Loc.Pick($"Config invalide : {ex.Message}", $"Invalid settings file: {ex.Message}"), ToolTipIcon.Error); }
        _ = ReconcileAsync();
    }

    async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        _poll.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        await _op.WaitAsync();
        try
        {
            // DwmLut coupé à cause d'un jeu, ou voulu en HDR : on le rend (comme la V1).
            if (_cfg.Hdr.ManageDwmLut && ((_mode == ColorMode.Hdr && _cfg.ActiveProfile != null) || _dwmStoppedForGame) && !DwmLutController.IsRunning() && _dwm.Exists)
                await _dwm.StartAsync();
        }
        catch (Exception ex) { Log.Error(ex.ToString()); }
        _hotkeys.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    // ───────────────────────── UI ─────────────────────────

    static string ModeText(ColorMode m) => m switch
    {
        ColorMode.Hdr => "HDR",
        ColorMode.Wcg => "SDR + ACM",
        ColorMode.Sdr => "SDR",
        _ => Loc.Pick("mode inconnu", "unknown mode"),
    };

    string StatusText()
    {
        if (_display == null) return Loc.Pick($"écran « {_cfg.Display} » non détecté", $"display “{_cfg.Display}” not detected");
        if (V2StatusText() is { } v2) return v2 + (_busy ? Loc.Pick(" (opération en cours…)", " (working…)") : "");
        string corr = _mode switch
        {
            ColorMode.Hdr => _game != null ? Loc.Pick($"jeu {_game.DisplayName} : DwmLut coupé", $"game {_game.DisplayName}: DwmLut off") : _dwmRunning ? Loc.Pick("DwmLut v8 actif", "DwmLut on") : Loc.Pick("DwmLut coupé", "DwmLut off"),
            ColorMode.Sdr => _cscActive && Def(_appliedId) is { } a ? a.Name + (_game?.SdrProfile == a.Id ? Loc.Pick($" (jeu {_game.DisplayName})", $" (game {_game.DisplayName})") : "") : Loc.Pick("aucune correction", "no correction"),
            ColorMode.Wcg => Loc.Pick("ACM actif : calibration impossible", "ACM on: calibration not possible"),
            _ => "",
        };
        return $"{ModeText(_mode)} — {corr}" + (_busy ? Loc.Pick(" (opération en cours…)", " (working…)") : "");
    }

    void UpdateTray()
    {
        if (_exiting) return;
        bool corrected = V2Mode != null && _plan != null
            ? (_plan.NvBase != null && _cscActive) || _plan.DwmKind != Core.Modes.DwmLutKind.None
            : (_mode == ColorMode.Sdr && _cscActive) || (_mode == ColorMode.Hdr && _dwmRunning);
        _tray.Icon = _display == null || _mode == ColorMode.Wcg ? _iconWarn : _game != null ? _iconGame : corrected ? _iconOn : _iconOff;
        var t = "LutSwitch — " + StatusText();
        _tray.Text = t.Length > 127 ? t[..127] : t;
        RaiseStatus();
    }

    /// <summary>Sous-menu « Autres écrans » : mode de correction de chaque écran non piloté (mêmes choix que l'onglet Avancé).</summary>
    ToolStripMenuItem? BuildScreensMenu()
    {
        List<DisplayInfo> others;
        try { others = Displays.GetActive().Where(d => _display == null || !d.DevicePath.Equals(_display.DevicePath, StringComparison.OrdinalIgnoreCase)).ToList(); }
        catch { return null; }
        if (others.Count == 0) return null;
        var root = new ToolStripMenuItem(L("tray.screens"));
        foreach (var d in others)
        {
            var entry = _cfg.DwmEngine.Screens.FirstOrDefault(x => x.Matches(d.FriendlyName, d.GdiName));
            var current = entry?.Mode ?? (_cfg.DwmEngine.KeepOtherMonitorsFromDwmLutGui ? "follow" : "none");
            bool nv; try { nv = NvPipeline.IsNvidia(d); } catch { nv = false; }
            var item = new ToolStripMenuItem($"{d.FriendlyName} — {L("scr." + current)}");
            foreach (var mode in ScreenLut.Modes.Concat(nv ? ScreenLut.NvidiaModes : Array.Empty<string>()))
            {
                bool needsBase = mode is "gpu" or "hybrid";
                var key = mode; var dd = d;
                item.DropDownItems.Add(new ToolStripMenuItem(L("scr." + mode), null, (_, _) => SetScreenMode(dd, key))
                {
                    Checked = current == mode,
                    Enabled = !_busy && (!needsBase || !string.IsNullOrWhiteSpace(entry?.NvBase)),
                });
            }
            root.DropDownItems.Add(item);
        }
        return root;
    }

    void SetScreenMode(DisplayInfo d, string mode)
    {
        var entry = _cfg.DwmEngine.Screens.FirstOrDefault(x => x.Matches(d.FriendlyName, d.GdiName));
        if (entry == null) { entry = new ScreenLut { Display = d.FriendlyName }; _cfg.DwmEngine.Screens.Add(entry); }
        if (entry.Mode == mode) return;
        entry.Mode = mode;
        SaveConfig();
        Log.Info($"{d.FriendlyName} : mode « {mode} » (menu du tray)");
        _planSig = null;
        _ = ReconcileAsync();
        RaiseStatus();
    }

    void BuildMenu()
    {
        var m = _tray.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add(new ToolStripMenuItem((_display?.FriendlyName ?? _cfg.Display) + " — " + StatusText()) { Enabled = false });
        if (_busy) m.Items.Add(new ToolStripMenuItem(L("tray.cancelMeasure"), null, (_, _) => RequestMeasureCancel()) { Font = new Font(m.Font, FontStyle.Bold) });
        m.Items.Add(new ToolStripMenuItem(L("tray.open"), null, (_, _) => OpenWindow()) { Font = new Font(m.Font, FontStyle.Bold) });
        m.Items.Add(new ToolStripSeparator());

        foreach (var p in _cfg.Profiles)
        {
            bool ok = Generated(p);
            var label = p.Name + (p.IsHdr ? "  (HDR Windows + DwmLut)" : "") + (ok ? "" : Loc.Pick("  (non généré)", "  (not calibrated)"));
            var def = p;
            m.Items.Add(new ToolStripMenuItem(label, null, (_, _) => Activate(def))
            {
                Checked = _cfg.ActiveProfile == p.Id,
                Enabled = ok && !_busy,
                ShortcutKeyDisplayString = p.Hotkey,
            });
        }
        m.Items.Add(BuildModeMenu());
        m.Items.Add(new ToolStripMenuItem(L("tray.noCorrection"), null, (_, _) => NoCorrection())
        { Checked = _cfg.ActiveProfile == null, ShortcutKeyDisplayString = _cfg.Hotkeys.NoCorrection });
        if (_mode == ColorMode.Wcg)
            m.Items.Add(new ToolStripMenuItem(Loc.Pick("⚠ Désactiver ACM sur l'écran", "⚠ Turn off ACM on this display"), null, (_, _) => DisableAcm()));

        if (V2Mode != null)
        {
            m.Items.Add(new ToolStripMenuItem(L("tray.hdrLut"), null, (_, _) => ToggleHdrLut()) { Checked = _cfg.Hdr.DesktopLut });
            if (BuildScreensMenu() is { } screens) m.Items.Add(screens);
        }

        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem(L("tray.gameMode"), null, (_, _) => ToggleGameMode())
        { Checked = _cfg.GameMode.Enabled, ShortcutKeyDisplayString = _cfg.Hotkeys.ToggleGameMode });
        var games = new ToolStripMenuItem(Core.Localization.Loc.F("tray.games", _cfg.Games.Count));
        foreach (var g in _cfg.Games.OrderBy(g => g.Exe, StringComparer.OrdinalIgnoreCase))
        {
            var running = _game != null && g.ProcessName.Equals(_game.ProcessName, StringComparison.OrdinalIgnoreCase);
            var item = new ToolStripMenuItem(g.DisplayName + (running ? Loc.Pick("  ● en cours", "  ● running") : ""));
            var gg = g;
            item.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick("En SDR : garder le profil courant", "In SDR: keep the current profile"), null, (_, _) => SetGameProfile(gg, null)) { Checked = g.SdrProfile == null });
            foreach (var p in _cfg.Profiles.Where(p => !p.IsHdr))
            {
                var pid = p.Id;
                item.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick($"En SDR : {p.Name}", $"In SDR: {p.Name}"), null, (_, _) => SetGameProfile(gg, pid)) { Checked = g.SdrProfile == p.Id });
            }
            item.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick("Composition forcée pendant ce jeu (mode Règles par jeu, +3 à 5 ms)", "Force composition during this game (Per-game rules mode, +3 to 5 ms)"), null, (_, _) => ToggleGameComposition(gg)) { Checked = g.ForceComposition });
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick("Retirer…", "Remove…"), null, (_, _) => RemoveGame(gg)));
            games.DropDownItems.Add(item);
        }
        if (_cfg.Games.Count > 0) games.DropDownItems.Add(new ToolStripSeparator());
        games.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick("Ajouter un exe…", "Add an exe…"), null, (_, _) => BrowseGame()));
        games.DropDownItems.Add(new ToolStripMenuItem(Loc.Pick("Ajouter le jeu au premier plan : raccourci", "Add the foreground game: hotkey")) { Enabled = false, ShortcutKeyDisplayString = _cfg.Hotkeys.AddForegroundGame });
        m.Items.Add(games);

        m.Items.Add(new ToolStripSeparator());
        if (_cfg.LegacyGeneration)   // ancienne génération (LutSwitch 1) : seulement si ses fichiers sont configurés
            m.Items.Add(new ToolStripMenuItem(_busy ? Loc.Pick("Opération en cours…", "Working…") : Loc.Pick("Générer les calibrations", "Generate the calibrations"), null, (_, _) => Generate()) { Enabled = !_busy });
        var report = Path.Combine(_cfg.OutputPath, "rapport.md");
        m.Items.Add(new ToolStripMenuItem(Loc.Pick("Ouvrir le rapport ΔE", "Open the ΔE report"), null, (_, _) => Shell(report)) { Enabled = File.Exists(report) });
        m.Items.Add(new ToolStripMenuItem(Loc.Pick("Ouvrir le dossier des calibrations", "Open the calibrations folder"), null, (_, _) => Shell(_cfg.OutputPath)) { Enabled = Directory.Exists(_cfg.OutputPath) });
        m.Items.Add(new ToolStripMenuItem(L("tray.restore"), null, (_, _) => RestoreAll()));

        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem(L("tray.config"), null, (_, _) => Shell(_cfg.FilePath)));
        m.Items.Add(new ToolStripMenuItem(L("tray.reload"), null, (_, _) => ReloadConfig()));
        m.Items.Add(new ToolStripMenuItem(L("tray.log"), null, (_, _) => Shell(Log.FilePath)));
        m.Items.Add(new ToolStripMenuItem(L("tray.autostart"), null, (_, _) => ToggleAutostart()) { Checked = Autostart.IsEnabled() });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem(L("tray.exit"), null, (_, _) => Exit()));
    }

    static string L(string key) => Core.Localization.Loc.T(key);

    void ToggleAutostart()
    {
        bool ok = Autostart.IsEnabled() ? Autostart.Disable() : Autostart.Enable();
        if (!ok) Notify(Loc.Pick("Échec de la modification du démarrage auto. Voir le journal.", "Could not change the startup setting. See the log."), ToolTipIcon.Error);
    }

    void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var errors = new List<string?>();
        foreach (var p in _cfg.Profiles)
            if (!string.IsNullOrWhiteSpace(p.Hotkey)) { var def = p; errors.Add(_hotkeys.Register(p.Hotkey, () => Activate(def))); }
        var h = _cfg.Hotkeys;
        if (!string.IsNullOrWhiteSpace(h.NextProfile)) errors.Add(_hotkeys.Register(h.NextProfile, NextProfile));
        if (!string.IsNullOrWhiteSpace(h.NoCorrection)) errors.Add(_hotkeys.Register(h.NoCorrection, NoCorrection));
        if (!string.IsNullOrWhiteSpace(h.ToggleGameMode)) errors.Add(_hotkeys.Register(h.ToggleGameMode, ToggleGameMode));
        if (!string.IsNullOrWhiteSpace(h.AddForegroundGame)) errors.Add(_hotkeys.Register(h.AddForegroundGame, AddForegroundGame));
        var real = errors.Where(e => e != null).ToList();
        foreach (var e in real) Log.Warn(e!);
        if (real.Count > 0) Notify(string.Join("\n", real), ToolTipIcon.Warning);
    }

    void SaveConfig()
    {
        try { _cfg.Save(); }
        catch (Exception ex) { Log.Error($"Sauvegarde config : {ex.Message}"); Notify(Loc.Pick("Échec d'écriture de lutswitch.json", "Could not write lutswitch.json"), ToolTipIcon.Error); }
    }

    void WarnOnce(string key, string msg, ToolTipIcon icon = ToolTipIcon.Warning)
    {
        if (_warned.Add(key)) Notify(msg, icon);
    }

    void Notify(string msg, ToolTipIcon icon = ToolTipIcon.Info)
    {
        Log.Info($"[notif] {msg.Replace('\n', ' ')}");
        if (!_exiting) _tray.ShowBalloonTip(4000, "LutSwitch", msg, icon);
    }

    static void Shell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Log.Error($"Ouverture {path} : {ex.Message}"); }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    static string? ForegroundExe()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            try { return p.MainModule?.FileName; } catch { return p.ProcessName + ".exe"; }
        }
        catch { return null; }
    }

    static Icon MakeIcon(Color a, Color b, Color c)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var ba = new SolidBrush(a); using var bb = new SolidBrush(b); using var bc = new SolidBrush(c);
            g.FillEllipse(ba, 1, 1, 18, 18);
            g.FillEllipse(bb, 13, 1, 18, 18);
            g.FillEllipse(bc, 7, 12, 18, 18);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _poll.Dispose(); _hotkeys.Dispose(); _tray.Dispose(); }
        base.Dispose(disposing);
    }
}
