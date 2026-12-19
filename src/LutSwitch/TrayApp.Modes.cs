using LutSwitch.Core;
using LutSwitch.Core.Dwm;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Windows;

namespace LutSwitch;

/// <summary>
/// LutSwitch 2 : les 5 modes d'application (Latence minimale, Hybride, DWM seul, Règles par jeu, Aucune).
/// Actif seulement quand <see cref="Settings.Mode"/> est renseigné ; sinon le comportement LutSwitch 1 est inchangé.
/// </summary>
sealed partial class TrayApp
{
    ModeController? _ctl;
    NvDisplayBackend? _nvBackend;
    EnginePlan? _plan;
    string? _planSig;
    DateTime _v2RetryAfter;
    readonly Dictionary<string, (DateTime Stamp, NvBase Base)> _baseCache = new(StringComparer.OrdinalIgnoreCase);

    AppMode? V2Mode
    {
        get
        {
            try { return AppModes.Parse(_cfg.Mode); }
            catch (FormatException ex) { WarnOnce("mode", ex.Message); return null; }
        }
    }

    sealed class NvDisplayBackend : INvBackend
    {
        public DisplayInfo Display { get; set; }
        public NvDisplayBackend(DisplayInfo d) => Display = d;
        public BaseCheck ApplyBase(NvBase b) => NvPipeline.ApplyBase(Display, b, Log.Info);
        public void Neutral() => NvPipeline.Neutral(Display, Log.Info);
        public bool IsActive() { try { return NvPipeline.State(Display).IsActive; } catch { return false; } }
    }

    ModeController Controller(DisplayInfo d)
    {
        if (_ctl == null || _nvBackend == null)
        {
            _nvBackend = new NvDisplayBackend(d);
            var dll = string.IsNullOrWhiteSpace(_cfg.DwmEngine.DllPath) ? DwmEngine.DefaultSourceDll(AppContext.BaseDirectory) : _cfg.DwmEngine.DllPath!;
            _ctl = new ModeController(_nvBackend, new DwmEngine(dll, Log.Info), Log.Info);
        }
        _nvBackend.Display = d;
        return _ctl;
    }

