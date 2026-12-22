using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
using LutSwitch.Core.Wizard;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 6 : fenêtre principale pilotée par un hôte simulé (aucun accès système) + captures FR/EN.</summary>
public class Step6UiTests
{
    readonly ITestOutputHelper _out;
    public Step6UiTests(ITestOutputHelper o) => _out = o;

    /// <summary>Hôte de test : écran simulé, base appliquée « en mémoire ».</summary>
    sealed class FakeHost : IAppHost
    {
        public Settings Settings { get; } = new();
        public HostStatus Status { get; set; }
        public event EventHandler? StatusChanged;
        public readonly SimulatedDisplay Sim;
        public readonly List<string> Calls = new();
        readonly Applier _nv;

        sealed class Applier : IBaseApplier
        {
            readonly SimulatedDisplay _s;
            public Applier(SimulatedDisplay s) => _s = s;
            public BaseCheck Apply(NvBase? b) { _s.Base = b; return Check(b); }
            public BaseCheck Check(NvBase? e) => _s.Base == null ? new BaseCheck(false, e == null, double.NaN, "NEUTRE")
                : ReferenceEquals(_s.Base, e) ? new BaseCheck(true, true, 0, "ok") : new BaseCheck(true, false, 1, "autre base");
        }

        public FakeHost()
        {
            var model = new IccDisplayModel(IccFile.Load(TestData.Path(TestData.Icc)));
            Sim = new SimulatedDisplay(model, model.WhiteNits, 4) { NoiseY = 0.003, Distort = s => new Vec3(Math.Pow(s.X, 1.03), s.Y, s.Z) };
            _nv = new Applier(Sim);
            var v5 = NvBase.Load(TestData.Path(TestData.NvBaseV5));
            _nv.Apply(v5);
            Settings.Profiles[0].NvBase = TestData.Path(TestData.NvBaseV5);
            Settings.Mode = "hybrid";
            Settings.Games.Add(new GameEntry { Exe = "Megabonk.exe", Name = "Megabonk" });
            Settings.Games.Add(new GameEntry { Exe = "cs2.exe", Name = "Counter-Strike 2", ForceComposition = true });
            Settings.Calibration.Correction = @"C:\ccss\LG 27GX790A-B Gamer1 WG (i1 Pro 2).ccss";
            Settings.LastVerification = new LastVerification { Date = new DateTime(2026, 12, 9, 22, 41, 0), Profile = "SDR Rec709 g2.4", GrayMean = 0.31, GrayMax = 0.96, ColorMean = 1.12, ColorMax = 2.05, Report = "x.md" };
            Status = new HostStatus("LG ULTRAGEAR+ 27GX790A (\\\\.\\DISPLAY1)", AppMode.Hybrid, "SDR Rec709 g2.4",
                new BaseCheck(true, true, 0, "ok"), "LUT résiduelle (LutSwitch SDR Rec709 g2.4 residuel.cube)", false, false);
        }

