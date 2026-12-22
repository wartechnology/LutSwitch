using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using LutSwitch.Core;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Wizard;

namespace LutSwitch.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(n); return true;
    }
}

public sealed class Command : ICommand
{
    readonly Func<object?, Task> _run;
    readonly Func<bool>? _can;
    bool _running;
    public Command(Func<object?, Task> run, Func<bool>? can = null) { _run = run; _can = can; }
    public Command(Action run, Func<bool>? can = null) : this(_ => { run(); return Task.CompletedTask; }, can) { }
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? p) => !_running && (_can?.Invoke() ?? true);
    public async void Execute(object? p) => await ExecuteAsync(p);
    public async Task ExecuteAsync(object? p = null)
    {
        if (!CanExecute(p)) return;
        _running = true; Refresh();
        try { await _run(p); }
        finally { _running = false; Refresh(); }
    }
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class ModeItem : Observable
{
    bool _active;
    public required AppMode? Mode { get; init; }
    public required string Name { get; init; }
    public required string Hint { get; init; }
    public required ICommand Select { get; init; }
    public bool IsActive { get => _active; set => Set(ref _active, value); }
    public bool IsWarning => Mode == AppMode.DwmOnly;
}

public sealed record Choice(string Key, string Label);

/// <summary>Une ligne de « Correction par écran ».</summary>
public sealed class ScreenRow : Observable
{
    readonly MainViewModel _vm;
    readonly ScreenInfo _s;
    Choice? _mode;
    public ScreenRow(MainViewModel vm, ScreenInfo s)
    {
        _vm = vm; _s = s;
        Choices = s.Piloted
            ? AppModes.All.Select(m => new Choice(AppModes.Key(m), Loc.ModeName(m))).ToList()
            : ScreenLut.Modes.Concat(s.Nvidia ? ScreenLut.NvidiaModes : Array.Empty<string>()).Select(m => new Choice(m, Loc.T("scr." + m))).ToList();
        var key = s.Piloted ? (vm.Host.Status.Mode is { } am ? AppModes.Key(am) : null) : Entry()?.Mode ?? (vm.Host.Settings.DwmEngine.KeepOtherMonitorsFromDwmLutGui ? "follow" : "none");
        _mode = Choices.FirstOrDefault(c => c.Key == key);
        PickSdrCommand = new Command(() => Pick(false));
        PickHdrCommand = new Command(() => Pick(true));
        ClearCommand = new Command(() => { if (Entry() is { } e) { e.SdrLut = null; e.HdrLut = null; e.NvBase = null; Save(); } });
        PickBaseCommand = new Command(PickBase);
        ComputeBaseCommand = new Command(async _ => await ComputeBaseAsync(), () => !_computing);
    }
    public string Name => _s.Piloted ? $"{_s.Name} — {Loc.T("scr.piloted")}" : $"{_s.Name} ({_s.Gdi.Replace(@"\\.\", "")})";
    public bool IsOther => !_s.Piloted;
    /// <summary>Explication en clair du mode choisi pour cet écran.</summary>
    public string ModeHint => _mode == null ? "" : _s.Piloted ? (AppModes.Parse(_mode.Key) is { } m ? Loc.ModeHint(m) : "") : Loc.T("scr." + _mode.Key + ".hint");
    public bool IsNvidiaOther => !_s.Piloted && _s.Nvidia;
    public IReadOnlyList<Choice> Choices { get; }
    public ICommand PickSdrCommand { get; }
    public ICommand PickHdrCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand PickBaseCommand { get; }
    public ICommand ComputeBaseCommand { get; }
    bool _computing;
    string _baseStatus = "";
    public string BaseText => Entry()?.NvBase is { Length: > 0 } b ? Loc.F("scr.base", System.IO.Path.GetFileName(b)) + (_baseStatus.Length > 0 ? " — " + _baseStatus : "") : (_baseStatus.Length > 0 ? _baseStatus : Loc.T("scr.base.missing"));

    string? ReferenceLut() => Entry()?.SdrLut is { Length: > 0 } l ? _vm.Host.Settings.InputPath(l) : _s.GuiSdrLut;

    void PickBase()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = Loc.Pick("Base GPU", "GPU base") + " (*.nvbase)|*.nvbase", Title = Loc.T("scr.pickBase") };
        if (dlg.ShowDialog() != true) return;
        SetBase(dlg.FileName);
    }

    void SetBase(string path)
    {
        var e = EnsureEntry();
        e.NvBase = path;
        if (!e.UsesBase) { e.Mode = "gpu"; _mode = Choices.First(c => c.Key == "gpu"); Raise(nameof(Mode)); }
        Save();
    }

    /// <summary>Base GPU sans sonde : profil ICC de l'écran (choisi) + sa LUT de référence. ~20 s, fichiers seulement.</summary>
    async Task ComputeBaseAsync()
    {
        var lut = ReferenceLut();
        if (lut == null || !System.IO.File.Exists(lut)) { _baseStatus = Loc.T("scr.compute.nolut"); Raise(nameof(BaseText)); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = Loc.Pick("Profil ICC", "ICC profile") + " (*.icc;*.icm)|*.icc;*.icm", Title = Loc.T("scr.compute.icc") };
        if (dlg.ShowDialog() != true) return;
        var safe = string.Concat(_s.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var outBase = System.IO.Path.Combine(_vm.Host.Settings.OutputPath, "ecrans", $"{safe}_{System.IO.Path.GetFileNameWithoutExtension(lut)}.nvbase");
        _computing = true; _baseStatus = Loc.T("scr.compute.running"); Raise(nameof(BaseText));
        try
        {
            var icc = dlg.FileName;
            var r = await Task.Run(() => Core.Fit.BaseFromLut.Run(icc, lut, outBase));
            _baseStatus = Loc.F("scr.compute.done", r.Summary);
            SetBase(r.BasePath);
        }
        catch (Exception ex) { _baseStatus = Loc.F("common.error", ex.Message); }
        finally { _computing = false; Raise(nameof(BaseText)); }
    }
    public Choice? Mode
    {
        get => _mode;
        set
        {
            if (value == null || value == _mode) return;
            _mode = value; Raise(); Raise(nameof(ModeHint));
            if (_s.Piloted) { if (AppModes.Parse(value.Key) is { } m) _ = _vm.Host.SelectModeAsync(m); return; }
            EnsureEntry().Mode = value.Key;
            Save();
        }
    }
    public string LutText
    {
        get
        {
            if (_s.Piloted) return "";
            var e = Entry();
            if (e != null && (!string.IsNullOrWhiteSpace(e.SdrLut) || !string.IsNullOrWhiteSpace(e.HdrLut)))
                return Loc.F("scr.lut.custom", $"{System.IO.Path.GetFileName(e.SdrLut ?? "—")} / {System.IO.Path.GetFileName(e.HdrLut ?? "—")}");
            if (_s.GuiSdrLut != null || _s.GuiHdrLut != null)
                return Loc.F("scr.lut.gui", $"{System.IO.Path.GetFileName(_s.GuiSdrLut ?? "—")} / {System.IO.Path.GetFileName(_s.GuiHdrLut ?? "—")}");
            return Loc.T("scr.lut.missing");
        }
    }
    ScreenLut? Entry() => _vm.Host.Settings.DwmEngine.Screens.FirstOrDefault(x => x.Matches(_s.Name, _s.Gdi));
    ScreenLut EnsureEntry()
    {
        if (Entry() is { } e) return e;
        var n = new ScreenLut { Display = _s.Name };
        _vm.Host.Settings.DwmEngine.Screens.Add(n);
        return n;
    }
    void Pick(bool hdr)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "LUT 3D (*.cube)|*.cube", Title = Loc.T(hdr ? "scr.pickHdr" : "scr.pickSdr") };
        if (dlg.ShowDialog() != true) return;
        var e = EnsureEntry();
        if (hdr) e.HdrLut = dlg.FileName; else e.SdrLut = dlg.FileName;
        e.Mode ??= "desk";
        if (_mode?.Key == "none") { _mode = Choices.First(c => c.Key == "desk"); e.Mode = "desk"; Raise(nameof(Mode)); }
        Save();
    }
    void Save() { _vm.Host.SaveSettings(); _vm.AdvancedMessage = Loc.T("adv.screen.saved"); Raise(nameof(LutText)); Raise(nameof(BaseText)); }
}
public sealed record PreviewRow(string Label, string Before, string After);

public sealed class StepItem : Observable
{
    bool _current, _done;
    public required int Index { get; init; }
    public required string Title { get; init; }
    public bool IsCurrent { get => _current; set => Set(ref _current, value); }
    public bool IsDone { get => _done; set => Set(ref _done, value); }
}

public sealed class GameRow : Observable
{
    readonly MainViewModel _vm;
    public GameEntry Entry { get; }
    public GameRow(MainViewModel vm, GameEntry e) { _vm = vm; Entry = e; }
    public string Name => Entry.DisplayName;
    public IReadOnlyList<Choice> Profiles => _vm.SdrProfileChoices;
    public Choice Profile
    {
        get => Profiles.FirstOrDefault(c => c.Key == (Entry.SdrProfile ?? "")) ?? Profiles[0];
        set { Entry.SdrProfile = string.IsNullOrEmpty(value?.Key) ? null : value.Key; _vm.Host.SaveSettings(); Raise(); }
    }
    public bool ForceComposition
    {
        get => Entry.ForceComposition;
        set { Entry.ForceComposition = value; _vm.Host.SaveSettings(); Raise(); }
    }
    string _latency = "";
    public string Latency { get => _latency; set => Set(ref _latency, value); }
}

/// <summary>Modèle de la fenêtre principale (accueil, assistant, vérification, jeux, avancé, aide).</summary>
public sealed class MainViewModel : Observable
{
    public IAppHost Host { get; }
    readonly Action<Action> _ui;