    NvBase LoadBase(string key)
    {
        var path = key.Split('|')[0];
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_baseCache.TryGetValue(path, out var c) && c.Stamp == stamp) return c.Base;
        var b = NvBase.Load(path);
        _baseCache[path] = (stamp, b);
        return b;
    }

    /// <summary>
    /// LUT des autres écrans : uniquement celles choisies écran par écran (dwmEngine.screens), plus, si l'option est activée,
    /// celles du config.xml de DwmLutGUI. Par défaut aucun autre écran n'est touché.
    /// </summary>
    List<DwmLutAssignment> OtherMonitorLuts(DisplayInfo piloted)
    {
        var list = new List<DwmLutAssignment>();
        var lines = new List<string>();
        var gui = DwmLutConfig.Read(_cfg.Hdr.DwmLutPath);
        foreach (var d in Displays.GetActive())
        {
            if (d.DevicePath.Equals(piloted.DevicePath, StringComparison.OrdinalIgnoreCase)) continue;
            if (Displays.GetPosition(d) is not { } pos) continue;
            int before = list.Count;
            var (sdr, hdr, comp) = ScreenLuts(d, gui);
            if (sdr != null && File.Exists(sdr)) list.Add(new(pos.Left, pos.Top, false, sdr, comp));
            else if (sdr != null) WarnOnce("lut:" + sdr, $"{d.FriendlyName} : LUT introuvable ({sdr}).");
            if (hdr != null && File.Exists(hdr)) list.Add(new(pos.Left, pos.Top, true, hdr, comp));
            var compText = comp switch { ScreenComposition.Force => "jeux composés", ScreenComposition.Desk => "bureau seulement", _ => "suit l'écran piloté" };
            if (list.Count > before) lines.Add($"{d.FriendlyName} : LUT DWM {Path.GetFileName(sdr ?? "—")} / {Path.GetFileName(hdr ?? "—")} ({compText})");
        }
        // journal seulement quand la liste change (la réconciliation tourne toutes les 2 s)
        var summary = lines.Count == 0 ? "autres écrans : aucune LUT DWM" : string.Join(" ; ", lines);
        if (summary != _otherLutsLogged) { Log.Info(summary); _otherLutsLogged = summary; }
        return list;
    }
    string? _otherLutsLogged;

    /// <summary>LUT et composition d'un écran non piloté selon son réglage (dwmEngine.screens), ou l'ancienne case « LUT de DwmLutGUI ».</summary>
    (string? Sdr, string? Hdr, ScreenComposition Comp) ScreenLuts(DisplayInfo d, List<DwmLutMonitor> gui)
    {
        var s = _cfg.DwmEngine.Screens.FirstOrDefault(x => x.Matches(d.FriendlyName, d.GdiName));
        var mon = gui.FirstOrDefault(m => m.Path.Equals(d.DevicePath, StringComparison.OrdinalIgnoreCase));
        if (s?.Mode == "none") return (null, null, ScreenComposition.Global);
        if (s is { UsesBase: true })
        {
            // Base GPU sur l'écran : en SDR seulement le résidu (Hybride) sur le bureau ; en HDR la LUT HDR de l'écran s'il en a une.
            var customSdr = string.IsNullOrWhiteSpace(s.SdrLut) ? null : _cfg.InputPath(s.SdrLut);
            var hdrLut = string.IsNullOrWhiteSpace(s.HdrLut) ? mon?.HdrLut : _cfg.InputPath(s.HdrLut);
            string? residual = s.Mode == "hybrid" ? ResidualFor(d, s, customSdr ?? mon?.SdrLut) : null;
            return (residual, hdrLut, ScreenComposition.Desk);
        }
        if (s != null && (!string.IsNullOrWhiteSpace(s.SdrLut) || !string.IsNullOrWhiteSpace(s.HdrLut)))
            return (string.IsNullOrWhiteSpace(s.SdrLut) ? null : _cfg.InputPath(s.SdrLut),
                    string.IsNullOrWhiteSpace(s.HdrLut) ? null : _cfg.InputPath(s.HdrLut), s.Composition);
        if (s?.Mode is "desk" or "force" or "follow" || (s?.Mode == null && _cfg.DwmEngine.KeepOtherMonitorsFromDwmLutGui))
            return (mon?.SdrLut, mon?.HdrLut, s?.Composition ?? ScreenComposition.Global);
        return (null, null, ScreenComposition.Global);
    }

    /// <summary>LUT résiduelle d'un écran en Hybride : « base_residuel.cube » à côté de la base, calculée une fois depuis la LUT de l'écran si absente.</summary>
    string? ResidualFor(DisplayInfo d, ScreenLut s, string? sdrLut)
    {
        if (string.IsNullOrWhiteSpace(s.NvBase)) return null;
        var basePath = _cfg.InputPath(s.NvBase);
        var res = ScreenLut.ResidualPathFor(basePath);
        if (File.Exists(res) && File.GetLastWriteTimeUtc(res) >= File.GetLastWriteTimeUtc(basePath)) return res;
        if (sdrLut == null || !File.Exists(sdrLut) || !File.Exists(basePath)) { WarnOnce("res:" + basePath, $"{d.FriendlyName} : Hybride sans LUT de référence pour calculer le résidu ({Path.GetFileName(basePath)})."); return null; }
        try
        {
            Log.Info($"{d.FriendlyName} : calcul du résidu {Path.GetFileName(res)} (base {Path.GetFileName(basePath)} contre {Path.GetFileName(sdrLut)})");
            Core.Fit.Residual.Compute(NvBase.Load(basePath), LutSwitch.Core.Icc.CubeLut.Load(sdrLut)).Save(res, Path.GetFileNameWithoutExtension(res));
            return res;
        }
        catch (Exception ex) { WarnOnce("res:" + basePath, $"{d.FriendlyName} : résidu impossible ({ex.Message})."); return null; }
    }

    // ── Base GPU des autres écrans NVIDIA (modes « gpu » / « hybrid » par écran) ──
    readonly Dictionary<string, string?> _otherBase = new(StringComparer.OrdinalIgnoreCase); // écran → base appliquée (clé chemin|date)
    bool _otherBaseInit;

    /// <summary>Base visée pour chaque autre écran NVIDIA (null = pipeline neutre). En HDR le pilote refuse la base : null.</summary>
    List<(DisplayInfo D, string? Path, string? Key)> OtherBaseTargets(DisplayInfo piloted)
    {
        var list = new List<(DisplayInfo, string?, string?)>();
        foreach (var d in Displays.GetActive())
        {
            if (d.DevicePath.Equals(piloted.DevicePath, StringComparison.OrdinalIgnoreCase)) continue;
            bool nv; try { nv = NvPipeline.IsNvidia(d); } catch { nv = false; }
            if (!nv) continue;
            if (!_otherBaseInit)
                _otherBase[d.DevicePath] = _state.State.Displays.TryGetValue(d.DevicePath, out var bk) && bk.TouchedByLutSwitch ? "(session précédente)" : null;
            var s = _cfg.DwmEngine.Screens.FirstOrDefault(x => x.Matches(d.FriendlyName, d.GdiName));
            string? path = s is { UsesBase: true } && !string.IsNullOrWhiteSpace(s.NvBase) ? _cfg.InputPath(s.NvBase) : null;
            if (path != null && !File.Exists(path)) { WarnOnce("base:" + path, $"{d.FriendlyName} : base GPU introuvable ({path})."); path = null; }
            if (path != null && Displays.GetColorState(d).Mode != ColorMode.Sdr) path = null;
            list.Add((d, path, path == null ? null : $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}"));
        }
        _otherBaseInit = true;
        return list;
    }

    static bool BaseActive(DisplayInfo d) { try { return NvPipeline.State(d).IsActive; } catch { return false; } }

    /// <summary>Avant le moteur DWM : neutralise les bases qui ne sont plus voulues (jamais base + LUT complète en même temps).</summary>
    void NeutralizeOtherBases(List<(DisplayInfo D, string? Path, string? Key)> targets)
    {
        foreach (var (d, _, key) in targets)
        {
            if (!_otherBase.TryGetValue(d.DevicePath, out var applied) || applied == null || applied == key) continue;
            if (key == null && Displays.GetColorState(d).Mode == ColorMode.Sdr && BaseActive(d))
            {
                Log.Info($"{d.FriendlyName} : base GPU retirée");
                NvPipeline.Neutral(d, Log.Info);
            }
            _otherBase[d.DevicePath] = null;
        }
    }

    /// <summary>Après le moteur DWM : applique les bases voulues (ou réapplique une base perdue).</summary>
    void ApplyOtherBases(List<(DisplayInfo D, string? Path, string? Key)> targets)
    {
        foreach (var (d, path, key) in targets)
        {
            if (key == null) continue;
            _otherBase.TryGetValue(d.DevicePath, out var applied);
            if (applied == key && BaseActive(d)) continue;
            if (!_state.State.Displays.ContainsKey(d.DevicePath)) _state.Remember(d, _dwmRunning);
            _state.MarkTouched(d);
            Log.Info($"{d.FriendlyName} : base GPU {Path.GetFileName(path)}");
            var chk = NvPipeline.ApplyBase(d, LoadBase(path!), Log.Info);
            Log.Info($"  vérification {d.FriendlyName} : {chk.Detail}");
            _otherBase[d.DevicePath] = key;
        }
    }

    async Task ReconcileV2Async(DisplayInfo d, AppMode mode)
    {
        if (_mode == ColorMode.Wcg)
        {
            WarnOnce("acm", "ACM (gestion automatique des couleurs) est actif sur l'écran : la base GPU ne peut pas s'appliquer. Menu → Désactiver ACM.");
            return;
        }
        if (DateTime.Now < _v2RetryAfter) return;

        // HDR allumé hors LutSwitch (Win+Alt+B, Paramètres, jeu) alors que la base GPU était appliquée : le pilote la garde
        // en HDR et refuse de la retirer (-104) → image et pic HDR faussés (pic plafonné). Seul remède : HDR éteint, base retirée, HDR rallumé.
        if (_mode == ColorMode.Hdr && _cscActive)
        {
            if (!_cfg.Hdr.ClearStuckBase || _game != null)
            {
                WarnOnce("hdr-stuck", $"{d.FriendlyName} : la base GPU SDR est restée active en HDR (HDR allumé hors LutSwitch) : pic et couleurs HDR faussés. " +
                    "Éteins puis rallume le HDR avec LutSwitch (raccourci du profil HDR), ou active « HDR : retirer la base restée active » dans Réglages.");
                return;
            }
            if (DateTime.Now < _stuckRetryAfter) return;
            _stuckRetryAfter = DateTime.Now.AddMinutes(2);
            var err = await ClearStuckBaseAsync(d);
            if (err != null) { WarnOnce("hdr-stuck-fail", $"{d.FriendlyName} : base GPU restée active en HDR, retrait impossible ({err}).", ToolTipIcon.Error); return; }
            _warned.Remove("hdr-stuck-fail");
            Notify($"{d.FriendlyName} : HDR allumé hors LutSwitch avec la base GPU active : HDR éteint, base retirée, HDR rallumé (rien n'est appliqué en HDR).");
            _cscActive = false;
            _mode = Displays.GetColorState(d).Mode;
            _planSig = null;
        }

        var ctl = Controller(d);
        var def = _mode == ColorMode.Hdr
            ? Def(_cfg.ActiveProfile)
            : Def(_game?.SdrProfile) ?? Def(_cfg.ActiveProfile);
        bool rule = _game?.ForceComposition == true;
        var (plan, target) = BuildV2Plan(d, mode, _mode == ColorMode.Hdr, def);

        // En HDR le pilote refuse toute écriture : on ne tente pas de « neutraliser » une base déjà effacée par le passage en HDR.
        if (_mode == ColorMode.Hdr && ctl.AppliedNvBase != null && !_cscActive) ctl.Invalidate(nvUnknown: false);

        var others = OtherBaseTargets(d);
        var sig = $"{plan.Describe()}|{string.Join(";", target.Luts.Select(l => l.StagedName + "=" + l.CubePath))}|dither={(_cfg.Dither is { } dz ? $"{dz.State},{dz.Bits},{dz.Mode}" : "-")}"
            + $"|bases={string.Join(";", others.Select(o => o.Key ?? "-"))}";
        bool lost = plan.NvBase != null && !_cscActive && _mode == ColorMode.Sdr;
        bool otherLost = others.Any(o => o.Key != null && !BaseActive(o.D));
        if (sig == _planSig && !lost && !otherLost) return;

        // Deux moteurs de hook dans DWM = plantage : DwmLutGUI doit être coupé avant notre injection.
        if (target.HasLuts && DwmLutController.IsRunning())
        {
            if (!await _dwm.StopAsync()) { _v2RetryAfter = DateTime.Now.AddSeconds(60); Notify("DwmLutGUI ne s'est pas fermé : moteur intégré non chargé.", ToolTipIcon.Error); return; }
            if (!_state.State.DwmLutStoppedByLutSwitch) { _state.State.DwmLutStoppedByLutSwitch = true; _state.Save(); }
        }

        try
        {
            if (plan.NvBase != null) _state.MarkTouched(d);
            Log.Info($"Mode {AppModes.Key(mode)} : {plan.Describe()}");
            await Task.Run(() => NeutralizeOtherBases(others));
            var steps = await Task.Run(() => ctl.Apply(plan, target, LoadBase));
            await Task.Run(() => ApplyOtherBases(others));
            await Task.Run(() => EnsureDither(d, plan.NvBase != null));
            _plan = plan;
            _planSig = sig;
            _warned.Remove("v2-fail");
            foreach (var n in plan.Notes) WarnOnce("note:" + n, n, ToolTipIcon.Info);
            if (ctl.LastCheck is { Ok: false } chk) WarnOnce("verify", $"Base GPU : {chk.Detail}", ToolTipIcon.Warning);
            if (steps.Count > 0 && _game != null && rule) Notify($"{_game.DisplayName} : composition forcée (LUT complète, +3 à 5 ms).");
        }
        catch (Exception ex)
        {
            _v2RetryAfter = DateTime.Now.AddSeconds(30);
            _planSig = null;
            Log.Error($"Mode {AppModes.Key(mode)} : {ex}");
            WarnOnce("v2-fail", $"Échec du mode {ModeName(mode)} : {ex.Message}\nNouvel essai dans 30 s.", ToolTipIcon.Error);
        }
    }

    DateTime _stuckRetryAfter;

    /// <summary>Base GPU coincée en HDR : HDR éteint, attente du SDR, base neutralisée (relue), HDR rallumé. null = réussi, sinon la raison.</summary>
    Task<string?> ClearStuckBaseAsync(DisplayInfo d) => Task.Run(async () =>
    {
        Log.Info($"{d.FriendlyName} : base GPU restée active en HDR (HDR allumé hors LutSwitch) → HDR éteint, base retirée, HDR rallumé.");
        Displays.SetAdvancedColor(d, false);
        if (!await WaitModeAsync(d, ColorMode.Sdr)) return "le HDR ne s'est pas éteint";
        string? err = null;
        try { NvPipeline.Neutral(d, Log.Info); } catch (Exception ex) { err = ex.Message; }
        if (err == null && BaseActive(d)) err = "la base est toujours active après la remise à neutre";
        // HDR rallumé dans tous les cas : l'utilisateur l'avait allumé (sans base retirée, le pilote la regarderait en HDR, comme avant).
        Displays.SetAdvancedColor(d, true);
        if (!await WaitModeAsync(d, ColorMode.Hdr)) return err ?? "le HDR ne s'est pas rallumé";
        Log.Info(err == null ? "  base retirée, HDR rallumé." : $"  échec : {err}");
        return err;
    });

    /// <summary>Plan LutSwitch 2 et LUT DWM visées pour un profil et un état HDR donnés.</summary>
    (EnginePlan Plan, ModePlanner.DwmState Target) BuildV2Plan(DisplayInfo d, AppMode mode, bool hdr, ProfileDef? def)
    {
        var hdrFallback = DwmLutConfig.For(_cfg.Hdr.DwmLutPath, d.DevicePath)?.HdrLut;
        var assets = def == null ? null : ProfileResolver.Resolve(_cfg, def, hdrFallback);
        var plan = ModePlanner.Plan(new PlanInput(mode, hdr, assets, _game?.ForceComposition == true, _game?.DisplayName, _cfg.Hdr.DesktopLut));
        DwmLutAssignment? piloted = null;
        if (plan.DwmLut != null)
        {
            if (Displays.GetPosition(d) is { } pos) piloted = new(pos.Left, pos.Top, plan.DwmKind == DwmLutKind.Hdr, plan.DwmLut);
            else WarnOnce("pos", $"Position de {d.FriendlyName} sur le bureau illisible : pas de LUT DWM.");
        }
        return (plan, ModeController.DwmTarget(plan, piloted, OtherMonitorLuts(d)));
    }

    /// <summary>
    /// Bascule HDR propre en mode LutSwitch 2 (HdrSwitch) : SDR → HDR = base neutralisée et relue AVANT d'allumer le HDR
    /// (le pilote la bloquerait), puis LUT HDR ; HDR → SDR = HDR éteint, attente du SDR, puis base (+ résidu) réappliquée.
    /// </summary>
    async Task<HdrSwitchResult> SwitchHdrV2Async(DisplayInfo d, AppMode mode, bool toHdr, ProfileDef? sdrDef, ProfileDef? hdrDef)
    {
        var t = new LambdaHdrTarget(
            () => Displays.GetColorState(Displays.Find(d.DevicePath) ?? d).Mode == ColorMode.Hdr,
            on => { Log.Info(on ? "Activation du HDR Windows." : "Désactivation du HDR Windows."); Displays.SetAdvancedColor(d, on); },
            () => NvPipeline.State(d).IsActive,
            hdr =>
            {
                var (plan, target) = BuildV2Plan(d, mode, hdr, hdr ? hdrDef : sdrDef);
                if (target.HasLuts && DwmLutController.IsRunning())
                {
                    if (!_dwm.StopAsync().GetAwaiter().GetResult()) throw new InvalidOperationException("DwmLutGUI ne s'est pas fermé");
                    if (!_state.State.DwmLutStoppedByLutSwitch) { _state.State.DwmLutStoppedByLutSwitch = true; _state.Save(); }
                }
                if (plan.NvBase != null) _state.MarkTouched(d);
                Log.Info($"Bascule {(hdr ? "HDR" : "SDR")} : {plan.Describe()}");
                Controller(d).Apply(plan, target, LoadBase);
                _planSig = null;   // la réconciliation recalcule tout après la bascule
            });
        var r = await Task.Run(() => toHdr ? HdrSwitch.ToHdrAsync(t, TimeSpan.FromSeconds(10)) : HdrSwitch.ToSdrAsync(t, TimeSpan.FromSeconds(10)));
        foreach (var s in r.Steps) Log.Info($"  {s}");
        Log.Info($"Bascule HDR : {r.Message}");
        return r;
    }

    sealed class LambdaHdrTarget(Func<bool> isHdr, Action<bool> setHdr, Func<bool> baseActive, Action<bool> apply) : IHdrSwitchTarget
    {
        public bool IsHdr() => isHdr();
        public void SetHdr(bool on) => setHdr(on);
        public bool BaseActive() => baseActive();
        public void ApplyPlan(bool hdr) => apply(hdr);
    }

    static string ModeName(AppMode m) => Core.Localization.Loc.ModeName(m);

    static string ModeHint(AppMode m) => Core.Localization.Loc.ModeHint(m);
    void SelectMode(AppMode? mode) => _ = SelectModeCoreAsync(mode);

    async Task SelectModeCoreAsync(AppMode? mode)
    {
        if (mode is AppMode.Hybrid or AppMode.DwmOnly or AppMode.PerGameRules && DwmInjector.IsLoaded() != true)
        {
            var dll = string.IsNullOrWhiteSpace(_cfg.DwmEngine.DllPath) ? DwmEngine.DefaultSourceDll(AppContext.BaseDirectory) : _cfg.DwmEngine.DllPath!;
            if (!File.Exists(dll)) { Notify($"Moteur DWM introuvable : {dll}", ToolTipIcon.Error); return; }
            var r = MessageBox.Show(DialogOwner(), 
                $"Le mode « {ModeName(mode.Value)} » charge le moteur LUT intégré dans DWM (lutswitch_dwm.dll).\n" +
                "DwmLutGUI sera coupé (deux moteurs ne peuvent pas cohabiter) ; les LUT des autres écrans déclarées dans DwmLutGUI sont reprises.\n" +
                (mode == AppMode.DwmOnly ? "\n⚠ Composition forcée partout : +3 à 5 ms de latence en jeu.\n" : "") +
                "\nContinuer ?", "LutSwitch — moteur DWM", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
        }
        await _op.WaitAsync();
        try
        {
            if (mode == null && _ctl != null)
            {
                // Retour au comportement LutSwitch 1 : on retire d'abord ce que le mode v2 a posé.
                var d = Display();
                if (d != null)
                {
                    var none = ModePlanner.Plan(new PlanInput(AppMode.None, false, null));
                    await Task.Run(() => Controller(d).Apply(none, ModePlanner.DwmState.Empty, LoadBase));
                }
            }
            _cfg.Mode = mode == null ? null : AppModes.Key(mode.Value);
            SaveConfig();
            _ctl?.Invalidate();
            _planSig = null;
            _appliedId = null;
            _warned.Clear();
            _v2RetryAfter = DateTime.MinValue;
            Notify(mode == null ? "Comportement LutSwitch 1 (NVAPI en SDR, DwmLutGUI en HDR)." : $"Mode {ModeName(mode.Value)} : {ModeHint(mode.Value)}");
        }
        catch (Exception ex) { Log.Error($"Changement de mode : {ex}"); Notify($"Échec : {ex.Message}", ToolTipIcon.Error); }
        finally { _op.Release(); }
        await ReconcileAsync();
    }

    ToolStripMenuItem BuildModeMenu()
    {
        var cur = V2Mode;
        var root = new ToolStripMenuItem(Core.Localization.Loc.F("tray.mode", cur == null ? "LutSwitch 1" : ModeName(cur.Value)));
        foreach (var m in AppModes.All)
        {
            var mm = m;
            root.DropDownItems.Add(new ToolStripMenuItem($"{ModeName(m)}  —  {ModeHint(m)}", null, (_, _) => SelectMode(mm)) { Checked = cur == m, Enabled = !_busy });
        }
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add(new ToolStripMenuItem(Core.Localization.Loc.T("mode.v1"), null, (_, _) => SelectMode(null)) { Checked = cur == null, Enabled = !_busy });
        if (_plan != null && cur != null)
        {
            root.DropDownItems.Add(new ToolStripSeparator());
            root.DropDownItems.Add(new ToolStripMenuItem("Actif : " + _plan.Describe()) { Enabled = false });
            if (_ctl?.LastCheck is { } chk) root.DropDownItems.Add(new ToolStripMenuItem((chk.Ok ? "✔ " : "⚠ ") + chk.Detail) { Enabled = false });
            var st = DwmIpc.QueryStatus(300);
            root.DropDownItems.Add(new ToolStripMenuItem(st != null ? "DWM : " + st : "DWM : moteur intégré non chargé") { Enabled = false });
        }
        return root;
    }

    string? V2StatusText()
    {
        if (V2Mode is not { } m) return null;
        return $"{ModeText(_mode)} — {ModeName(m)}" + (_plan != null ? $" ({(_plan.NvBase != null ? "base GPU" : "GPU neutre")}{(_plan.DwmKind != DwmLutKind.None ? " + DWM" : "")}{(_plan.ForceComposition ? ", composé" : "")})" : "");
    }

    void ToggleGameComposition(GameEntry g)
    {
        g.ForceComposition = !g.ForceComposition;
        SaveConfig();
        _planSig = null;
        _ = ReconcileAsync();
    }

    /// <summary>« Tout restaurer » : retire aussi le moteur DWM intégré s'il est chargé.</summary>
    static string? RemoveIntegratedDwmEngine()
    {
        try
        {
            if (DwmInjector.IsLoaded() != true) return null;
            return DwmInjector.Uninject(Log.Info) ? "Moteur DWM intégré retiré." : "Moteur DWM intégré : retrait incomplet.";
        }
        catch (Exception ex) { return $"Moteur DWM intégré : {ex.Message}"; }
    }

    /// <summary>
    /// Tramage NVIDIA réglé dans la config (dither), maintenu tant qu'une base GPU est appliquée : sans tramage,
    /// la correction GPU fait du banding en RGB plage complète. Relu après réglage ; état d'origine sauvegardé.
    /// </summary>
    void EnsureDither(DisplayInfo d, bool baseApplied)
    {
        if (_cfg.Dither is not { } want)
        {
            // option « ne pas toucher » : si LutSwitch avait changé le tramage, on remet celui d'origine
            if (_state.State.Displays.TryGetValue(d.DevicePath, out var bk) && bk.DitherTouchedByLutSwitch) _state.RestoreDither(Log.Info);
            return;
        }
        if (!baseApplied) return;
        try
        {
            var state = DitherInfo.ParseState(want.State);
            var bits = DitherInfo.ParseBits(want.Bits);
            var mode = DitherInfo.ParseMode(want.Mode);
            uint id = NvApi.DisplayIdFromGdiName(d.GdiName);
            if (NvDither.Matches(NvDither.Get(id), state, bits, mode)) return;
            _state.MarkDitherTouched(d);
            var now = NvDither.Set(id, state, bits, mode);
            Log.Info($"{d.FriendlyName} : tramage → {now}");
            if (!NvDither.Matches(now, state, bits, mode)) WarnOnce("dither", $"{d.FriendlyName} : tramage demandé non appliqué (relu : {now}).", ToolTipIcon.Warning);
        }
        catch (Exception ex) { WarnOnce("dither", $"{d.FriendlyName} : tramage : {ex.Message}", ToolTipIcon.Warning); }
    }
}