using LutSwitch.App;
using LutSwitch.Core;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Report;
using LutSwitch.Core.Windows;
using LutSwitch.Core.Wizard;

namespace LutSwitch;

/// <summary>
/// Fenêtre principale (WPF, projet LutSwitch.App) : le tray en est l'hôte. Assistant et vérification suspendent la réconciliation
/// (le sémaphore <c>_op</c> est tenu) pour que la boucle 2 s ne réapplique pas un profil pendant la mesure.
/// </summary>
sealed partial class TrayApp : IAppHost
{
    MainWindow? _window;

    public event Action? CancelRequested;
    /// <summary>Annule la mesure en cours (Échap global, menu du tray).</summary>
    void RequestMeasureCancel()
    {
        Log.Info("Mesure : annulation demandée (Échap ou menu)");
        CancelRequested?.Invoke();
    }

    /// <summary>Propriétaire des boîtes de dialogue : la fenêtre LutSwitch si elle est ouverte (sinon la boîte s'ouvrait derrière elle).</summary>
    IWin32Window? DialogOwner()
    {
        if (_window is not { IsVisible: true }) return null;
        var h = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
        return h == IntPtr.Zero ? null : new HandleOwner(h);
    }
    sealed class HandleOwner(IntPtr h) : IWin32Window { public IntPtr Handle { get; } = h; }
    public event EventHandler? StatusChanged;

    void OpenWindow()
    {
        if (_window != null) { _window.Activate(); return; }
        _window = new MainWindow(this);
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(_window);
        _window.Closed += (_, _) => _window = null;
        _window.Show();
        _window.Activate();
    }