    public MainViewModel(IAppHost host, Action<Action>? ui = null)
    {
        Host = host;
        _ui = ui ?? (a => a());
        InitCalibrations();
        InitHealth();
        Modes = new ObservableCollection<ModeItem>(AppModes.All.Select(m => new ModeItem
        {
            Mode = m, Name = Loc.ModeName(m), Hint = Loc.ModeHint(m), Select = new Command(_ => SelectModeAsync(m)),
        }));
        var hdr = Host.Settings.Hdr;
        if (Host.Settings.Mode == null || hdr.ManageDwmLut && File.Exists(hdr.DwmLutPath))
            Modes.Add(new ModeItem { Mode = null, Name = Loc.T("mode.v1"), Hint = Loc.T("mode.v1.hint"), Select = new Command(_ => SelectModeAsync(null)) });
        RestoreCommand = new Command(() => Host.RestoreAll());
        HdrToggleCommand = new Command(async _ =>
        {
            HdrBusy = true;
            HomeMessage = Loc.T("home.hdr.switching");
            try { HomeMessage = await Host.ToggleHdrAsync(); }
            catch (Exception ex) { HomeMessage = Loc.F("common.error", ex.Message); }
            finally { HdrBusy = false; RefreshStatus(); }
        }, () => !HdrBusy);
        OpenReportCommand = new Command(() => { if (Host.Settings.LastVerification?.Report is { } r) Host.Open(r); }, () => Host.Settings.LastVerification?.Report != null);

        Steps = new ObservableCollection<StepItem>(Enumerable.Range(1, 5).Select(i => new StepItem { Index = i, Title = Loc.T($"wiz.step{i}") }));
        Techs = new[] { DisplayTech.Woled, DisplayTech.QdOled, DisplayTech.Lcd, DisplayTech.LcdWide }
            .Select(t => new Choice(WizardAdvice.Key(t), Loc.T("wiz.tech." + WizardAdvice.Key(t)))).ToList();
        NextCommand = new Command(() => GoTo(Step + 1), () => Step < 5 && !WizardBusy && (Step != 3 || HasResult) && (Step != 4 || HasResult));
        BackCommand = new Command(() => GoTo(Step - 1), () => Step > 1 && !WizardBusy);
        StartCommand = new Command(_ => StartWizardAsync(), () => !MeasureBusy && (PathFull || (PathRefine && CanRefine) || (PathFiles && FilesReady)));
        CancelCommand = new Command(() => _cts?.Cancel(), () => WizardBusy);
        Host.CancelRequested += OnHostCancel;
        ApplyCommand = new Command(_ => ApplyAsync(), () => !WizardBusy && HasResult && !Applied);

        VerifyQuickCommand = new Command(_ => VerifyAsync(false), () => !MeasureBusy);
        VerifyFullCommand = new Command(_ => VerifyAsync(true), () => !MeasureBusy);
        VerifyModesCommand = new Command(_ => VerifyModesAsync(), () => !MeasureBusy);
        CancelVerifyCommand = new Command(() => _cts?.Cancel(), () => VerifyBusy);
        OpenVerifyReportCommand = new Command(() => { if (VerifyReport != null) Host.Open(VerifyReport); }, () => VerifyReport != null);

        SdrProfileChoices = new[] { new Choice("", Loc.T("games.profile.keep")) }
            .Concat(host.Settings.Profiles.Where(p => !p.IsHdr).Select(p => new Choice(p.Id, p.Name))).ToList();
        Games = new ObservableCollection<GameRow>(host.Settings.Games.Select(g => new GameRow(this, g)));
        RemoveGameCommand = new Command(p => { if (p is GameRow r) { Host.Settings.Games.Remove(r.Entry); Games.Remove(r); Host.SaveSettings(); } return Task.CompletedTask; });
        LatencyCommand = new Command(p => p is GameRow r ? LatencyAsync(r) : Task.CompletedTask);

        Languages = new[] { new Choice("auto", Loc.T("adv.language.auto")), new Choice("fr", "Français"), new Choice("en", "English") };
        SaveAdvancedCommand = new Command(SaveAdvanced);
        CheckUpdateCommand = new Command(async _ => await CheckUpdateAsync());

        Host.StatusChanged += (_, _) => _ui(RefreshStatus);
        RefreshStatus();
        GoTo(1);
    }