        public Task SelectModeAsync(AppMode? mode)
        {
            Calls.Add("mode " + mode);
            Status = Status with { Mode = mode };
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
        public event Action? CancelRequested;
        public void RequestCancel() => CancelRequested?.Invoke();
        /// <summary>Remplace la vérification (mesure qui dure, pour tester progression et annulation).</summary>
        public Func<IProgress<MeasureProgress>?, CancellationToken, Task<VerifyResult>>? VerifyHook;
    public void Reapply() => Calls.Add("reapply");
    public List<HealthItem> HealthItems { get; set; } = new() { new(HealthLevel.Ok, Loc.F("health.base.ok", 1.7e-8)), new(HealthLevel.Warn, Loc.F("health.old", 45), "refine") };
    public Task<List<HealthItem>> CheckHealthAsync() => Task.FromResult(HealthItems);
    public Task<CalibrationRecord> RefineGraysAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
    public Task<CalibrationRecord> RefineBaseAsync(CalibrationRecord r, IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
    public Task<ModeVerifyResult> VerifyModesAsync(string? profileId, IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
    public void RestoreAll() => Calls.Add("restore");
        public void SaveSettings() => Calls.Add("save");
        public Task<string> ToggleHdrAsync() { Calls.Add("hdr"); return Task.FromResult("ok"); }
        public List<ScreenInfo> ScreenList { get; } = new();
        public IReadOnlyList<ScreenInfo> Screens() => ScreenList;
        public int Leases;
        sealed class LeaseImpl : IDisposable { readonly FakeHost _h; public LeaseImpl(FakeHost h) { _h = h; _h.Leases++; } public void Dispose() => _h.Leases--; }
        public LutSwitch.Core.Wizard.ProfilingReuse.Found? PreviousMeasure(string? screen) => null;
    public Task<WizardSetup> CreateWizardAsync(string? screen = null, string? reuseTi3 = null, string? profileId = null)
        {
            var session = new MeasureSession(Sim, Sim, new PatternSettings { Settle = TimeSpan.Zero, Readings = 2 });
            var tune = new WizardTuning { Phase1 = new BaseOptimizerOptions { GridStep = 8, Iterations = 40 }, Phase2 = new BaseOptimizerOptions { Iterations = 0 } };
            var dir = Path.Combine(Path.GetTempPath(), "ls-ui-" + Guid.NewGuid().ToString("N"));
            return Task.FromResult(new WizardSetup(new CalibrationWizard(_nv, session, null, Settings.Calibration, tune), ColorTarget.Rec709G24, dir,
                TestData.Path(TestData.Icc), Sim.Base, TestData.Path(TestData.RefCube), Settings.Profiles[0]) { Lease = new LeaseImpl(this) });
        }
        public void WizardCommitted(WizardOutcome o) => Calls.Add("committed");
        public async Task<VerifyResult> VerifyAsync(bool full, IProgress<MeasureProgress>? progress, CancellationToken ct)
        {
            if (VerifyHook != null) return await VerifyHook(progress, ct);
            var cal = new Calibrator(_nv, new MeasureSession(Sim, Sim, new PatternSettings { Settle = TimeSpan.Zero }));
            return await cal.VerifyAsync(Sim.Base!, full ? MeasurementPlans.FullVerify() : MeasurementPlans.QuickVerify(), ColorTarget.Rec709G24, null, ct, progress);
        }
        public Task<LatencyReport> LatencyTestAsync(GameEntry game, CancellationToken ct) =>
            Task.FromResult(new LatencyReport("4,5 ms moy., 1 % pires 6,1 ms", true, null));
        public string Import(string path) { Calls.Add("import " + path); return "importé"; }
        public string Export(string folder) { Calls.Add("export " + folder); return "exporté"; }
        public void Open(string path) => Calls.Add("open " + path);
        public string? ArgyllBin() => @"C:\Users\…\DisplayCAL\dl\Argyll_V3.5.0\bin";
    }

    static void Sta(Action a)
    {
        Exception? err = null;
        var t = new Thread(() =>
        {
            try { a(); }
            catch (Exception e) { err = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (err != null) throw new Exception("échec dans le thread UI", err);
    }

    static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    static void Render(MainView v, string file, int w = 900, int h = 640)
    {
        v.Measure(new Size(w, h));
        v.Arrange(new Rect(0, 0, w, h));
        v.UpdateLayout();
        Pump();
        v.UpdateLayout();
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    [Fact]
    public void Fenetre_se_construit_et_captures_FR_EN()
    {
        var dir = TestData.Path(@"docs\captures");
        Sta(() =>
        {
            foreach (var lang in new[] { "fr", "en" })
            {
                Loc.Set(lang);
                var host = new FakeHost();
                host.Settings.LastLatency = new LatencyRecord { Game = "Megabonk", Mode = "Hardware: Independent Flip", IndependentFlip = true, InputMs = 3.8, P99Ms = 5.1, Fps = 238, Date = new DateTime(2026, 12, 10, 14, 12, 0) };
                var vm = new MainViewModel(host);
                var v = new MainView { DataContext = vm };
                string[] names = { "accueil", "assistant", "verifier", "calibrations", "jeux", "avance", "aide" };
                foreach (var dark in new[] { false, true })
                {
                    if (dark && lang != "fr") continue;      // mode sombre : captures FR seulement
                    Theme.Apply(v, dark);
                    for (int i = 0; i < names.Length; i++)
                    {
                        v.SelectedTab = i;
                        if (i == 1) vm.GoTo(1);
                        Render(v, Path.Combine(dir, $"{lang}{(dark ? "-sombre" : "")}-{i}-{names[i]}.png"), 1000, 720);
                    }
                }
                Assert.Equal("3,8 ms".Replace(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), vm.LatencyInput);
                // texte localisé effectivement affiché
                Assert.Equal(lang == "fr" ? "Hybride (recommandé)" : "Hybrid (recommended)", vm.Modes.Single(m => m.IsActive).Name);
                Assert.Equal(lang == "fr" ? "Base GPU ✔ appliquée et relue" : "GPU base ✔ applied and read back", vm.BaseLine);
            }
            Loc.Set("fr");
        });
        Assert.True(File.Exists(Path.Combine(dir, "fr-0-accueil.png")));
        Assert.True(new FileInfo(Path.Combine(dir, "en-6-aide.png")).Length > 10_000);
        Assert.True(File.Exists(Path.Combine(dir, "fr-sombre-0-accueil.png")));
    }

    [Theory]
    [InlineData(false)]   // bouton Annuler
    [InlineData(true)]    // Échap / menu du tray
    public async Task Verification_progresse_et_s_annule(bool fromTray)
    {
        Loc.Set("fr");
        var host = new FakeHost();
        var vm = new MainViewModel(host);
        var before = host.Settings.LastVerification;
        var started = new TaskCompletionSource();
        host.VerifyHook = async (p, ct) =>
        {
            p?.Report(new MeasureProgress(5, 20, new Patch("Gris 25%", Vec3.All(0.25), PatchKind.Gray), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("jamais atteint");
        };
        Assert.False(vm.CancelVerifyCommand.CanExecute(null));
        var run = vm.VerifyAsync(false);
        await started.Task;
        for (int i = 0; i < 200 && !vm.VerifyMessage.Contains("5 / 20"); i++) await Task.Delay(10);
        Assert.Equal(0.25, vm.VerifyFraction, 6);
        Assert.Contains("5 / 20", vm.VerifyMessage);
        // une seule mesure à la fois
        Assert.False(vm.VerifyFullCommand.CanExecute(null));
        Assert.False(vm.StartCommand.CanExecute(null));
        await vm.StartWizardAsync();
        Assert.Null(vm.Outcome);
        Assert.Equal(Loc.T("measure.other"), vm.WizardMessage);

        Assert.True(vm.CancelVerifyCommand.CanExecute(null));
        if (fromTray) host.RequestCancel(); else vm.CancelVerifyCommand.Execute(null);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Loc.T("verify.cancelled"), vm.VerifyMessage);
        Assert.False(vm.VerifyBusy);
        Assert.True(vm.VerifyFullCommand.CanExecute(null));
        Assert.Same(before, host.Settings.LastVerification);
    }

    [Fact]
    public void Titre_d_accueil_dit_seulement_ce_qui_est_mesure()
    {
        Loc.Set("fr");
        var host = new FakeHost();
        var s = host.Settings;
        var def = s.Profiles[0];
        s.ActiveProfile = def.Id;
        var vm = new MainViewModel(host);
        string H() { vm.RefreshStatus(); return vm.Headline; }
        s.LastVerification = null;
        Assert.Equal(Loc.T("home.headline.unverified"), H());
        s.LastVerification = new LastVerification { Date = new DateTime(2026, 12, 9), Profile = def.Name };       // ancienne version : pas de verdict
        Assert.Equal(Loc.F("home.headline.measured", new DateTime(2026, 12, 9)), H());
        s.LastVerification = new LastVerification { Profile = def.Name, Signature = LastVerification.SignatureOf(AppMode.Hybrid, def), Conform = true, BadSteps = 0, WorstDeviation = 0.02, WorstLevel = 0.1 };
        Assert.Equal(Loc.T("home.headline.ok"), H());
        Assert.Contains("+2", vm.LastDeltaE);
        s.LastVerification.Conform = false; s.LastVerification.BadSteps = 1; s.LastVerification.WorstDeviation = 0.19; s.LastVerification.WorstLevel = 0.05;
        Assert.Equal(Loc.T("home.headline.out"), H());
        Assert.Contains("+19 % à 5 %", vm.LastDeltaE);
        // autre mode, autre base ou lissage : la mesure ne vaut plus
        host.Status = host.Status with { Mode = AppMode.LatencyMin };
        Assert.Equal(Loc.T("home.headline.unverified"), H());
        host.Status = host.Status with { Mode = AppMode.PerGameRules };      // bureau = Hybride
        Assert.Equal(Loc.T("home.headline.out"), H());
        def.ShadowSmoothing = 2;
        Assert.Equal(Loc.T("home.headline.unverified"), H());
        host.Status = host.Status with { Hdr = true, Base = null, Dwm = null };
        Assert.Equal(Loc.T("home.headline.hdr"), H());
        host.Status = host.Status with { Dwm = "LUT HDR" };
        Assert.Equal(Loc.T("home.headline.hdrLut"), H());
        host.Status = host.Status with { Hdr = false, Mode = AppMode.None, Dwm = null };
        Assert.Equal(Loc.T("home.headline.off"), H());
        foreach (var p in s.Profiles) { p.NvBase = null; p.Lut3D = null; }
        Assert.Equal(Loc.T("home.headline.none"), H());
    }

    [Fact]
    public void Nombre_saisi_avec_virgule_ou_point()
    {
        var c = new FlexibleNumber();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(0.7, c.ConvertBack("0,7", typeof(double), null!, inv));
        Assert.Equal(0.7, c.ConvertBack(" 0.7 ", typeof(double), null!, inv));
        Assert.Equal(DependencyProperty.UnsetValue, c.ConvertBack("abc", typeof(double), null!, inv));
    }

    [Fact]
    public void Base_non_appliquee_affichee_en_rouge()
    {
        Loc.Set("fr");
        var host = new FakeHost { };
        host.Status = host.Status with { Base = new BaseCheck(false, false, double.NaN, "pipeline NVIDIA NEUTRE") };
        var vm = new MainViewModel(host);
        Assert.True(vm.BaseBad);
        Assert.Contains("NON appliquée", vm.BaseLine);
        host.Status = host.Status with { Mode = AppMode.DwmOnly, Base = null };
        vm.RefreshStatus();
        Assert.False(vm.BaseBad);              // DWM seul : base neutre attendue
        Assert.True(vm.DwmWarning);
    }

    [Fact]
    public async Task Assistant_de_bout_en_bout_par_le_modele_de_vue()
    {
        Loc.Set("fr");
        var host = new FakeHost();
        var vm = new MainViewModel(host);
        Assert.True(vm.CanRefine);
        vm.GoTo(3);
        Assert.False(vm.NextCommand.CanExecute(null));    // pas de mesure → pas d'étape 4
        vm.PathFull = false;
        await vm.StartWizardAsync();
        Assert.True(vm.Outcome != null, vm.WizardMessage);
        Assert.Equal(4, vm.Step);
        Assert.Equal(1, host.Leases);                     // réconciliation du tray suspendue entre mesure et application
        Assert.NotEmpty(vm.Preview);
        foreach (var r in vm.Preview) _out.WriteLine($"{r.Label} : {r.Before} → {r.After}");
        vm.GoTo(5);
        await vm.ApplyAsync();
        _out.WriteLine(vm.ApplyMessage);
        Assert.True(vm.Applied, vm.ApplyMessage);
        Assert.Contains("committed", host.Calls);
        Assert.Equal(0, host.Leases);
        Assert.Equal(vm.Outcome!.BaseFile, host.Settings.Profiles[0].NvBase);
        Assert.Same(vm.Outcome.Base, host.Sim.Base);

        await vm.VerifyAsync(false);
        _out.WriteLine(vm.VerifyMessage);
        Assert.StartsWith("Gris", vm.VerifyMessage);
        Assert.Contains("Paliers de gris", vm.VerifyMessage);

        await ((Command)vm.Modes.First(m => m.Mode == AppMode.LatencyMin).Select).ExecuteAsync();
        Assert.Contains("mode LatencyMin", host.Calls);
        Assert.True(vm.Modes.First(m => m.Mode == AppMode.LatencyMin).IsActive);

        await ((Command)vm.LatencyCommand).ExecuteAsync(vm.Games[0]);
        Assert.StartsWith("✔ Independent Flip", vm.Games[0].Latency);
        vm.Games[1].ForceComposition = false;
        Assert.False(host.Settings.Games[1].ForceComposition);
        vm.AddGame(@"D:\Jeux\Valorant\VALORANT.exe");
        vm.AddGame(@"E:\autre\valorant.EXE");          // doublon ignoré
        Assert.Equal(3, host.Settings.Games.Count);
        await ((Command)vm.RemoveGameCommand).ExecuteAsync(vm.Games[2]);
        Assert.Equal(2, host.Settings.Games.Count);

        vm.Cal.LutSize = 200;
        ((Command)vm.SaveAdvancedCommand).Execute(null);
        Assert.Equal(65, host.Settings.Calibration.LutSize);
        Directory.Delete(vm.Outcome.WorkDir, true);
    }
}