    void RaiseStatus() { try { StatusChanged?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { Log.Error($"Fenêtre : {ex.Message}"); } }

    Settings IAppHost.Settings => _cfg;

    HostStatus IAppHost.Status => new(
        _display?.FriendlyName ?? _cfg.Display,
        V2Mode,
        Def(_cfg.ActiveProfile)?.Name,
        V2Mode != null ? _ctl?.LastCheck : _cscActive ? new BaseCheck(true, true, 0, "LutSwitch 1") : null,
        _plan != null && _plan.DwmKind != DwmLutKind.None ? $"{_plan.DwmKind} ({Path.GetFileName(_plan.DwmLut)})" : null,
        _mode == ColorMode.Hdr,
        _busy);

    Task IAppHost.SelectModeAsync(AppMode? mode) => SelectModeCoreAsync(mode);
    void IAppHost.RestoreAll() => RestoreAll();
    void IAppHost.SaveSettings() => SaveConfig();
    IReadOnlyList<ScreenInfo> IAppHost.Screens()
    {
        var gui = DwmLutConfig.Read(_cfg.Hdr.DwmLutPath);
        return Displays.GetActive().Select(d =>
        {
            var m = gui.FirstOrDefault(x => x.Path.Equals(d.DevicePath, StringComparison.OrdinalIgnoreCase));
            bool piloted = _display != null && d.DevicePath.Equals(_display.DevicePath, StringComparison.OrdinalIgnoreCase);
            bool nv; try { nv = NvPipeline.IsNvidia(d); } catch { nv = false; }
            return new ScreenInfo(d.FriendlyName, d.GdiName, piloted, m?.SdrLut, m?.HdrLut, nv, Core.Probe.CorrectionsDb.ManufacturerId(d.DevicePath));
        }).ToList();
    }
    Task<string> IAppHost.ToggleHdrAsync() => ToggleHdrAsync();
    void IAppHost.Open(string path) => Shell(path);
    string? IAppHost.ArgyllBin() => ArgyllTools.Locate(_cfg.Calibration.ArgyllBin);

    ProbeOptions ProbeOpts() => new()
    {
        Correction = _cfg.Calibration.Correction,
        DisplayType = string.IsNullOrWhiteSpace(_cfg.Calibration.DisplayType) ? null : _cfg.Calibration.DisplayType,
        Port = _cfg.Calibration.ProbePort,
        Session = _cfg.Calibration.FastProbe,
    };

    PatternSettings PatternOpts() => new()
    {
        Settle = TimeSpan.FromMilliseconds(_cfg.Calibration.SettleMs),
        Readings = Math.Max(1, _cfg.Calibration.Readings),
        DarkReadings = Math.Max(0, _cfg.Calibration.DarkReadings),
        Adaptive = _cfg.Calibration.AdaptiveReadings,
        WindowArea = Math.Clamp(_cfg.Calibration.WindowPercent / 100, 0.01, 1),
        Background = Core.Patterns.Apl.ParseBackground(_cfg.Calibration.Background).Mode,
        BackgroundLevel = Core.Patterns.Apl.ParseBackground(_cfg.Calibration.Background).Level,
    };

    static ColorTarget TargetOf(ProfileDef d) => d.Target();

    ProfileDef ActiveSdrProfile()
    {
        var def = Def(_cfg.ActiveProfile);
        if (def == null || def.IsHdr) def = _cfg.Profiles.FirstOrDefault(p => !p.IsHdr);
        return def ?? throw new InvalidOperationException(Loc.Pick("aucun profil SDR dans la configuration", "no SDR profile in the settings"));
    }

    sealed class Lease : IDisposable
    {
        Action? _a;
        public Lease(Action a) => _a = a;
        public void Dispose() { Interlocked.Exchange(ref _a, null)?.Invoke(); }
    }

    /// <summary>Prend la main : réconciliation suspendue, tout neutre (base + DWM), fenêtre de mires ouverte. Rendue par le bail.</summary>
    async Task<(DisplayInfo D, PatternWindow Win, Lease L)> AcquireMeasurementAsync(bool neutralize, DisplayInfo? other = null)
    {
        var piloted = Display() ?? throw new InvalidOperationException(Loc.Pick($"écran « {_cfg.Display} » introuvable", $"display “{_cfg.Display}” not found"));
        var d = other ?? piloted;
        if ((other == null ? _mode : Displays.GetColorState(d).Mode) == ColorMode.Hdr) throw new InvalidOperationException(Loc.Pick($"désactivez le HDR Windows sur {d.FriendlyName} avant de mesurer en SDR", $"turn off Windows HDR on {d.FriendlyName} before measuring in SDR"));
        if (!await _op.WaitAsync(TimeSpan.FromSeconds(30))) throw new InvalidOperationException(Loc.Pick("LutSwitch est occupé, réessayez", "LutSwitch is busy, try again"));
        _busy = true;
        try
        {
            if (neutralize && V2Mode != null)
            {
                // DWM (résidu / LUT) retiré : les mesures doivent voir la base seule.
                var none = ModePlanner.Plan(new PlanInput(AppMode.None, false, null));
                await Task.Run(() => Controller(piloted).Apply(none, ModePlanner.DwmState.Empty, LoadBase));
            }
            if (neutralize && other != null && NvPipeline.IsNvidia(other) && NvPipeline.State(other).IsActive)
            {
                // autre écran NVIDIA : sa base est retirée pour mesurer l'écran nu (remise par la réconciliation à la fin)
                await Task.Run(() => NvPipeline.Neutral(other, Log.Info));
                _otherBase[other.DevicePath] = null;
            }
            var win = await PatternWindow.OpenAsync(d.GdiName, PatternOpts());
            // Échap n'importe où = annuler la mesure (raccourci global retiré à la fin)
            var esc = _hotkeys.RegisterTemp("Escape", RequestMeasureCancel);
            var ui = SynchronizationContext.Current;
            var lease = new Lease(() =>
            {
                if (esc is { } id) { if (ui != null) ui.Post(_ => _hotkeys.Unregister(id), null); else _hotkeys.Unregister(id); }
                try { win.Dispose(); } catch { }
                _ctl?.Invalidate();
                _planSig = null;
                _appliedId = null;
                _busy = false;
                _op.Release();
                _ = ReconcileAsync();
            });
            return (d, win, lease);
        }
        catch
        {
            _busy = false;
            _op.Release();
            throw;
        }
    }

    /// <summary>
    /// Profil de l'écran pour « Affiner » : ecran.icm de la calibration en service (à côté de sa base ou de sa LUT),
    /// sinon le profil déclaré dans la config s'il existe ; null sinon (jamais un fichier d'un autre PC).
    /// </summary>
    string? CurrentIcc(params string?[] files) => FindIcc(null, files);

    /// <summary>
    /// ecran.icm d'un écran : à côté de l'un des fichiers donnés (base, LUT, résidu, rapport — ils peuvent venir de
    /// calibrations différentes), sinon à côté des autres calibrations du même écran (les plus récentes d'abord), sinon le plus
    /// récent profil mesuré pour cet écran (marqueur ecran.screen), sinon l'ancien profil configuré. Jamais celui d'un autre écran.
    /// </summary>
    string? FindIcc(string? screen, params string?[] files)
    {
        static string? Next(string? f) => f == null ? null : Path.Combine(Path.GetDirectoryName(f) ?? "", "ecran.icm");
        foreach (var f in files) if (Next(f) is { } i && File.Exists(i)) return i;
        foreach (var r in _cfg.Calibrations.Where(r => string.Equals(r.Screen, screen, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.Date))
            foreach (var f in new[] { r.NvBase, r.Lut3D, r.ResidualLut, r.Report })
                if (Next(f) is { } i && File.Exists(i)) return i;
        try
        {
            var d = screen == null ? Display() : Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(screen, StringComparison.OrdinalIgnoreCase));
            if (d != null && ProfilingReuse.FindIcc(_cfg.OutputPath, $"{d.DevicePath}|{d.FriendlyName}") is { } m) return m;
        }
        catch { }
        return screen == null && _cfg.LegacyGeneration && File.Exists(_cfg.InputPath(_cfg.DisplayIcc)) ? _cfg.InputPath(_cfg.DisplayIcc) : null;
    }

    ProfilingReuse.Found? IAppHost.PreviousMeasure(string? screen)
    {
        try
        {
            var d = screen == null ? Display() : Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(screen, StringComparison.OrdinalIgnoreCase));
            return d == null ? null : ProfilingReuse.Find(_cfg.OutputPath, $"{d.DevicePath}|{d.FriendlyName}", TimeSpan.FromDays(7));
        }
        catch { return null; }
    }