    // ───────────────────────────── accueil
    public ObservableCollection<ModeItem> Modes { get; }
    public ICommand RestoreCommand { get; }
    public Command OpenReportCommand { get; }
    string _display = "", _modeLine = "", _profileLine = "", _baseLine = "", _dwmLine = "", _hdrLine = "", _lastDe = "";
    bool _baseBad, _busy;
    public string DisplayName { get => _display; set => Set(ref _display, value); }
    public string ModeLine { get => _modeLine; set => Set(ref _modeLine, value); }
    public string ProfileLine { get => _profileLine; set => Set(ref _profileLine, value); }
    public string BaseLine { get => _baseLine; set => Set(ref _baseLine, value); }
    public bool BaseBad { get => _baseBad; set => Set(ref _baseBad, value); }
    public string DwmLine { get => _dwmLine; set => Set(ref _dwmLine, value); }
    public string HdrLine { get => _hdrLine; set => Set(ref _hdrLine, value); }
    public Command HdrToggleCommand { get; }
    bool _hdrBusy;
    public bool HdrBusy { get => _hdrBusy; set { if (Set(ref _hdrBusy, value)) HdrToggleCommand.Refresh(); } }
    string _hdrToggle = "", _homeMsg = "";
    public string HdrToggleLabel { get => _hdrToggle; set => Set(ref _hdrToggle, value); }
    public string HomeMessage { get => _homeMsg; set => Set(ref _homeMsg, value); }
    string _headline = "";
    public string Headline { get => _headline; set => Set(ref _headline, value); }
    public string LastDeltaE { get => _lastDe; set => Set(ref _lastDe, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }
    public bool DwmWarning => Host.Status.Mode == AppMode.DwmOnly;

    public void RefreshStatus()
    {
        Raise(nameof(Smoothing)); Raise(nameof(HasSdrProfile));
        var s = Host.Status;
        DisplayName = s.Display;
        ModeLine = s.Mode is { } m ? Loc.ModeName(m) : Loc.T("mode.v1");
        ProfileLine = s.Profile ?? Loc.T("common.none");
        BaseBad = s.Base is { } b && b.Active && !b.MatrixMatches || s.Base is { Active: false } && s.Mode is AppMode.Hybrid or AppMode.LatencyMin or AppMode.PerGameRules && !s.Hdr;
        BaseLine = s.Base == null ? Loc.T("home.base.off")
            : s.Base.Active && s.Base.MatrixMatches ? Loc.T("home.base.ok")
            : BaseBad ? Loc.F("home.base.bad", s.Base.Detail) : Loc.T("home.base.off");
        DwmLine = string.IsNullOrEmpty(s.Dwm) ? Loc.T("home.dwm.off") : Loc.F("home.dwm.on", s.Dwm);
        HdrLine = s.Hdr ? Loc.T("home.hdr.on") : Loc.T("home.hdr.off");
        Headline = HeadlineText(s);
        HdrToggleLabel = s.Hdr ? Loc.T("home.hdr.toSdr") : Loc.T("home.hdr.toHdr");
        Busy = s.Busy;
        var lv = Host.Settings.LastVerification;
        LastDeltaE = lv == null ? Loc.T("home.lastDe.none")
            : $"{Loc.T("wiz.compute.grays")} {lv.GrayMean:0.00} / {lv.GrayMax:0.00} — {Loc.T("wiz.compute.colors")} {lv.ColorMean:0.00} / {lv.ColorMax:0.00}  ({lv.Profile}, {lv.Date:g})"
              + (lv.BadSteps is { } n && lv.WorstDeviation is { } w && lv.WorstLevel is { } at
                  ? "\n" + (n == 0 ? Loc.F("verify.steps.ok", StepSummary.Worst(w, at)) : Loc.F("verify.steps.bad", n, StepSummary.Worst(w, at))) : "");
        foreach (var it in Modes) it.IsActive = it.Mode == s.Mode;
        Raise(nameof(DwmWarning));
        OpenReportCommand.Refresh();
        CanRefine = Host.Settings.Profiles.Any(p => !string.IsNullOrEmpty(p.NvBase));
    }

    /// <summary>Titre de l'accueil : dit ce qui est actif et si c'est mesuré, jamais « calibré » sans mesure de cette correction-là.</summary>
    string HeadlineText(HostStatus s)
    {
        if (BaseBad) return Loc.T("home.headline.bad");
        bool lut = !string.IsNullOrEmpty(s.Dwm);
        if (s.Hdr) return Loc.T(lut ? "home.headline.hdrLut" : "home.headline.hdr");
        var set = Host.Settings;
        if (s.Base is not { Active: true } && !lut)
            return Loc.T(set.Calibrations.Count > 0 || set.Profiles.Any(p => !string.IsNullOrWhiteSpace(p.NvBase) || !string.IsNullOrWhiteSpace(p.Lut3D)) ? "home.headline.off" : "home.headline.none");
        var def = set.Profiles.FirstOrDefault(p => p.Id == set.ActiveProfile);
        var lv = set.LastVerification;
        if (lv == null || def == null) return Loc.T("home.headline.unverified");
        if (lv.Signature == null) return lv.Profile == def.Name ? Loc.F("home.headline.measured", lv.Date) : Loc.T("home.headline.unverified");
        if (lv.Signature != LastVerification.SignatureOf(s.Mode, def)) return Loc.T("home.headline.unverified");
        return Loc.T(lv.Conform == true ? "home.headline.ok" : "home.headline.out");
    }

    async Task SelectModeAsync(AppMode? m)
    {
        await Host.SelectModeAsync(m);
        RefreshStatus();
    }

    // ───────────────────────────── assistant
    public ObservableCollection<StepItem> Steps { get; }
    public IReadOnlyList<Choice> Techs { get; }
    public Command NextCommand { get; }
    public Command BackCommand { get; }
    public Command StartCommand { get; }
    public Command CancelCommand { get; }
    public Command ApplyCommand { get; }
    int _step;
    public int Step { get => _step; private set { if (Set(ref _step, value)) { Raise(nameof(IsStep1)); Raise(nameof(IsStep2)); Raise(nameof(IsStep3)); Raise(nameof(IsStep4)); Raise(nameof(IsStep5)); } } }
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;

    // mesures complètes déjà faites pour l'écran choisi (ex. calcul interrompu après 20 min de dispread)
    LutSwitch.Core.Wizard.ProfilingReuse.Found? _prevMeasure;
    public bool HasPreviousMeasure => _prevMeasure != null;
    public string PreviousMeasureLabel => _prevMeasure is { } p ? Loc.F("wiz.reuse", p.When, p.Patches) : "";
    public bool RefineBase
    {
        get => Host.Settings.Calibration.RefineBase;
        set { if (Host.Settings.Calibration.RefineBase == value) return; Host.Settings.Calibration.RefineBase = value; Host.SaveSettings(); Raise(); }
    }
    public bool RefineGrays
    {
        get => Host.Settings.Calibration.RefineGrays;
        set { if (Host.Settings.Calibration.RefineGrays == value) return; Host.Settings.Calibration.RefineGrays = value; Host.SaveSettings(); Raise(); }
    }
    /// <summary>Cibles proposées par l'assistant : les profils SDR (sRGB, Rec709, Display P3, P3, Adobe RGB…).</summary>
    public IReadOnlyList<Choice> WizardTargets => Host.Settings.Profiles.Where(p => !p.IsHdr)
        .Select(p => new Choice(p.Id, p.Name.StartsWith("SDR ") ? p.Name[4..] : p.Name)).ToList();
    Choice? _wizTarget;
    public Choice? WizardTarget
    {
        get => _wizTarget ??= WizardTargets.FirstOrDefault(c => c.Key == Host.Settings.ActiveProfile) ?? WizardTargets.FirstOrDefault();
        set
        {
            if (value == null) return;
            _wizTarget = value; Raise();
            // « Affiner » ne vaut que pour une cible déjà calibrée
            CanRefine = (WizardScreen?.Key ?? "") == "" && !string.IsNullOrEmpty(Host.Settings.Profiles.FirstOrDefault(p => p.Id == value.Key)?.NvBase);
        }
    }
    bool _reuse = true;
    public bool ReuseMeasure { get => _reuse; set => Set(ref _reuse, value); }
    void RefreshPreviousMeasure()
    {
        try { _prevMeasure = Host.PreviousMeasure(WizardScreenName); } catch { _prevMeasure = null; }
        Raise(nameof(HasPreviousMeasure)); Raise(nameof(PreviousMeasureLabel));
    }

    public void GoTo(int s)
    {
        Step = Math.Clamp(s, 1, 5);
        if (Step == 3) RefreshPreviousMeasure();
        foreach (var it in Steps) { it.IsCurrent = it.Index == Step; it.IsDone = it.Index < Step; }
        RefreshWizard();
    }

    public Choice Tech
    {
        get => Techs.FirstOrDefault(t => t.Key == WizardAdvice.Key(WizardAdvice.ParseTech(Host.Settings.Calibration.Technology))) ?? Techs[0];
        set { Host.Settings.Calibration.Technology = value.Key; Host.SaveSettings(); Raise(); Raise(nameof(SettingsAdvice)); Raise(nameof(CorrectionHintVisible)); }
    }
    public string? Correction
    {
        get => Host.Settings.Calibration.Correction;
        set { Host.Settings.Calibration.Correction = string.IsNullOrWhiteSpace(value) ? null : value.Trim('"', ' '); Host.SaveSettings(); Raise(); Raise(nameof(CorrectionHintVisible)); }
    }
    // ── corrections de sonde en ligne (base DisplayCAL) : sonde et écran détectés, import direct
    public ObservableCollection<Core.Probe.CorrectionEntry> OnlineCorrections { get; } = new();
    Core.Probe.CorrectionEntry? _onlineSel;
    public Core.Probe.CorrectionEntry? SelectedOnlineCorrection { get => _onlineSel; set { if (Set(ref _onlineSel, value)) _importOnline?.Refresh(); } }
    string _onlineFilter = "";
    /// <summary>Filtre de la liste (modèle, technologie, référence…), ex. « 27GX790 » ou « WOLED ».</summary>
    public string OnlineFilter
    {
        get => _onlineFilter;
        set
        {
            if (!Set(ref _onlineFilter, value ?? "")) return;
            var v = System.Windows.Data.CollectionViewSource.GetDefaultView(OnlineCorrections);
            var words = _onlineFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            v.Filter = words.Length == 0 ? null : o => o is Core.Probe.CorrectionEntry e && words.All(w => (e.Description + " " + e.Technology + " " + e.Display).Contains(w, StringComparison.OrdinalIgnoreCase));
        }
    }
    string _onlineMsg = "";
    public string OnlineMessage { get => _onlineMsg; set => Set(ref _onlineMsg, value); }
    bool _onlineBusy;
    Command? _searchOnline, _importOnline, _openOnline;
    public Command SearchOnlineCommand => _searchOnline ??= new Command(async _ => await SearchOnlineAsync(), () => !_onlineBusy);
    public Command ImportOnlineCommand => _importOnline ??= new Command(ImportOnline, () => SelectedOnlineCorrection != null);
    public Command OpenOnlineCommand => _openOnline ??= new Command(() => Host.Open(Core.Probe.CorrectionsDb.Site));

    async Task SearchOnlineAsync()
    {
        _onlineBusy = true; _searchOnline?.Refresh();
        OnlineCorrections.Clear();
        try
        {
            var screens = Host.Screens();
            var scr = (WizardScreenName is { } n ? screens.FirstOrDefault(s => s.Name == n) : null) ?? screens.FirstOrDefault(s => s.Piloted) ?? screens.FirstOrDefault();
            OnlineMessage = Loc.T("wiz.online.detecting");
            string? ins = Host.ArgyllBin() is { } bin ? await Core.Probe.CorrectionsDb.DetectInstrumentAsync(bin) : null;
            OnlineMessage = Loc.T("wiz.online.searching");
            var (list, exact) = await Core.Probe.CorrectionsDb.SearchAsync(scr?.PnpId, scr?.Name, ins);
            foreach (var e in list.Take(200)) OnlineCorrections.Add(e);
            SelectedOnlineCorrection = OnlineCorrections.FirstOrDefault();
            OnlineMessage = Loc.F("wiz.online.found", list.Count, scr?.Name ?? "?", scr?.PnpId ?? "?", ins ?? Loc.T("wiz.online.noprobe"))
                + (exact || list.Count == 0 ? "" : " " + Loc.T("wiz.online.brand"));
        }
        catch (Exception ex) { OnlineMessage = Loc.F("common.error", ex.Message); }
        finally { _onlineBusy = false; _searchOnline?.Refresh(); }
    }

    void ImportOnline()
    {
        if (SelectedOnlineCorrection is not { } e) return;
        try
        {
            var path = Core.Probe.CorrectionsDb.Import(e);
            Correction = path;
            OnlineMessage = Loc.F("wiz.online.imported", System.IO.Path.GetFileName(path));
        }
        catch (Exception ex) { OnlineMessage = Loc.F("common.error", ex.Message); }
    }

    public bool CorrectionHintVisible => WizardAdvice.CorrectionRecommended(WizardAdvice.ParseTech(Host.Settings.Calibration.Technology)) && string.IsNullOrEmpty(Correction);
    public string ArgyllStatus => Host.ArgyllBin() is { } b ? Loc.F("wiz.probe.argyll.found", b) : Loc.T("wiz.probe.argyll.missing");
    public bool ArgyllMissing => Host.ArgyllBin() == null;
    public string SettingsAdvice => WizardAdvice.SettingsText(WizardAdvice.ParseTech(Host.Settings.Calibration.Technology));
    public string QuickLabel => Loc.F("wiz.measure.quick", WizardAdvice.Minutes(WizardAdvice.Estimate(WizardPath.Refine, Host.Settings.Calibration)));
    public string FullLabel => Loc.F("wiz.measure.full", WizardAdvice.Minutes(WizardAdvice.Estimate(WizardPath.Full, Host.Settings.Calibration)));
    bool _canRefine, _wizBusy, _applied;
    string _path = "refine";   // refine | full | files
    public bool CanRefine { get => _canRefine; set { if (Set(ref _canRefine, value)) { if (!value && PathRefine) PathFull = true; StartCommand?.Refresh(); } } }
    void SetPath(string p)
    {
        if (_path == p) return;
        _path = p;
        Raise(nameof(PathFull)); Raise(nameof(PathRefine)); Raise(nameof(PathFiles));
        StartCommand?.Refresh();
    }
    public bool PathFull { get => _path == "full"; set { if (value) SetPath("full"); } }
    public bool PathRefine { get => _path == "refine"; set { if (value) SetPath("refine"); } }
    /// <summary>Sans sonde : base GPU calculée depuis un profil ICC et une LUT existants (DisplayCAL…), écran NVIDIA non piloté.</summary>
    public bool PathFiles { get => _path == "files"; set { if (value) SetPath("files"); } }

    // ── base sans sonde (profil + LUT existants)
    ScreenInfo? SelectedScreenInfo()
    {
        try { var all = Host.Screens(); return WizardScreenName is { } n ? all.FirstOrDefault(s => s.Name == n) : all.FirstOrDefault(s => s.Piloted); }
        catch { return null; }
    }
    public bool CanFiles => SelectedScreenInfo() is { Piloted: false, Nvidia: true };
    string _filesIcc = "", _filesLut = "", _filesSummary = "";
    public string FilesIcc { get => _filesIcc; set { if (Set(ref _filesIcc, value ?? "")) StartCommand?.Refresh(); } }
    public string FilesLut { get => _filesLut; set { if (Set(ref _filesLut, value ?? "")) StartCommand?.Refresh(); } }
    public string FilesSummary { get => _filesSummary; set { if (Set(ref _filesSummary, value)) Raise(nameof(FilesSummaryVisible)); } }
    public bool FilesSummaryVisible => FilesSummary.Length > 0;
    bool FilesReady => System.IO.File.Exists(FilesIcc) && System.IO.File.Exists(FilesLut);
    Core.Fit.BaseFromLutResult? _filesResult;
    bool HasResult => Outcome != null || _filesResult != null;
    Command? _pickIcc, _pickLut;
    public Command PickFilesIccCommand => _pickIcc ??= new Command(() => { if (PickFile(Loc.Pick("Profil ICC", "ICC profile") + " (*.icc;*.icm)|*.icc;*.icm", Loc.T("scr.compute.icc")) is { } p) FilesIcc = p; });
    public Command PickFilesLutCommand => _pickLut ??= new Command(() => { if (PickFile(Loc.Pick("LUT 3D", "3D LUT") + " (*.cube)|*.cube", Loc.T("wiz.files.lut")) is { } p) FilesLut = p; });
    static string? PickFile(string filter, string title)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = filter, Title = title };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    async Task ComputeFromFilesAsync()
    {
        var name = WizardScreenName!;
        var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var outBase = System.IO.Path.Combine(Host.Settings.OutputPath, "ecrans", $"{safe}_{System.IO.Path.GetFileNameWithoutExtension(FilesLut)}.nvbase");
        string icc = FilesIcc, lut = FilesLut;
        WizardMessage = Loc.T("scr.compute.running");
        _filesResult = await Task.Run(() => Core.Fit.BaseFromLut.Run(icc, lut, outBase, log: m => _ui(() => WizardMessage = m), ct: _cts!.Token));
        FilesSummary = Loc.F("scr.compute.done", _filesResult.Summary);
    }

    // ── correction choisie pour un autre écran à la fin de l'assistant
    public bool IsOtherScreen => WizardScreenName != null;
    IReadOnlyList<Choice>? _scrModes;
    public IReadOnlyList<Choice> ScreenModeChoices => _scrModes ??= BuildScreenModes();
    IReadOnlyList<Choice> BuildScreenModes()
    {
        var keys = SelectedScreenInfo() is { Nvidia: true } ? new[] { "gpu", "hybrid", "desk", "force" } : new[] { "desk", "force" };
        return keys.Select(k => new Choice(k, Loc.T("scr." + k))).ToList();
    }
    Choice? _scrMode;
    public Choice? ScreenModeChoice { get => _scrMode ??= ScreenModeChoices.FirstOrDefault(); set => Set(ref _scrMode, value); }
    public bool WizardBusy { get => _wizBusy; set { if (Set(ref _wizBusy, value)) { RefreshWizard(); RefreshMeasureCommands(); } } }
    bool MeasureBusy => WizardBusy || VerifyBusy || CalBusy;
    /// <summary>Une seule mesure à la fois (assistant, vérification, affinage partagent la sonde et l'annulation) : message si une autre est en cours.</summary>
    string? OtherMeasure => WizardBusy || VerifyBusy || CalBusy ? Loc.T("measure.other") : _setup?.Lease != null && Outcome != null && !Applied ? Loc.T("measure.pendingApply") : null;
    void RefreshMeasureCommands()
    {
        VerifyQuickCommand?.Refresh(); VerifyFullCommand?.Refresh(); VerifyModesCommand?.Refresh(); CancelVerifyCommand?.Refresh();
        StartCommand?.Refresh(); RefineCalCommand?.Refresh(); RefineBaseCommand?.Refresh(); CancelCalCommand?.Refresh();
    }

    public bool Applied { get => _applied; set => Set(ref _applied, value); }
    string _wizMsg = "", _applyMsg = "";
    double _wizFrac = double.NaN;
    public string WizardMessage { get => _wizMsg; set => Set(ref _wizMsg, value); }
    public double WizardFraction { get => _wizFrac; set { if (Set(ref _wizFrac, value)) Raise(nameof(WizardIndeterminate)); } }
    public bool WizardIndeterminate => double.IsNaN(WizardFraction);
    public string ApplyMessage { get => _applyMsg; set => Set(ref _applyMsg, value); }
    public WizardOutcome? Outcome { get; private set; }
    WizardSetup? _setup;

    // Écran à calibrer : l'écran piloté (clé vide) ou un autre écran (nom).
    IReadOnlyList<Choice>? _wizScreens;
    Choice? _wizScreen;
    public IReadOnlyList<Choice> WizardScreens => _wizScreens ??= BuildWizardScreens();
    IReadOnlyList<Choice> BuildWizardScreens()
    {
        try
        {
            var list = Host.Screens().OrderByDescending(s => s.Piloted)
                .Select(s => new Choice(s.Piloted ? "" : s.Name, s.Piloted ? $"{s.Name} — {Loc.T("scr.piloted")}" : s.Nvidia ? $"{s.Name} — {Loc.T("wiz.screen.nv")}" : $"{s.Name} — {Loc.T("wiz.screen.dwm")}"))
                .ToList();
            if (list.Count > 0) return list;
        }
        catch { }
        return new List<Choice> { new("", Loc.T("scr.piloted")) };
    }
    public Choice? WizardScreen
    {
        get => _wizScreen ??= WizardScreens.FirstOrDefault();
        set
        {
            if (value == null || !Set(ref _wizScreen, value)) return;
            CanRefine = value.Key == "" && Host.Settings.Profiles.Any(p => !string.IsNullOrEmpty(p.NvBase));
            if (value.Key != "" && PathRefine) PathFull = true;
            if (!CanFiles && PathFiles) PathFull = true;
            // la recherche de corrections et la LUT de référence dépendent de l'écran
            OnlineCorrections.Clear(); OnlineMessage = "";
            var info = SelectedScreenInfo();
            var entry = value.Key == "" ? null : Host.Settings.DwmEngine.Screens.FirstOrDefault(x => x.Display.Equals(value.Key, StringComparison.OrdinalIgnoreCase));
            FilesLut = entry?.SdrLut is { Length: > 0 } l ? Host.Settings.InputPath(l) : info?.GuiSdrLut ?? "";
            _scrModes = null; _scrMode = null;
            Raise(nameof(CanFiles)); Raise(nameof(IsOtherScreen)); Raise(nameof(ScreenModeChoices)); Raise(nameof(ScreenModeChoice));
        }
    }
    string? WizardScreenName => string.IsNullOrEmpty(WizardScreen?.Key) ? null : WizardScreen!.Key;
    public ObservableCollection<PreviewRow> Preview { get; } = new();
    CancellationTokenSource? _cts;

    void RefreshWizard()
    {
        NextCommand?.Refresh(); BackCommand?.Refresh(); StartCommand?.Refresh(); CancelCommand?.Refresh(); ApplyCommand?.Refresh();
    }

    public async Task StartWizardAsync()
    {
        if (MeasureBusy) { WizardMessage = Loc.T("measure.other"); return; }
        WizardBusy = true; Outcome = null; _filesResult = null; FilesSummary = ""; Applied = false; Preview.Clear(); ApplyMessage = "";
        _cts = new CancellationTokenSource();
        ReleaseSetup();
        bool ok = false;
        try
        {
            if (PathFiles)
            {
                await ComputeFromFilesAsync();
                WizardMessage = ""; WizardBusy = false; ok = true;
                GoTo(4);
                return;
            }
            // Confirmation obligatoire de l'écran : fenêtre posée sur l'écran choisi, à déplacer si besoin (fournie par la vue)
            if (ConfirmScreen != null)
            {
                var gdi = ConfirmScreen(SelectedScreenInfo()?.Gdi);
                if (gdi == null) { WizardMessage = Loc.T("wiz.cancelled"); return; }
                PickScreenByGdi(gdi);
                if (SelectedScreenInfo()?.Gdi?.Equals(gdi, StringComparison.OrdinalIgnoreCase) != true) return;   // écran inutilisable (message déjà affiché)
                var reused = _prevMeasure?.Ti3;
                RefreshPreviousMeasure();                     // l'écran a pu changer : ne jamais réutiliser les mesures d'un autre écran
                if (PathFull && ReuseMeasure && reused != null && _prevMeasure?.Ti3 != reused) { WizardMessage = Loc.T("wiz.reuse.changed"); return; }
            }
            _setup = await Host.CreateWizardAsync(WizardScreenName, PathFull && ReuseMeasure ? _prevMeasure?.Ti3 : null, WizardTarget?.Key);
            var prog = new Progress<WizardProgress>(p => _ui(() => { WizardMessage = p.Message; WizardFraction = p.Fraction; }));
            Outcome = await _setup.Wizard.RunAsync(PathFull ? WizardPath.Full : WizardPath.Refine, _setup.Target, _setup.OutputDir,
                _setup.Icc, _setup.CurrentBase, _setup.Lut, prog, _cts.Token);
            FillPreview(Outcome);
            WizardMessage = "";
            WizardBusy = false;
            ok = true;
            GoTo(4);
        }
        catch (OperationCanceledException) { WizardMessage = Loc.T("wiz.cancelled"); }
        catch (Exception ex) { WizardMessage = Loc.F("common.error", ex.Message); }
        finally
        {
            WizardBusy = false; WizardFraction = double.NaN;
            if (!ok) ReleaseSetup();
        }
    }

    void OnHostCancel() => _ui(() => _cts?.Cancel());

    /// <summary>Fenêtre de confirmation de l'écran (vue) : reçoit l'écran présélectionné, renvoie l'écran choisi ou null (annulé).</summary>
    public Func<string?, string?>? ConfirmScreen { get; set; }

    /// <summary>Fenêtre fermée : toute mesure en cours est annulée.</summary>
    public void Detach()
    {
        Host.CancelRequested -= OnHostCancel;
        _cts?.Cancel();
    }