    async Task<WizardSetup> IAppHost.CreateWizardAsync(string? screen, string? reuseTi3, string? profileId)
    {
        var bin = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) ?? throw new InvalidOperationException(Loc.T("wiz.probe.argyll.missing"));
        var chosen = Def(profileId) is { IsHdr: false } c ? c : null;
        if (screen != null) return await CreateScreenWizardAsync(bin, screen, reuseTi3, chosen);
        var def = chosen ?? ActiveSdrProfile();
        var assets = ProfileResolver.Resolve(_cfg, def, autoResidual: false);
        NvBase? current = assets.NvBase != null ? NvBase.Load(assets.NvBase) : null;
        var (d, win, measureLease) = await AcquireMeasurementAsync(neutralize: true);
        IDisposable lease = measureLease;
        try
        {
            var probe = ProbeOpts().CreateProbe(bin);
            lease = new Both(lease, probe as IDisposable);   // la sonde vit le temps de l'assistant
            var session = new MeasureSession(win, probe, PatternOpts());
            var profiling = new ArgyllProfilingBackend(bin, ProbeOpts(), ArgyllDisplays.Resolve(bin, d.GdiName), _cfg.Calibration.ProfilingPatches, Log.Info)
                { BeforeMeasure = () => (probe as SpotreadSessionProbe)?.Release(), ScreenId = $"{d.DevicePath}|{d.FriendlyName}", ReuseTi3 = reuseTi3 };
            // écran piloté hors NVIDIA (AMD, Intel, portable Optimus) : profil + LUT DWM seulement, comme pour un autre écran
            bool nv = NvPipeline.IsNvidia(d);
            IBaseApplier applier = nv ? new NvPipelineApplier(d, Log.Info) : new NoBaseApplier();
            var wiz = new CalibrationWizard(applier, session, profiling, _cfg.Calibration, nv ? null : new WizardTuning { SkipLoop = true });
            Log.Info($"Assistant : profil {def.Name}, écran {d.FriendlyName}{(nv ? "" : " (hors NVIDIA : LUT DWM seulement)")}, base de départ {assets.NvBase ?? "aucune"}");
            return new WizardSetup(wiz, TargetOf(def), _cfg.OutputPath, CurrentIcc(assets.NvBase, assets.FullLut), nv ? current : null, assets.FullLut, def) { Lease = lease, Nvidia = nv };
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Assistant sur un autre écran : profil Argyll → LUT → (écran NVIDIA) base optimisée, mesurée sur cet écran.</summary>
    async Task<WizardSetup> CreateScreenWizardAsync(string bin, string screen, string? reuseTi3, ProfileDef? chosen = null)
    {
        var target = Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(screen, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(Loc.Pick($"écran « {screen} » introuvable", $"display “{screen}” not found"));
        bool nv; try { nv = NvPipeline.IsNvidia(target); } catch { nv = false; }
        var def = chosen ?? ActiveSdrProfile();
        var (d, win, measureLease) = await AcquireMeasurementAsync(neutralize: true, target);
        IDisposable lease = measureLease;
        try
        {
            var probe = ProbeOpts().CreateProbe(bin);
            lease = new Both(lease, probe as IDisposable);
            var session = new MeasureSession(win, probe, PatternOpts());
            var profiling = new ArgyllProfilingBackend(bin, ProbeOpts(), ArgyllDisplays.Resolve(bin, d.GdiName), _cfg.Calibration.ProfilingPatches, Log.Info)
                { BeforeMeasure = () => (probe as SpotreadSessionProbe)?.Release(), ScreenId = $"{d.DevicePath}|{d.FriendlyName}", ReuseTi3 = reuseTi3 };
            IBaseApplier applier = nv ? new NvPipelineApplier(d, Log.Info) : new NoBaseApplier();
            var wiz = new CalibrationWizard(applier, session, profiling, _cfg.Calibration, nv ? null : new WizardTuning { SkipLoop = true });
            var safe = string.Concat(d.FriendlyName.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var outDir = Path.Combine(_cfg.OutputPath, "ecrans", safe);
            Directory.CreateDirectory(outDir);
            Log.Info($"Assistant : écran {d.FriendlyName} ({(nv ? "NVIDIA : profil + LUT + base GPU" : "hors NVIDIA : profil + LUT DWM")}), cible {def.Name}");
            return new WizardSetup(wiz, TargetOf(def), outDir, null, null, null, def) { Lease = lease, Screen = d.FriendlyName, Nvidia = nv };
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    void IAppHost.Reapply()
    {
        _baseCache.Clear();
        _ctl?.Invalidate(); _planSig = null; _appliedId = null;
        foreach (var k in _otherBase.Keys.ToList()) _otherBase[k] = null;
        Log.Info("Calibrations : fichiers changés, réapplication");
    }

    void IAppHost.WizardCommitted(WizardOutcome o)
    {
        Log.Info($"Assistant terminé : base {o.BaseFile}, LUT {o.Lut ?? "—"}, résidu {o.Residual ?? "—"}, rapport {o.Report ?? "—"}");
        _baseCache.Clear();
        SaveConfig();
    }

    /// <summary>Modes vérifiables pour un profil : Latence (base GPU), Hybride (base + résidu), DWM seul (LUT complète).</summary>
    List<AppMode> VerifiableModes(DisplayInfo d, ProfileAssets a)
    {
        bool nv = NvPipeline.IsNvidia(d);
        var all = new List<AppMode>();
        if (nv && a.NvBase != null) all.Add(AppMode.LatencyMin);
        if (nv && a.NvBase != null && a.ResidualLut != null) all.Add(AppMode.Hybrid);
        if (a.FullLut != null) all.Add(AppMode.DwmOnly);
        if (_cfg.Calibration.VerifyAllModes) return all;
        // seulement le mode en service (Règles par jeu = Hybride sur le bureau)
        var cur = V2Mode is AppMode.PerGameRules ? AppMode.Hybrid : V2Mode;
        return all.Where(m => m == cur).ToList();
    }

    async Task<ModeVerifyResult> IAppHost.VerifyModesAsync(string? profileId, IProgress<string> progress, CancellationToken ct)
    {
        var bin = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) ?? throw new InvalidOperationException(Loc.T("wiz.probe.argyll.missing"));
        var def = Def(profileId) is { IsHdr: false } chosen ? chosen : ActiveSdrProfile();
        var target = TargetOf(def);
        var piloted = Display() ?? throw new InvalidOperationException(Loc.Pick($"écran « {_cfg.Display} » introuvable", $"display “{_cfg.Display}” not found"));
        var assets = await Task.Run(() => ProfileResolver.Resolve(_cfg, def));   // résidu éventuellement recalculé : hors du fil de l'interface
        if (V2Mode == null) throw new InvalidOperationException(Loc.T("verify.modes.v1"));
        var modes = VerifiableModes(piloted, assets);
        if (modes.Count == 0) throw new InvalidOperationException(Loc.T(V2Mode == AppMode.None && !_cfg.Calibration.VerifyAllModes ? "verify.modes.nonemode" : "verify.modes.none"));
        // DwmLutGUI en service (autres écrans) : jamais coupé pour une vérification ; les modes DWM sont alors sautés
        var skipped = new List<string>();
        if (DwmLutController.IsRunning() && modes.Any(m => m != AppMode.LatencyMin))
        {
            skipped.AddRange(modes.Where(m => m != AppMode.LatencyMin).Select(Loc.ModeName));
            modes = modes.Where(m => m == AppMode.LatencyMin).ToList();
            if (modes.Count == 0) throw new InvalidOperationException(Loc.T("verify.modes.dwmlutgui"));
        }
        var checks = new List<ModeCheck>();
        var (d, win, lease) = await AcquireMeasurementAsync(neutralize: true);
        var probe = ProbeOpts().CreateProbe(bin);
        PatternWindow? desk = null;
        using (lease)
        using (probe as IDisposable)
        {
            try
            {
                var flip = new MeasureSession(win, probe, PatternOpts());
                foreach (var m in modes)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Loc.ModeName(m);
                    progress.Report(Loc.F("verify.modes.progress", name));
                    try
                    {
                        var (plan, tgt) = BuildV2Plan(d, m, false, def);
                        // composition forcée pendant la mesure : la mire passe par la LUT DWM comme toute fenêtre de bureau
                        // (en Hybride, une fenêtre plein écran pourrait sinon passer en flip direct et ne voir que la base)
                        if (plan.DwmLut != null) tgt = tgt with { ForceComposition = true };
                        var ctl = Controller(d);
                        if (plan.NvBase != null) _state.MarkTouched(d);
                        await Task.Run(() => ctl.Apply(plan, tgt, LoadBase));
                        if (plan.NvBase != null && ctl.LastCheck is { Ok: false } chk) throw new InvalidOperationException(Loc.Pick($"base GPU non appliquée ({chk.Detail})", $"GPU base not applied ({chk.Detail})"));
                        await Task.Run(() => EnsureDither(d, plan.NvBase != null));
                        MeasureSession session = flip;
                        string? note = null;
                        if (plan.DwmLut != null)
                        {
                            // chemin du bureau : fenêtre composée par DWM (modèle blt, 8 bits), comme HCFR en GDI
                            win.Hide();
                            desk ??= await PatternWindow.OpenAsync(d.GdiName, PatternOpts() with { Composed = true });
                            session = new MeasureSession(desk, probe, PatternOpts());
                            note = Loc.T("verify.modes.note.desk");
                        }
                        else if (desk != null) { desk.Dispose(); desk = null; }
                        var prog = new Progress<MeasureProgress>(p => progress.Report(Loc.F("verify.modes.patch", name, p.Done, p.Total, p.Remaining.TotalMinutes)));
                        var set = await session.RunAsync(ModeVerification.Plan(), prog, ct, "vérification " + name);
                        var c = ModeVerification.Evaluate(m, name, set, target);
                        c.Note = note ?? (m == AppMode.LatencyMin ? Loc.T("verify.modes.note.flip") : null);
                        checks.Add(c);
                        Log.Info($"Vérification {name} : {c.Verdict} (gris {c.Score.GrayStats}, couleurs {c.Score.PrimStats})");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // un mode en échec (moteur DWM refusé, base refusée…) n'empêche pas de vérifier les autres
                        Log.Error($"Vérification {name} : {ex}");
                        checks.Add(ModeCheck.Failed(m, name, ex.Message));
                    }
                }
            }
            finally { desk?.Dispose(); }
        }
        var report = Path.Combine(_cfg.OutputPath, $"verification-modes-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        Directory.CreateDirectory(_cfg.OutputPath);
        var head = Loc.Pick($"Profil {def.Name}, écran {d.FriendlyName}\n\n", $"Profile {def.Name}, display {d.FriendlyName}\n\n") + (skipped.Count > 0 ? Loc.F("verify.modes.skipped", string.Join(", ", skipped)) + "\n\n" : "");
        File.WriteAllText(report, head + ModeVerification.Markdown(checks));
        var main = checks.Where(c => c.Error == null).FirstOrDefault(c => c.Mode == (V2Mode is AppMode.PerGameRules ? AppMode.Hybrid : V2Mode))
                   ?? checks.FirstOrDefault(c => c.Error == null) ?? throw new InvalidOperationException(checks[0].Error);
        _cfg.LastVerification = LastVerification.Of(main.Score, main.Steps, main.Mode, def, report);
        SaveConfig();
        return new ModeVerifyResult(checks, report);
    }

    async Task<VerifyResult> IAppHost.VerifyAsync(bool full, IProgress<MeasureProgress>? progress, CancellationToken ct)
    {
        var bin = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) ?? throw new InvalidOperationException(Loc.T("wiz.probe.argyll.missing"));
        var def = ActiveSdrProfile();
        var target = TargetOf(def);
        var assets = ProfileResolver.Resolve(_cfg, def);
        // Vérification de ce qui est affiché : on ne neutralise rien (la réconciliation est seulement suspendue).
        var (d, win, lease) = await AcquireMeasurementAsync(neutralize: false);
        var probe = ProbeOpts().CreateProbe(bin);
        using (lease)
        using (probe as IDisposable)
        {
            var session = new MeasureSession(win, probe, PatternOpts());
            var plan = full ? MeasurementPlans.FullVerify() : MeasurementPlans.QuickVerify();
            VerifyResult v;
            if (assets.NvBase != null && V2Mode is not AppMode.DwmOnly and not AppMode.None)
                v = await new Calibrator(new NvPipelineApplier(d, Log.Info), session, Log.Info).VerifyAsync(NvBase.Load(assets.NvBase), plan, target, null, ct, progress);
            else
            {
                var set = await session.RunAsync(plan, progress, ct, "vérification");
                var sc = Scoring.Score(set, target);
                bool active = NvPipeline.State(d).IsActive;
                v = new VerifyResult(new BaseCheck(active, !active, 0, active ? Loc.Pick("base GPU active (non attendue dans ce mode)", "GPU base active (not expected in this mode)") : Loc.Pick("base GPU neutre (attendu)", "GPU base neutral (expected)")), sc, set,
                    MeasureReport.Markdown(sc, Loc.Pick("Vérification", "Check")));
            }
            var report = Path.Combine(_cfg.OutputPath, $"verification-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            Directory.CreateDirectory(_cfg.OutputPath);
            File.WriteAllText(report, $"Mode {(V2Mode is { } m ? Loc.ModeName(m) : "LutSwitch 1")}, {Loc.Pick("profil", "profile")} {def.Name}\n\n" + v.Markdown);
            _cfg.LastVerification = LastVerification.Of(v.Score, ModeVerification.Steps(v.Score), V2Mode, def, report);
            SaveConfig();
            return v;
        }
    }

    async Task<CalibrationRecord> IAppHost.RefineGraysAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct)
    {
        var bin = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) ?? throw new InvalidOperationException(Loc.T("wiz.probe.argyll.missing"));
        var lutPath = r.Lut3D ?? throw new InvalidOperationException(Loc.T("cal.refine.nolut"));
        DisplayInfo? other = null;
        if (r.Screen != null)
            other = Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(r.Screen, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(Loc.Pick($"écran « {r.Screen} » introuvable", $"display “{r.Screen}” not found"));
        var dir = Path.GetDirectoryName(lutPath)!;
        var icc = FindIcc(r.Screen, r.Lut3D, r.NvBase, r.ResidualLut, r.Report) ?? throw new InvalidOperationException(Loc.T("cal.refine.noicc"));
        var model = new IccDisplayModel(IccFile.Load(icc));
        var def = _cfg.Profiles.FirstOrDefault(p => p.Id == r.ProfileId) ?? ActiveSdrProfile();
        var target = TargetOf(def);
        var start = CubeLut.Load(lutPath);
        Log.Info($"Affinage des gris : {lutPath} (modèle {Path.GetFileName(icc)}, cible {def.Name})");
        // base GPU neutre et DWM coupé : les mires envoient à l'écran exactement le signal que la LUT enverrait
        var (d, win, lease) = await AcquireMeasurementAsync(neutralize: true, other);
        var probe = ProbeOpts().CreateProbe(bin);
        GrayRefineResult res;
        string stamp, lutOut; string? baseOut = null, baseReport = null;
        using (lease)
        using (probe as IDisposable)
        {
            var session = new MeasureSession(win, probe, PatternOpts());
            int pass = 0;
            var refiner = new GrayRefiner(model, target, m => { Log.Info(m); progress.Report(m); });
            res = await refiner.RunAsync(start, async (signals, c) =>
            {
                pass++;
                var plan = signals.Select((s, i) => new Patch($"gris {i}", s, i == signals.Count - 1 ? PatchKind.White : PatchKind.Other)).ToList();
                var prog = new Progress<MeasureProgress>(p => progress.Report(Loc.F("cal.refine.progress", pass, p.Done, p.Total, p.Remaining.TotalMinutes)));
                var set = await session.RunAsync(plan, prog, c, "affinage des gris");
                return set.Items.Select(m => m.Xyz).ToArray();
            }, ct);
            stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
            lutOut = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(lutPath)}_gris-sonde-{stamp}.cube");
            res.Lut.Save(lutOut, "LutSwitch gris affinés à la sonde");
            if (r.NvBase != null && File.Exists(r.NvBase))
            {
                baseOut = Path.Combine(Path.GetDirectoryName(r.NvBase)!, $"{Path.GetFileNameWithoutExtension(r.NvBase)}_gris-sonde-{stamp}.nvbase");
                var anchored = GrayRefiner.AnchorBase(NvBase.Load(r.NvBase), res.Lut, $"gris repris de {Path.GetFileName(lutOut)} (affinage sonde)");
                // la carte applique-t-elle cette base comme prévu ? (mesure à travers le vrai pipeline, écran NVIDIA seulement)
                if (_cfg.Calibration.RefineBase && NvPipeline.IsNvidia(d))
                {
                    var br = await RefineBaseThroughCardAsync(d, session, anchored, model, target, progress, ct);
                    baseReport = br.Markdown();
                    anchored = br.Base;
                }
                anchored.Save(baseOut);
            }
        }
        var report = Path.Combine(dir, $"gris-sonde-{stamp}.md");
        File.WriteAllText(report, res.Markdown() + (baseReport != null ? "\n" + baseReport : ""));
        Log.Info($"Affinage des gris terminé : {res.History[0].GrayMean:0.00} → {res.GrayMean:0.00} ; {res.StopReason}");
        return new CalibrationRecord
        {
            Screen = r.Screen, ProfileId = r.ProfileId, Source = "sonde-gris", Name = Loc.F("cal.refine.name", res.History[0].GrayMean, res.GrayMean),
            NvBase = baseOut ?? r.NvBase, Lut3D = lutOut, Report = report, GrayMean = res.GrayMean, GrayMax = res.GrayMax,
        };
    }
    /// <summary>
    /// Base appliquée par le pilote, gris bruts mesurés : la regamma « carte » est corrigée tant que ça s'améliore
    /// (cartes / pilotes qui n'appliquent pas la regamma comme la simulation). Laisse la base GPU neutre à la fin
    /// (la réconciliation remet le mode choisi quand la mesure se termine).
    /// </summary>
    async Task<BaseRefineResult> RefineBaseThroughCardAsync(DisplayInfo d, MeasureSession session, NvBase start, IDisplayModel model, ColorTarget target, IProgress<string> progress, CancellationToken ct)
    {
        int pass = 0;
        var refiner = new BaseRefiner(model, target, m => { Log.Info(m); progress.Report(m); });
        try
        {
            var res = await refiner.RunAsync(start,
                async (b, c) =>
                {
                    var chk = await Task.Run(() => NvPipeline.ApplyBase(d, b, Log.Info), c);
                    if (!chk.Active) throw new InvalidOperationException(Loc.Pick("base GPU non appliquée : ", "GPU base not applied: ") + chk.Detail);
                },
                async (signals, c) =>
                {
                    pass++;
                    var plan = signals.Select((s, i) => new Patch($"gris {i}", s, i == signals.Count - 1 ? PatchKind.White : PatchKind.Other)).ToList();
                    var prog = new Progress<MeasureProgress>(p => progress.Report(Loc.F("cal.base.progress", pass, p.Done, p.Total, p.Remaining.TotalMinutes)));
                    var set = await session.RunAsync(plan, prog, c, "base GPU à travers la carte");
                    return set.Items.Select(m => m.Xyz).ToArray();
                }, ct);
            Log.Info($"Base GPU à travers la carte : {res.History[0].GrayMean:0.00} → {res.GrayMean:0.00} ; {res.StopReason}");
            return res;
        }
        finally
        {
            try { await Task.Run(() => NvPipeline.Neutral(d, Log.Info)); } catch (Exception ex) { Log.Warn("remise à neutre après mesure de la base : " + ex.Message); }
        }
    }

    async Task<CalibrationRecord> IAppHost.RefineBaseAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct)
    {
        var bin = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) ?? throw new InvalidOperationException(Loc.T("wiz.probe.argyll.missing"));
        var basePath = r.NvBase is { } nb && File.Exists(nb) ? nb : throw new InvalidOperationException(Loc.T("cal.base.nobase"));
        DisplayInfo? other = null;
        if (r.Screen != null)
            other = Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(r.Screen, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(Loc.Pick($"écran « {r.Screen} » introuvable", $"display “{r.Screen}” not found"));
        var dir = Path.GetDirectoryName(basePath)!;
        var icc = FindIcc(r.Screen, r.NvBase, r.Lut3D, r.ResidualLut, r.Report) ?? throw new InvalidOperationException(Loc.T("cal.refine.noicc"));
        var model = new IccDisplayModel(IccFile.Load(icc));
        var def = _cfg.Profiles.FirstOrDefault(p => p.Id == r.ProfileId) ?? ActiveSdrProfile();
        var target = TargetOf(def);
        // départ = regamma voulue (une ancienne correction « carte » est refaite depuis zéro)
        var start = NvBase.Load(basePath).WithCardRegamma(null);
        Log.Info($"Base GPU à travers la carte : {basePath} (modèle {Path.GetFileName(icc)}, cible {def.Name})");
        var (d, win, lease) = await AcquireMeasurementAsync(neutralize: true, other);
        if (!NvPipeline.IsNvidia(d)) { lease.Dispose(); throw new InvalidOperationException(Loc.T("cal.base.notnvidia")); }
        var probe = ProbeOpts().CreateProbe(bin);
        BaseRefineResult res;
        using (lease)
        using (probe as IDisposable)
            res = await RefineBaseThroughCardAsync(d, new MeasureSession(win, probe, PatternOpts()), start, model, target, progress, ct);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        var name = Path.GetFileNameWithoutExtension(basePath);
        int cut = name.IndexOf("_carte-", StringComparison.Ordinal);
        if (cut > 0) name = name[..cut];
        var baseOut = Path.Combine(dir, $"{name}_carte-{stamp}.nvbase");
        res.Base.Save(baseOut);
        var report = Path.Combine(dir, $"base-carte-{stamp}.md");
        File.WriteAllText(report, res.Markdown());
        return new CalibrationRecord
        {
            Screen = r.Screen, ProfileId = r.ProfileId, Source = "sonde-base", Name = Loc.F("cal.base.name", res.History[0].GrayMean, res.GrayMean),
            NvBase = baseOut, Lut3D = r.Lut3D, ResidualLut = null /* résidu recalculé pour la nouvelle base (l'ancien correspond à l'ancienne) */, Report = report, GrayMean = res.GrayMean, GrayMax = res.GrayMax,
            ColorMean = r.ColorMean, ColorMax = r.ColorMax,
        };
    }

    async Task<List<HealthItem>> IAppHost.CheckHealthAsync()
    {
        // lecture seulement, mais jamais en même temps qu'une application (même verrou que la réconciliation)
        if (!await _op.WaitAsync(5000)) return new List<HealthItem> { new(HealthLevel.Ok, Loc.T("health.busy")) };
        List<HealthItem> items;
        try { items = await Task.Run(() => Health.Evaluate(CollectHealth())); }
        finally { _op.Release(); }
        if (Health.Worst(items) != HealthLevel.Bad && !_busy)
        {
            var drv = Health.NvidiaDriver(); var win = Health.WindowsBuild();
            if (drv != _cfg.SeenDriver || win != _cfg.SeenWindows) { _cfg.SeenDriver = drv; _cfg.SeenWindows = win; SaveConfig(); }
        }
        foreach (var i in items.Where(i => i.Level != HealthLevel.Ok)) Log.Info($"Bilan ({i.Level}) : {i.Text}");
        return items;
    }

    /// <summary>Relit l'état réel : pipeline NVIDIA, moteur DWM, versions, fichiers, calibration en service. Ne modifie rien.</summary>
    HealthInput CollectHealth()
    {
        var d = Display();
        var h = new HealthInput
        {
            DisplayFound = d != null, Display = _cfg.Display, Busy = _busy, Hdr = d != null && Displays.GetColorState(d).Mode == ColorMode.Hdr,
            Driver = Health.NvidiaDriver(), LastDriver = _cfg.SeenDriver, Windows = Health.WindowsBuild(), LastWindows = _cfg.SeenWindows,
            ArgyllFound = ArgyllTools.Locate(_cfg.Calibration.ArgyllBin) != null,
        };
        if (d == null || _busy) return h;
        var plan = _plan;
        bool expectBase = V2Mode != null && plan?.NvBase != null && !h.Hdr;
        BaseCheck? chk = null; bool unexpected = false;
        try
        {
            if (expectBase) chk = NvPipeline.Verify(d, LoadBase(plan!.NvBase!));
            else if (V2Mode != null && !h.Hdr && NvPipeline.IsNvidia(d)) unexpected = NvPipeline.State(d).IsActive;
        }
        catch (Exception ex) { chk = new BaseCheck(false, false, 0, ex.Message); }
        var screens = new List<(string, BaseCheck?)>();
        foreach (var e in _cfg.DwmEngine.Screens.Where(e => e.UsesBase && !string.IsNullOrWhiteSpace(e.NvBase)))
        {
            var o = Displays.GetActive().FirstOrDefault(x => x.FriendlyName.Equals(e.Display, StringComparison.OrdinalIgnoreCase));
            if (o == null || o.DevicePath == d.DevicePath) continue;
            try { if (NvPipeline.IsNvidia(o) && Displays.GetColorState(o).Mode != ColorMode.Hdr) screens.Add((e.Display, NvPipeline.Verify(o, NvBase.Load(_cfg.InputPath(e.NvBase!))))); }
            catch (Exception ex) { screens.Add((e.Display, new BaseCheck(false, false, 0, ex.Message))); }
        }
        int luts = 0; bool force = false;
        try
        {
            var dir = Path.Combine(Core.Dwm.DwmInjector.Root, "luts");
            if (Directory.Exists(dir)) luts = Directory.GetFiles(dir, "*.cube").Length;
            force = File.Exists(Path.Combine(Core.Dwm.DwmInjector.Root, "force_composition.on"));
        }
        catch { }
        Core.Dwm.DwmStatus? st = null;
        try { if (Core.Dwm.DwmInjector.IsLoaded() == true) st = Core.Dwm.DwmIpc.QueryStatus(1500); } catch { }
        var missing = new List<string>();
        var def = Def(_cfg.ActiveProfile);
        if (def != null && !def.IsHdr)
            foreach (var f in new[] { def.NvBase, def.Lut3D, def.ResidualLut })
                if (!string.IsNullOrWhiteSpace(f) && !File.Exists(_cfg.InputPath(f))) missing.Add(f);
        foreach (var e in _cfg.DwmEngine.Screens.Where(e => e.Mode is not null and not "none"))
            foreach (var f in new[] { e.UsesBase ? e.NvBase : null, e.SdrLut })
                if (!string.IsNullOrWhiteSpace(f) && !File.Exists(_cfg.InputPath(f))) missing.Add(f);
        DateTime? cal = def == null ? null : _cfg.Calibrations.Where(r => r.Screen == null && r.ProfileId == def.Id && CalibrationHistory.IsActive(_cfg, r)).Select(r => (DateTime?)r.Date).FirstOrDefault();
        return h with
        {
            ExpectBase = expectBase, BaseReadback = chk, UnexpectedBase = unexpected, ScreenBases = screens,
            ExpectedDwmLuts = luts, ExpectedForceComposition = force, Dwm = st, MissingFiles = missing, CalibrationDate = cal,
        };
    }

    /// <summary>Bilan 30 s après le démarrage (après la première application) : notification seulement s'il y a un problème.</summary>
    async Task StartupHealthAsync()
    {
        try
        {
            var items = await ((IAppHost)this).CheckHealthAsync();
            if (Health.Worst(items) == HealthLevel.Bad)
                Notify(L("health.notify") + "\n" + items.First(i => i.Level == HealthLevel.Bad).Text, ToolTipIcon.Warning);
        }
        catch (Exception ex) { Log.Error($"Bilan de santé : {ex.Message}"); }
    }
    string IAppHost.Import(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var inputs = _cfg.ResolveDir(_cfg.InputsDir);
        Directory.CreateDirectory(inputs);
        var dest = Path.Combine(inputs, Path.GetFileName(path));
        if (!Path.GetFullPath(path).Equals(Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(dest)) throw new InvalidOperationException(Loc.Pick($"{Path.GetFileName(dest)} existe déjà dans {inputs} (rien n'est écrasé)", $"{Path.GetFileName(dest)} already exists in {inputs} (nothing is overwritten)"));
            File.Copy(path, dest);
        }
        var def = ActiveSdrProfile();
        string msg;
        switch (ext)
        {
            case ".cube":
                Core.Icc.CubeLut.Load(dest);                       // valide le fichier
                def.Lut3D = Path.GetFileName(dest);
                def.ResidualLut = null;                       // recalculé automatiquement pour la base du profil
                msg = Loc.Pick($"LUT 3D {Path.GetFileName(dest)} → profil {def.Name}", $"3D LUT {Path.GetFileName(dest)} → profile {def.Name}");
                CalibrationHistory.Activate(_cfg, def);
                break;
            case ".nvbase":
                NvBase.Load(dest);
                def.NvBase = Path.GetFileName(dest);
                def.ResidualLut = null;
                msg = Loc.Pick($"base GPU {Path.GetFileName(dest)} → profil {def.Name}", $"GPU base {Path.GetFileName(dest)} → profile {def.Name}");
                CalibrationHistory.Activate(_cfg, def);
                break;
            case ".chc":
            {
                var sc = Scoring.Score(ChcFile.Load(dest).ToSet(), TargetOf(def));
                msg = Loc.Pick($"mesures HCFR : gris {sc.GrayStats}, couleurs {sc.PrimStats}", $"HCFR measurements: greys {sc.GrayStats}, colours {sc.PrimStats}");
                break;
            }
            case ".ti3":
                msg = Loc.Pick($"mesures Argyll : {Ti3File.Load(dest).ToSet().Items.Count} patchs copiés dans {inputs}", $"Argyll measurements: {Ti3File.Load(dest).ToSet().Items.Count} patches copied to {inputs}");
                break;
            default:
                throw new InvalidOperationException(Loc.Pick("format non reconnu (.cube, .nvbase, .chc, .ti3)", "unknown format (.cube, .nvbase, .chc, .ti3)"));
        }
        SaveConfig();
        _ctl?.Invalidate(); _planSig = null;
        Log.Info("Import : " + msg);
        return msg;
    }

    string IAppHost.Export(string folder)
    {
        var def = ActiveSdrProfile();
        var a = ProfileResolver.Resolve(_cfg, def);
        int n = 0;
        foreach (var f in new[] { a.NvBase, a.FullLut, a.ResidualLut })
        {
            if (f == null) continue;
            var dest = Path.Combine(folder, Path.GetFileName(f));
            if (File.Exists(dest)) continue;   // jamais d'écrasement
            File.Copy(f, dest); n++;
        }
        return Loc.Pick($"{n} fichier(s) du profil {def.Name} exporté(s) vers {folder}", $"{n} file(s) of profile {def.Name} exported to {folder}");
    }

    Task<LatencyReport> IAppHost.LatencyTestAsync(GameEntry game, CancellationToken ct) => LatencyTestCoreAsync(game, ct);

    /// <summary>Libère deux ressources ensemble (bail de mesure + sonde).</summary>
    sealed class Both : IDisposable
    {
        readonly IDisposable _a; readonly IDisposable? _b;
        public Both(IDisposable a, IDisposable? b) { _a = a; _b = b; }
        public void Dispose() { try { _b?.Dispose(); } finally { _a.Dispose(); } }
    }
}