    /// <summary>Écran choisi par la fenêtre à placer (\\.\DISPLAYn).</summary>
    public void PickScreenByGdi(string gdi)
    {
        var s = Host.Screens().FirstOrDefault(x => x.Gdi.Equals(gdi, StringComparison.OrdinalIgnoreCase));
        var c = s == null ? null : WizardScreens.FirstOrDefault(x => x.Key == (s.Piloted ? "" : s.Name));
        if (c == null) { WizardMessage = Loc.F("wiz.place.unknown", gdi.Replace(@"\\.\", "")); return; }
        WizardScreen = c;
        WizardMessage = Loc.F("wiz.place.chosen", c.Label);
    }

    /// <summary>Rend la main au tray (fenêtre de mires fermée, réconciliation reprise).</summary>
    public void ReleaseSetup()
    {
        var l = _setup?.Lease;
        if (l == null) return;
        try { l.Dispose(); } catch { }
        _setup = _setup! with { Lease = null };
    }

    void FillPreview(WizardOutcome o)
    {
        Preview.Clear();
        if (o.Preview is not { } p) return;
        static string S(Stats s) => $"{s.Mean:0.00} / {s.Max:0.00}";
        Preview.Add(new PreviewRow(Loc.T("wiz.compute.grays") + " — " + Loc.T("wiz.compute.game"), S(p.Before.GrayStats), S(p.Game.GrayStats)));
        Preview.Add(new PreviewRow(Loc.T("wiz.compute.colors") + " — " + Loc.T("wiz.compute.game"), S(p.Before.PrimStats), S(p.Game.PrimStats)));
        if (p.Desktop != null)
        {
            Preview.Add(new PreviewRow(Loc.T("wiz.compute.grays") + " — " + Loc.T("wiz.compute.desktop"), S(p.Before.GrayStats), S(p.Desktop.GrayStats)));
            Preview.Add(new PreviewRow(Loc.T("wiz.compute.colors") + " — " + Loc.T("wiz.compute.desktop"), S(p.Before.PrimStats), S(p.Desktop.PrimStats)));
        }
        if (p.MeasuredGraysStart is { } a && p.MeasuredGraysEnd is { } b)
            Preview.Add(new PreviewRow(Loc.T("wiz.compute.grays") + Loc.Pick(" (sonde)", " (probe)"), S(a), S(b)));
        if (o.GrayRefine is { History.Count: > 0 } g)
            Preview.Add(new PreviewRow(Loc.T("wiz.compute.refine"), $"{g.History[0].GrayMean:0.00} / {g.History[0].GrayMax:0.00}", $"{g.GrayMean:0.00} / {g.GrayMax:0.00}"));
    }

    public async Task ApplyAsync()
    {
        if (!HasResult) return;
        if (_filesResult != null) { CommitFilesBase(); return; }
        if (Outcome == null || _setup == null) return;
        WizardBusy = true; ApplyMessage = Loc.T("common.busy");
        _cts = new CancellationTokenSource();
        try
        {
            if (_setup.Screen is { } screen)
            {
                await CommitScreenAsync(screen, _setup, Outcome);
                return;
            }
            if (!_setup.Nvidia)
            {
                // écran piloté hors NVIDIA : LUT 3D seulement (pas de base GPU), mode DWM seul
                CalibrationHistory.Keep(Host.Settings, _setup.Profile);
                Outcome.BaseFile = null; Outcome.Residual = null;
                _setup.Profile.NvBase = null; _setup.Profile.ResidualLut = null;   // aucune base GPU possible sur cet écran
                CalibrationWizard.Commit(Host.Settings, _setup.Profile, Outcome);
                RecordCalibration(null, _setup.Profile.Id, "assistant", null, Outcome.Lut, null, Outcome.Report, null);
                if (AppModes.Parse(Host.Settings.Mode) is not AppMode.DwmOnly) Host.Settings.Mode = AppModes.Key(AppMode.DwmOnly);
                Host.SaveSettings();
                Host.WizardCommitted(Outcome);
                Applied = true;
                ApplyMessage = Loc.F("wiz.screen.lutdone", System.IO.Path.GetFileName(Outcome.Lut ?? "—"));
                RefreshStatus();
                return;
            }
            var v = await _setup.Wizard.ApplyAndVerifyAsync(Outcome, _setup.Target, _setup.CurrentBase, null, _cts.Token);
            CalibrationHistory.Keep(Host.Settings, _setup.Profile);
            CalibrationWizard.Commit(Host.Settings, _setup.Profile, Outcome);
            RecordCalibration(null, _setup.Profile.Id, "assistant", Outcome.BaseFile, Outcome.Lut, Outcome.Residual, Outcome.Report, v.Score);
            Host.SaveSettings();
            Host.WizardCommitted(Outcome);
            Applied = true;
            ApplyMessage = Loc.F("wiz.apply.done", v.Score.GrayStats, v.Score.PrimStats);
            RefreshStatus();
            if (Host.Settings.Calibration.FinalModeCheck)
            {
                // vérification finale dans chaque mode (la sonde de l'assistant est rendue d'abord : la vérification prend la main)
                var pid = _setup.Profile.Id;
                ReleaseSetup();
                var done = ApplyMessage;
                var prog = new Progress<string>(m => _ui(() => { if (VerifyBusy) ApplyMessage = done + "\n" + m; }));
                VerifyFraction = double.NaN;
                VerifyBusy = true;                                // boutons « Vérifier » bloqués pendant ce temps
                try { ApplyMessage = done + "\n" + await FinalCheckAsync(pid, prog, _cts.Token); }
                finally { VerifyBusy = false; }
            }
        }
        catch (OperationCanceledException) { ApplyMessage = Loc.T("wiz.cancelled"); }
        catch (Exception ex) { ApplyMessage = ex.Message; }
        finally { WizardBusy = false; ReleaseSetup(); }
    }

    /// <summary>
    /// Fin de l'assistant sur un autre écran : écran NVIDIA = base appliquée + vérifiée puis rattachée (mode Base GPU) ;
    /// écran hors NVIDIA = LUT rattachée (mode LUT DWM bureau seulement). Rien n'est écrasé : nouveaux fichiers dans profiles\ecrans.
    /// </summary>
    ScreenLut ScreenEntry(string screen)
    {
        var entry = Host.Settings.DwmEngine.Screens.FirstOrDefault(x => x.Display.Equals(screen, StringComparison.OrdinalIgnoreCase));
        if (entry == null) { entry = new ScreenLut { Display = screen }; Host.Settings.DwmEngine.Screens.Add(entry); }
        return entry;
    }

    /// <summary>Base sans sonde : rattachée à l'écran avec la correction choisie ; le tray l'applique et la relit aussitôt.</summary>
    void CommitFilesBase()
    {
        var entry = ScreenEntry(WizardScreenName!);
        CalibrationHistory.Keep(Host.Settings, entry);
        entry.NvBase = _filesResult!.BasePath;
        entry.SdrLut = FilesLut;
        RecordCalibration(entry.Display, null, "fichiers", entry.NvBase, entry.SdrLut, null, null, null);
        entry.Mode = ScreenModeChoice?.Key ?? "gpu";
        Host.SaveSettings();
        Applied = true;
        ApplyMessage = Loc.F("wiz.files.done", System.IO.Path.GetFileName(entry.NvBase), ScreenModeChoice?.Label ?? "");
        _screens = null; Raise(nameof(ScreenRows));
    }

    async Task CommitScreenAsync(string screen, WizardSetup setup, WizardOutcome o)
    {
        var entry = ScreenEntry(screen);
        CalibrationHistory.Keep(Host.Settings, entry);
        if (o.Lut != null) entry.SdrLut = o.Lut;
        var mode = ScreenModeChoice?.Key ?? (setup.Nvidia ? "gpu" : "desk");
        if (setup.Nvidia && mode is "gpu" or "hybrid")
        {
            var v = await setup.Wizard.ApplyAndVerifyAsync(o, setup.Target, null, null, _cts!.Token);
            entry.NvBase = o.BaseFile;
            entry.Mode = mode;
            ApplyMessage = Loc.F("wiz.apply.done", v.Score.GrayStats, v.Score.PrimStats);
            RecordCalibration(screen, null, "assistant", o.BaseFile, o.Lut, null, o.Report, v.Score);
        }
        else
        {
            if (setup.Nvidia && o.BaseFile != null) entry.NvBase = o.BaseFile;   // gardée pour pouvoir passer en Base GPU plus tard
            entry.Mode = mode;
            ApplyMessage = Loc.F("wiz.screen.lutdone", System.IO.Path.GetFileName(o.Lut ?? "—"));
            RecordCalibration(screen, null, "assistant", entry.NvBase, o.Lut, null, o.Report, null);
        }
        Host.SaveSettings();
        Host.WizardCommitted(o);
        Applied = true;
        _screens = null; Raise(nameof(ScreenRows));
    }

    // ───────────────────────────── bilan de santé
    public sealed class HealthRow
    {
        public required HealthItem Item { get; init; }
        public HealthLevel Level => Item.Level;
        public string Icon => Item.Level switch { HealthLevel.Ok => "✔", HealthLevel.Warn => "⚠", _ => "✖" };
        public string Text => Item.Text;
        public bool HasAction => Item.Action != null;
        public string ActionLabel => Item.Action == null ? "" : Loc.T("health.act." + Item.Action);
    }

    public ObservableCollection<HealthRow> HealthRows { get; } = new();
    public Command HealthRefreshCommand { get; private set; } = null!;
    public Command HealthActionCommand { get; private set; } = null!;
    HealthLevel _healthLevel;
    public HealthLevel HealthLevel { get => _healthLevel; set { if (Set(ref _healthLevel, value)) Raise(nameof(HealthSummary)); } }
    public string HealthSummary => Loc.T("health.sum." + HealthLevel.ToString().ToLowerInvariant());
    bool _healthBusy;
    public bool HealthBusy { get => _healthBusy; set { if (Set(ref _healthBusy, value)) HealthRefreshCommand.Refresh(); } }
    /// <summary>Navigation vers un onglet (fournie par la vue).</summary>
    public Action<int>? Navigate { get; set; }

    void InitHealth()
    {
        HealthRefreshCommand = new Command(_ => RefreshHealthAsync(), () => !HealthBusy);
        HealthActionCommand = new Command(async p =>
        {
            if (p is not HealthRow r) return;
            switch (r.Item.Action)
            {
                case "reapply":
                    Host.Reapply();
                    await Task.Delay(4000);
                    await RefreshHealthAsync();
                    RefreshStatus();
                    break;
                case "autodisplay":
                    Host.Settings.Display = "";
                    Host.SaveSettings();
                    Host.Reapply();
                    await Task.Delay(3000);
                    await RefreshHealthAsync();
                    RefreshStatus();
                    break;
                case "calibrations":
                case "refine":
                    RefreshCalibrations();
                    Navigate?.Invoke(3);
                    break;
            }
        });
    }

    public async Task RefreshHealthAsync()
    {
        HealthBusy = true;
        try
        {
            var items = await Host.CheckHealthAsync();
            HealthRows.Clear();
            foreach (var i in items.OrderByDescending(i => i.Level)) HealthRows.Add(new HealthRow { Item = i });
            HealthLevel = Health.Worst(items);
        }
        catch (Exception ex) { HealthRows.Clear(); HealthRows.Add(new HealthRow { Item = new HealthItem(HealthLevel.Warn, ex.Message) }); HealthLevel = HealthLevel.Warn; }
        finally { HealthBusy = false; }
    }
    // ───────────────────────────── calibrations (historique)
    public sealed class CalRow
    {
        public required CalibrationRecord Record { get; init; }
        public required string Title { get; init; }
        public required string Target { get; init; }
        public required string Scores { get; init; }
        public required string Files { get; init; }
        public bool IsActive { get; init; }
        public bool IsInactive => !IsActive;
        public bool HasLut => Record.Lut3D != null;
        public bool HasBase => Record.NvBase != null;
    }

    public ObservableCollection<CalRow> CalRows { get; } = new();
    public Command UseCalCommand { get; private set; } = null!;
    public Command OpenCalCommand { get; private set; } = null!;
    public Command ForgetCalCommand { get; private set; } = null!;
    public Command RefineCalCommand { get; private set; } = null!;
    public Command RefineBaseCommand { get; private set; } = null!;
    public Command CancelCalCommand { get; private set; } = null!;
    bool _calBusy;
    public bool CalBusy { get => _calBusy; set { if (Set(ref _calBusy, value)) RefreshMeasureCommands(); } }
    string _calMsg = "";
    public string CalMessage { get => _calMsg; set => Set(ref _calMsg, value); }

    void InitCalibrations()
    {
        UseCalCommand = new Command(p => { if (p is CalRow r) UseCalibration(r.Record); return Task.CompletedTask; });
        OpenCalCommand = new Command(p =>
        {
            if (p is CalRow r && (r.Record.NvBase ?? r.Record.Lut3D) is { } f) Host.Open(System.IO.Path.GetDirectoryName(f)!);
            return Task.CompletedTask;
        });
        RefineCalCommand = new Command(p => p is CalRow r ? RefineGraysAsync(r) : Task.CompletedTask, () => !MeasureBusy);
        RefineBaseCommand = new Command(p => p is CalRow r ? RefineAsync(r, true) : Task.CompletedTask, () => !MeasureBusy);
        CancelCalCommand = new Command(() => _cts?.Cancel(), () => CalBusy);
        ForgetCalCommand = new Command(p =>
        {
            if (p is CalRow { IsActive: false } r) { Host.Settings.Calibrations.Remove(r.Record); Host.SaveSettings(); RefreshCalibrations(); CalMessage = Loc.T("cal.forgotten"); }
            return Task.CompletedTask;
        });
    }

    string PilotedName()
    {
        try { return Host.Screens().FirstOrDefault(s => s.Piloted)?.Name ?? Host.Settings.Display; } catch { return Host.Settings.Display; }
    }

    public void RefreshCalibrations()
    {
        var s = Host.Settings;
        var piloted = PilotedName();
        if (!s.CalibrationsSeeded) { try { CalibrationHistory.Seed(s, piloted); Host.SaveSettings(); } catch { } }
        static string F(double? a, double? b) => a is { } x && b is { } y ? $"{x:0.00} / {y:0.00}" : "—";
        static string N(string? f) => string.IsNullOrWhiteSpace(f) ? "—" : System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f)) is { Length: > 0 } d && d.StartsWith("calibration-") ? d + "\\" + System.IO.Path.GetFileName(f) : System.IO.Path.GetFileName(f);
        CalRows.Clear();
        foreach (var r in s.Calibrations.OrderByDescending(x => x.Date))
        {
            var prof = s.Profiles.FirstOrDefault(p => p.Id == r.ProfileId)?.Name;
            CalRows.Add(new CalRow
            {
                Record = r,
                Title = $"{r.Date:g}" + (r.Name is { Length: > 0 } n ? "  —  " + n : "") + "  ·  " + Loc.T("cal.src." + r.Source),
                Target = r.Screen == null ? $"{piloted} · {prof ?? "?"}" : r.Screen,
                Scores = Loc.F("cal.scores", F(r.GrayMean, r.GrayMax), F(r.ColorMean, r.ColorMax)),
                Files = Loc.F("cal.files", N(r.NvBase), N(r.Lut3D)),
                IsActive = CalibrationHistory.IsActive(s, r),
            });
        }
    }

    void UseCalibration(CalibrationRecord r)
    {
        try
        {
            CalibrationHistory.Use(Host.Settings, r);
            Host.SaveSettings();
            Host.Reapply();
            RefreshCalibrations();
            _screens = null; Raise(nameof(ScreenRows));
            CalMessage = Loc.F("cal.used", r.Date);
            RefreshStatus();
        }
        catch (Exception ex) { CalMessage = ex.Message; }
    }

    /// <summary>
    /// Nouvelle LUT = couleurs de cette calibration + gris d'une autre correction (.cube ou .nvbase), ajoutée à la liste
    /// (même base GPU) sans être mise en service ; le fichier d'origine n'est pas modifié.
    /// </summary>
    public async Task AnchorGraysAsync(CalRow row, string reference)
    {
        var r = row.Record;
        if (r.Lut3D == null) return;
        CalMessage = Loc.T("common.busy");
        try
        {
            var src = System.IO.Path.GetFileNameWithoutExtension(reference);
            var dir = System.IO.Path.GetDirectoryName(r.Lut3D)!;
            var safe = string.Concat(src.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var dest = System.IO.Path.Combine(dir, $"{System.IO.Path.GetFileNameWithoutExtension(r.Lut3D)}_gris-{safe}.cube");
            string? baseDest = null;
            await Task.Run(() =>
            {
                var lut = LutSwitch.Core.Icc.CubeLut.Load(r.Lut3D);
                var res = LutSwitch.Core.Fit.GrayAnchor.Apply(lut, LutSwitch.Core.Fit.GrayAnchor.Reference(reference), title: $"LutSwitch gris de {src}");
                res.Save(dest);
                // la base GPU (jeux) reçoit les mêmes gris
                if (r.NvBase != null && System.IO.File.Exists(r.NvBase))
                {
                    baseDest = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(r.NvBase)!, $"{System.IO.Path.GetFileNameWithoutExtension(r.NvBase)}_gris-{safe}.nvbase");
                    LutSwitch.Core.Fit.GrayRefiner.AnchorBase(LutSwitch.Core.Nvidia.NvBase.Load(r.NvBase), res, $"gris repris de {src}").Save(baseDest);
                }
            });
            CalibrationHistory.Add(Host.Settings, new CalibrationRecord
            {
                Screen = r.Screen, ProfileId = r.ProfileId, Source = "gris", Name = Loc.F("cal.anchor.name", src),
                NvBase = baseDest ?? r.NvBase, Lut3D = dest,
            });
            Host.SaveSettings();
            RefreshCalibrations();
            CalMessage = Loc.F("cal.anchor.done", System.IO.Path.GetFileName(dest));
        }
        catch (Exception ex) { CalMessage = ex.Message; }
    }

    /// <summary>Affinage des gris à la sonde (après confirmation de l'écran) : nouvelle calibration ajoutée à la liste.</summary>
    Task RefineGraysAsync(CalRow row) => RefineAsync(row, false);

    async Task RefineAsync(CalRow row, bool baseOnly)
    {
        var r = row.Record;
        if (OtherMeasure is { } other) { CalMessage = other; return; }
        ScreenInfo? scr;
        try { scr = Host.Screens().FirstOrDefault(s => r.Screen == null ? s.Piloted : s.Name.Equals(r.Screen, StringComparison.OrdinalIgnoreCase)); } catch { scr = null; }
        if (scr == null) { CalMessage = Loc.T("cal.refine.noscreen"); return; }
        if (ConfirmScreen != null)
        {
            var gdi = ConfirmScreen(scr.Gdi);
            if (gdi == null) { CalMessage = Loc.T("wiz.cancelled"); return; }
            if (!gdi.Equals(scr.Gdi, StringComparison.OrdinalIgnoreCase)) { CalMessage = Loc.F("cal.refine.otherscreen", scr.Name); return; }
        }
        CalBusy = true;
        _cts = new CancellationTokenSource();
        CalMessage = Loc.T(baseOnly ? "cal.base.start" : "cal.refine.start");
        try
        {
            bool wasActive = CalibrationHistory.IsActive(Host.Settings, r);
            var prog = new Progress<string>(m => _ui(() => { if (CalBusy) CalMessage = m; }));
            var rec = baseOnly ? await Host.RefineBaseAsync(r, prog, _cts.Token) : await Host.RefineGraysAsync(r, prog, _cts.Token);
            CalibrationHistory.Add(Host.Settings, rec);
            Host.SaveSettings();
            if (wasActive)
            {
                // calibration en service affinée : le résultat la remplace (l'ancienne reste dans la liste pour revenir en arrière)
                UseCalibration(rec);
                CalMessage = Loc.F("cal.refine.done.used", rec.Name ?? "");
            }
            else
            {
                RefreshCalibrations();
                CalMessage = Loc.F("cal.refine.done", rec.Name ?? "");
            }
        }
        catch (OperationCanceledException) { CalMessage = Loc.T("wiz.cancelled"); }
        catch (Exception ex) { CalMessage = ex.Message; }
        finally { CalBusy = false; }
    }

    /// <summary>Base (.nvbase) ou LUT (.cube) ajoutée à la main pour l'écran piloté (profil SDR actif).</summary>
    public void AddCalibrationFile(string path)
    {
        var s = Host.Settings;
        var prof = s.Profiles.FirstOrDefault(p => (p.Id == s.ActiveProfile || p.Id == s.LastSdrProfile) && !p.IsHdr) ?? s.Profiles.First(p => !p.IsHdr);
        bool isBase = path.EndsWith(".nvbase", StringComparison.OrdinalIgnoreCase);
        var r = new CalibrationRecord
        {
            Date = System.IO.File.GetLastWriteTime(path), ProfileId = prof.Id, Source = "import",
            NvBase = isBase ? path : null, Lut3D = isBase ? null : path,
        };
        CalibrationHistory.Add(s, r);
        Host.SaveSettings();
        RefreshCalibrations();
        CalMessage = Loc.F("cal.added", System.IO.Path.GetFileName(path), prof.Name);
    }

    void RecordCalibration(string? screen, string? profileId, string source, string? nvBase, string? lut, string? residual, string? report, ScoreResult? score)
    {
        CalibrationHistory.Add(Host.Settings, new CalibrationRecord
        {
            Screen = screen, ProfileId = profileId, Source = source, NvBase = nvBase, Lut3D = lut, ResidualLut = residual, Report = report,
            GrayMean = score?.GrayStats.Mean, GrayMax = score?.GrayStats.Max, ColorMean = score?.PrimStats.Mean, ColorMax = score?.PrimStats.Max,
        });
        RefreshCalibrations();
    }
    // ───────────────────────────── vérifier
    public Command VerifyQuickCommand { get; }
    public Command VerifyFullCommand { get; }
    public Command VerifyModesCommand { get; }
    public Command OpenVerifyReportCommand { get; }
    public Command CancelVerifyCommand { get; }
    public string VerifyQuickLabel => Loc.F("verify.quick", WizardAdvice.Minutes(WizardAdvice.PerPatch(Host.Settings.Calibration) * MeasurementPlans.QuickVerify().Count));
    public string VerifyFullLabel => Loc.F("verify.full", WizardAdvice.Minutes(WizardAdvice.PerPatch(Host.Settings.Calibration) * MeasurementPlans.FullVerify().Count));
    bool _verifyBusy;
    string _verifyMsg = "";
    public bool VerifyBusy { get => _verifyBusy; set { if (Set(ref _verifyBusy, value)) RefreshMeasureCommands(); } }
    public string VerifyMessage { get => _verifyMsg; set => Set(ref _verifyMsg, value); }
    double _verifyFrac = double.NaN;
    /// <summary>Avancement de la vérification (0..1), NaN = inconnu (barre animée).</summary>
    public double VerifyFraction { get => _verifyFrac; set { if (Set(ref _verifyFrac, value)) Raise(nameof(VerifyIndeterminate)); } }
    public bool VerifyIndeterminate => double.IsNaN(VerifyFraction);
    public string? VerifyReport { get; private set; }

    /// <summary>
    /// Vérification dans chaque mode ; si des gris ou le blanc sortent de la tolérance (et que l'option est cochée) :
    /// une correction automatique (gris de la LUT et base à travers la carte, ou base seule), mise en service, puis revérification.
    /// </summary>
    async Task<string> FinalCheckAsync(string? profileId, IProgress<string> prog, CancellationToken ct)
    {
        var res = await Host.VerifyModesAsync(profileId, prog, ct);
        var lines = new List<string>();
        var bad = res.Checks.Where(c => c.Correctable).ToList();
        if (bad.Count > 0 && Host.Settings.Calibration.FinalModeCheck)
        {
            var pid = profileId ?? Host.Settings.ActiveProfile;
            var rec = Host.Settings.Calibrations.FirstOrDefault(r => r.Screen == null && r.ProfileId == pid && CalibrationHistory.IsActive(Host.Settings, r));
            if (rec != null)
            {
                // LUT en cause (Hybride / DWM seul) : gris de la LUT, base reprise et mesurée à travers la carte ; sinon base seule
                bool lut = rec.Lut3D != null && bad.Any(c => c.Mode != AppMode.LatencyMin);
                prog.Report(Loc.T(lut ? "verify.modes.fixlut" : "verify.modes.fixbase"));
                var fixedRec = lut ? await Host.RefineGraysAsync(rec, prog, ct) : await Host.RefineBaseAsync(rec, prog, ct);
                fixedRec = CalibrationHistory.Add(Host.Settings, fixedRec);
                var active = Host.Settings.ActiveProfile;
                CalibrationHistory.Use(Host.Settings, fixedRec);
                Host.Settings.ActiveProfile = active;            // la correction ne change jamais le profil choisi
                Host.SaveSettings();
                Host.Reapply();
                ModeVerifyResult after;
                try { after = await Host.VerifyModesAsync(profileId, prog, ct); }
                catch
                {
                    // annulée ou en erreur : une correction non vérifiée ne reste pas en service (elle reste dans la liste)
                    CalibrationHistory.Use(Host.Settings, rec);
                    Host.Settings.ActiveProfile = active;
                    Host.SaveSettings();
                    Host.Reapply();
                    RefreshCalibrations();
                    throw;
                }
                if (after.Checks.Sum(c => c.BadCount) < res.Checks.Sum(c => c.BadCount))
                {
                    res = after;
                    lines.Add(Loc.F("verify.modes.fixed", fixedRec.Name ?? ""));
                }
                else
                {
                    // pas mieux : la calibration d'avant revient en service (la tentative reste dans la liste)
                    CalibrationHistory.Use(Host.Settings, rec);
                    Host.Settings.ActiveProfile = active;
                    Host.SaveSettings();
                    Host.Reapply();
                    lines.Add(Loc.T("verify.modes.notbetter"));
                }
            }
        }
        lines.AddRange(res.Checks.Select(c => $"{(c.Ok ? "✔" : "✖")} {c.Name} : {c.Verdict} — " + Loc.F("verify.modes.line", c.Score.GrayStats, c.Score.PrimStats)
            + (c.Error == null ? "\n    " + StepSummary.Of(c.Steps).Text : "")));
        if (res.Checks.Any(c => !c.Ok)) lines.Add(Loc.T("verify.modes.stillbad"));
        VerifyReport = res.Report;
        OpenVerifyReportCommand.Refresh();
        RefreshCalibrations();
        RefreshStatus();
        return string.Join("\n", lines);
    }

    public async Task VerifyModesAsync()
    {
        if (OtherMeasure is { } other) { VerifyMessage = other; return; }
        if (ConfirmScreen != null)
        {
            string? piloted;
            try { piloted = Host.Screens().FirstOrDefault(s => s.Piloted)?.Gdi; } catch { piloted = null; }
            var gdi = ConfirmScreen(piloted);
            if (gdi == null) { VerifyMessage = Loc.T("wiz.cancelled"); return; }
            if (piloted != null && !gdi.Equals(piloted, StringComparison.OrdinalIgnoreCase)) { VerifyMessage = Loc.T("verify.otherscreen"); return; }
        }
        VerifyFraction = double.NaN;
        VerifyBusy = true; VerifyMessage = Loc.T("common.busy");
        _cts = new CancellationTokenSource();
        try { VerifyMessage = await FinalCheckAsync(null, new Progress<string>(m => _ui(() => { if (VerifyBusy) VerifyMessage = m; })), _cts.Token); }
        catch (OperationCanceledException) { VerifyMessage = Loc.T("verify.cancelled"); }
        catch (Exception ex) { VerifyMessage = Loc.F("common.error", ex.Message); }
        finally { VerifyBusy = false; }
    }

    public bool FinalModeCheck
    {
        get => Host.Settings.Calibration.FinalModeCheck;
        set { if (Host.Settings.Calibration.FinalModeCheck == value) return; Host.Settings.Calibration.FinalModeCheck = value; Host.SaveSettings(); Raise(); }
    }
    public bool VerifyAllModes
    {
        get => Host.Settings.Calibration.VerifyAllModes;
        set { if (Host.Settings.Calibration.VerifyAllModes == value) return; Host.Settings.Calibration.VerifyAllModes = value; Host.SaveSettings(); Raise(); }
    }

    public async Task VerifyAsync(bool full)
    {
        if (OtherMeasure is { } other) { VerifyMessage = other; return; }
        if (ConfirmScreen != null)
        {
            string? piloted;
            try { piloted = Host.Screens().FirstOrDefault(s => s.Piloted)?.Gdi; } catch { piloted = null; }
            var gdi = ConfirmScreen(piloted);
            if (gdi == null) { VerifyMessage = Loc.T("wiz.cancelled"); return; }
            if (piloted != null && !gdi.Equals(piloted, StringComparison.OrdinalIgnoreCase)) { VerifyMessage = Loc.T("verify.otherscreen"); return; }
        }
        VerifyFraction = double.NaN;
        VerifyBusy = true; VerifyMessage = Loc.T("common.busy");
        _cts = new CancellationTokenSource();
        try
        {
            var prog = new Progress<MeasureProgress>(p => _ui(() =>
            {
                if (!VerifyBusy) return;      // dernier avancement arrivé après le résultat
                VerifyFraction = p.Total > 0 ? (double)p.Done / p.Total : double.NaN;
                VerifyMessage = Loc.F("wiz.measure.progress", p.Done, p.Total, WizardAdvice.Minutes(p.Remaining));
            }));
            var v = await Host.VerifyAsync(full, prog, _cts.Token);
            VerifyMessage = (v.Check.Ok ? "" : "⚠ " + v.Check.Detail + "\n") +
                            Loc.F("verify.result", v.Score.GrayStats, v.Score.PrimStats, v.Score.WhiteXy.x, v.Score.WhiteXy.y)
                            + "\n" + StepSummary.Of(ModeVerification.Steps(v.Score)).Text;
            VerifyReport = Host.Settings.LastVerification?.Report;
            OpenVerifyReportCommand.Refresh();
            RefreshStatus();
        }
        catch (OperationCanceledException) { VerifyMessage = Loc.T("verify.cancelled"); }
        catch (Exception ex) { VerifyMessage = Loc.F("common.error", ex.Message); }
        finally { VerifyBusy = false; }
    }

    // ───────────────────────────── jeux
    public IReadOnlyList<Choice> SdrProfileChoices { get; }
    public ObservableCollection<GameRow> Games { get; }
    public ICommand RemoveGameCommand { get; }
    public ICommand LatencyCommand { get; }
    public bool GameModeEnabled
    {
        get => Host.Settings.GameMode.Enabled;
        set { Host.Settings.GameMode.Enabled = value; Host.SaveSettings(); Raise(); }
    }

    public void AddGame(string exePath)
    {
        var exe = System.IO.Path.GetFileName(exePath);
        if (string.IsNullOrWhiteSpace(exe) || Host.Settings.Games.Any(g => g.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase))) return;
        var e = new GameEntry { Exe = exe };
        Host.Settings.Games.Add(e);
        Games.Add(new GameRow(this, e));
        Host.SaveSettings();
    }

    async Task<bool> LatencyAsync(GameRow r)
    {
        r.Latency = Loc.T("common.busy");
        try
        {
            var rep = await Host.LatencyTestAsync(r.Entry, CancellationToken.None);
            r.Latency = (rep.IndependentFlip ? Loc.T("games.flip.ok") : Loc.T("games.flip.composed")) + " — " + rep.Summary;
            if (rep.Stats is { } st)
            {
                static double? N(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : Math.Round(v, 2);
                Host.Settings.LastLatency = new LatencyRecord
                {
                    Game = string.IsNullOrWhiteSpace(r.Entry.Name) ? r.Entry.ProcessName : r.Entry.Name!,
                    Mode = st.DominantMode, IndependentFlip = st.IndependentFlip,
                    InputMs = N(st.InputLatencyMean), P99Ms = N(st.InputLatencyP99), Fps = N(st.Fps), Date = DateTime.Now,
                };
                Host.SaveSettings();
                RaiseLatency();
            }
            return true;
        }
        catch (Exception ex) { r.Latency = Loc.F("common.error", ex.Message); LatencyMessage = r.Latency; return false; }
    }

    // ───────────────────────────── accueil : latence en jeu (dernière mesure + mesure du jeu lancé)
    LatencyRecord? Lat => Host.Settings.LastLatency;
    public bool HasLatency => Lat != null;
    public string LatencyWhen => Lat is { } l ? Loc.F("home.lat.when", l.Game, l.Date) : "";
    public string LatencyMode => Lat?.Mode ?? "";
    public bool LatencyComposed => Lat is { IndependentFlip: false };
    public string LatencyInput => Ms(Lat?.InputMs);
    public string LatencyP99 => Ms(Lat?.P99Ms);
    public string LatencyFps => Lat?.Fps is { } f ? f.ToString("0", System.Globalization.CultureInfo.CurrentCulture) : "—";
    static string Ms(double? v) => v is { } x ? x.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " ms" : "—";
    string _latMsg = "";
    public string LatencyMessage { get => _latMsg; set => Set(ref _latMsg, value); }
    void RaiseLatency()
    {
        foreach (var n in new[] { nameof(HasLatency), nameof(LatencyWhen), nameof(LatencyMode), nameof(LatencyComposed), nameof(LatencyInput), nameof(LatencyP99), nameof(LatencyFps) }) Raise(n);
    }

    ICommand? _measureLat;
    public ICommand MeasureLatencyCommand => _measureLat ??= new Command(async _ =>
    {
        if (Games.Count == 0) { LatencyMessage = Loc.T("home.lat.nogames"); return; }
        var last = Lat?.Game;
        var row = Games.OrderByDescending(g => (g.Entry.Name ?? g.Entry.ProcessName) == last).FirstOrDefault(g => IsRunning(g.Entry));
        if (row == null) { LatencyMessage = Loc.T("home.lat.notrunning"); return; }
        LatencyMessage = Loc.F("home.lat.measuring", row.Entry.Name ?? row.Entry.ProcessName);
        if (await LatencyAsync(row)) LatencyMessage = "";
    });

    static bool IsRunning(GameEntry e)
    {
        try
        {
            var ps = System.Diagnostics.Process.GetProcessesByName(e.ProcessName);
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }
        catch { return false; }
    }

    // ───────────────────────────── apparence
    public event Action? ThemeChanged;
    public IReadOnlyList<Choice> Themes { get; } = Theme.Modes.Select(m => new Choice(m, Loc.T("theme." + m))).ToList();
    public Choice ThemeChoice
    {
        get => Themes.FirstOrDefault(c => c.Key == (Host.Settings.Theme ?? "auto")) ?? Themes[0];
        set
        {
            if (value == null || value.Key == Host.Settings.Theme) return;
            Host.Settings.Theme = value.Key;
            Host.SaveSettings();
            Raise();
            ThemeChanged?.Invoke();
        }
    }

    // ───────────────────────────── avancé
    public CalibrationSettings Cal => Host.Settings.Calibration;
    public IReadOnlyList<Choice> Languages { get; }
    public Choice Language
    {
        get => Languages.FirstOrDefault(l => l.Key == (Host.Settings.Language ?? "auto")) ?? Languages[0];
        set
        {
            if (value == null || value.Key == (Host.Settings.Language ?? "auto")) return;
            Host.Settings.Language = value.Key;
            Host.SaveSettings();
            Raise();
            LanguageChanged?.Invoke();
        }
    }
    /// <summary>Langue changée : la fenêtre se reconstruit dans la nouvelle langue (sauf pendant une mesure).</summary>
    public event Action? LanguageChanged;
    /// <summary>Une mesure ou un calcul est en cours : la fenêtre ne doit pas être reconstruite.</summary>
    public bool AnyBusy => WizardBusy || VerifyBusy || CalBusy || HdrBusy || Busy || HealthBusy;
    public string? ArgyllBinSetting { get => Cal.ArgyllBin; set { Cal.ArgyllBin = string.IsNullOrWhiteSpace(value) ? null : value.Trim('"', ' '); Raise(); Raise(nameof(ArgyllStatus)); Raise(nameof(ArgyllMissing)); } }
    // écran piloté : lissage des ombres (profil actif) et tramage, appliqués par le tray au tour suivant
    ProfileDef? ActiveSdrProfile => Host.Settings.Profiles.FirstOrDefault(p => p.Id == Host.Settings.ActiveProfile && !p.IsHdr);
    public IReadOnlyList<Choice> SmoothingChoices { get; } =
        Enumerable.Range(0, 4).Select(i => new Choice(i.ToString(), Loc.T($"adv.smooth.{i}"))).ToList();
    public bool HasSdrProfile => ActiveSdrProfile != null;
    public Choice Smoothing
    {
        get => SmoothingChoices[Math.Clamp(ActiveSdrProfile?.ShadowSmoothing ?? 0, 0, 3)];
        set
        {
            if (value == null) return;
            if (ActiveSdrProfile is not { } def) { AdvancedMessage = Loc.T("adv.screen.noprofile"); return; }
            int lv = int.Parse(value.Key);
            if (def.ShadowSmoothing == lv) return;
            def.ShadowSmoothing = lv;
            Host.SaveSettings();
            AdvancedMessage = Loc.T("adv.screen.saved");
            Raise();
        }
    }
    public IReadOnlyList<Choice> DitherChoices { get; } = new[]
    {
        new Choice("keep", Loc.T("adv.dither.keep")), new Choice("on,10,Temporal", Loc.T("adv.dither.t10")),
        new Choice("on,10,SpatialDynamic", Loc.T("adv.dither.s10")), new Choice("on,8,Temporal", Loc.T("adv.dither.t8")),
        new Choice("off,10,Temporal", Loc.T("adv.dither.off")),
    };
    public Choice Dither
    {
        get
        {
            if (Host.Settings.Dither is not { } d) return DitherChoices[0];
            var key = d.State.Equals("off", StringComparison.OrdinalIgnoreCase) ? "off,10,Temporal" : $"on,{d.Bits},{d.Mode}";
            return DitherChoices.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? new Choice(key, $"{d.State} {d.Bits} {d.Mode}");
        }
        set
        {
            if (value == null || value.Key == Dither.Key) return;
            if (value.Key == "keep") Host.Settings.Dither = null;
            else
            {
                var p = value.Key.Split(',');
                Host.Settings.Dither = new DitherSettings { State = p[0], Bits = int.Parse(p[1]), Mode = p[2] };
            }
            Host.SaveSettings();
            AdvancedMessage = Loc.T("adv.screen.saved");
            Raise();
        }
    }

    public bool HdrClearStuckBase
    {
        get => Host.Settings.Hdr.ClearStuckBase;
        set
        {
            if (value == Host.Settings.Hdr.ClearStuckBase) return;
            Host.Settings.Hdr.ClearStuckBase = value;
            Host.SaveSettings();
            AdvancedMessage = Loc.T("adv.screen.saved");
            Raise();
        }
    }

    public bool HdrDesktopLut
    {
        get => Host.Settings.Hdr.DesktopLut;
        set
        {
            if (value == Host.Settings.Hdr.DesktopLut) return;
            Host.Settings.Hdr.DesktopLut = value;
            Host.SaveSettings();
            AdvancedMessage = Loc.T("adv.screen.saved");
            Raise();
        }
    }

    ObservableCollection<ScreenRow>? _screens;
    /// <summary>Correction par écran (onglet Avancé), construite à la première lecture.</summary>
    public ObservableCollection<ScreenRow> ScreenRows => _screens ??= BuildScreens();
    ObservableCollection<ScreenRow> BuildScreens()
    {
        try { return new(Host.Screens().OrderByDescending(s => s.Piloted).Select(s => new ScreenRow(this, s))); }
        catch (Exception ex) { AdvancedMessage = Loc.F("common.error", ex.Message); return new(); }
    }
    public ICommand RefreshScreensCommand => _refreshScreens ??= new Command(() => { _screens = null; Raise(nameof(ScreenRows)); });
    ICommand? _refreshScreens;

    public bool OtherMonitorsFromDwmLutGui
    {
        get => Host.Settings.DwmEngine.KeepOtherMonitorsFromDwmLutGui;
        set
        {
            if (value == Host.Settings.DwmEngine.KeepOtherMonitorsFromDwmLutGui) return;
            Host.Settings.DwmEngine.KeepOtherMonitorsFromDwmLutGui = value;
            Host.SaveSettings();
            AdvancedMessage = Loc.T("adv.screen.saved");
            Raise();
        }
    }

    public string? UpdateRepo { get => Host.Settings.UpdateRepo; set { Host.Settings.UpdateRepo = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); } }
    public ICommand CheckUpdateCommand { get; }
    async Task CheckUpdateAsync()
    {
        if (Host.Settings.UpdateRepo is not { } repo) { AdvancedMessage = Loc.T("adv.update.none"); return; }
        Host.SaveSettings();
        try
        {
            var u = await Core.Update.UpdateChecker.CheckAsync(repo, Core.Update.UpdateChecker.CurrentVersion());
            if (u.Latest == null) AdvancedMessage = Loc.T("adv.update.norelease");
            else if (u.IsNewer) { AdvancedMessage = Loc.F("adv.update.available", u.Latest, u.Current); if (u.Url != null) Host.Open(u.Url); }
            else AdvancedMessage = Loc.F("adv.update.uptodate", u.Current);
        }
        catch (Exception ex) { AdvancedMessage = Loc.F("common.error", ex.Message); }
    }

    public ICommand SaveAdvancedCommand { get; }
    string _advMsg = "";
    public string AdvancedMessage { get => _advMsg; set => Set(ref _advMsg, value); }

    void SaveAdvanced()
    {
        Cal.LutSize = Math.Clamp(Cal.LutSize, 17, 65);
        Cal.Damping = Math.Clamp(Cal.Damping, 0.1, 1);
        Cal.MaxIterations = Math.Clamp(Cal.MaxIterations, 1, 12);
        Cal.Readings = Math.Clamp(Cal.Readings, 1, 10);
        Cal.DarkReadings = Math.Clamp(Cal.DarkReadings, 0, 20);
        Cal.SettleMs = Math.Clamp(Cal.SettleMs, 0, 5000);
        Cal.WindowPercent = Math.Clamp(Cal.WindowPercent, 1, 100);
        Host.SaveSettings();
        AdvancedMessage = Loc.T("adv.saved");
        Raise(nameof(QuickLabel)); Raise(nameof(FullLabel)); Raise(nameof(VerifyQuickLabel)); Raise(nameof(VerifyFullLabel));
    }

    public void ImportFile(string path)
    {
        try { AdvancedMessage = Host.Import(path); RefreshStatus(); }
        catch (Exception ex) { AdvancedMessage = Loc.F("common.error", ex.Message); }
    }

    public void ExportTo(string folder)
    {
        try { AdvancedMessage = Host.Export(folder); }
        catch (Exception ex) { AdvancedMessage = Loc.F("common.error", ex.Message); }
    }

    // ───────────────────────────── aide
    public IReadOnlyList<(string Title, string Body)> HelpSections { get; } = new[] { "modes", "wizard", "hdr", "restore", "de", "licenses" }
        .Select(k => (Loc.T($"help.{k}.title"), Loc.T($"help.{k}.body"))).ToList();
    public string VersionLine => Loc.F("help.version", Core.Update.UpdateChecker.CurrentVersion());
    public IReadOnlyList<HelpItem> Help => HelpSections.Select(h => new HelpItem(h.Title, h.Body)).ToList();
}

public sealed record HelpItem(string Title, string Body);
