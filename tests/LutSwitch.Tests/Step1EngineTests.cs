using LutSwitch.Core.Color;
using LutSwitch.Core.Dwm;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Tests;

public class Step1NvBaseTests
{
    [Fact]
    public void Index8EstLaReplicationDesBits()
    {
        for (int c = 0; c < 256; c++) Assert.Equal((c << 2) | (c >> 6), NvBase.Index8(c));
        Assert.Equal(1023, NvBase.Index8(255));
    }

    [DataFact(TestData.NvBaseV5)]
    public void ChargeEtReecritV5SansPerte()
    {
        var b = NvBase.Load(TestData.Path(TestData.NvBaseV5));
        Assert.Empty(b.Validate());
        var tmp = Path.Combine(Path.GetTempPath(), $"lutswitch-test-{Guid.NewGuid():N}.nvbase");
        try
        {
            b.Save(tmp);
            var c = NvBase.Load(tmp);
            Assert.Equal(b.Hash(), c.Hash());          // format %.8f : relecture identique au bit près
            Assert.Equal(b.Comments, c.Comments);
        }
        finally { File.Delete(tmp); }
    }

    [DataFact(TestData.NvBaseV4, TestData.NvBaseV5)]
    public void BlancSimuleEgalAuxCiblesDeMakeV4EtV5()
    {
        // make_v4.py : blanc = sortie exacte de la LUT 3D ; make_v5.py : vert -0,37 %, bleu -0,66 %.
        var v4 = NvBase.Load(TestData.Path(TestData.NvBaseV4)).Simulate8(255, 255, 255);
        // R : np.maximum.accumulate de make_v4.py relève le dernier point de ~3e-5 (raccord non monotone).
        AssertVec(new Vec3(0.998249, 0.992476, 0.992653), v4, 5e-5);
        var v5 = NvBase.Load(TestData.Path(TestData.NvBaseV5)).Simulate8(255, 255, 255);
        AssertVec(new Vec3(0.998249, 0.992476 * (1 - 0.0037), 0.992653 * (1 - 0.0066)), v5, 5e-5);
    }

    [DataFact(TestData.NvBaseV3, TestData.NvBaseV5)]
    public void V5NeChangeQueLeHautDesGris()
    {
        // Raccord doux depuis 90 % : en dessous du code 230, v5 = v3.
        var v3 = NvBase.Load(TestData.Path(TestData.NvBaseV3));
        var v5 = NvBase.Load(TestData.Path(TestData.NvBaseV5));
        for (int c = 0; c <= 225; c += 5) AssertVec(v3.Simulate8(c, c, c), v5.Simulate8(c, c, c), 1e-7);
        Assert.NotEqual(v3.Simulate8(255, 255, 255).Y, v5.Simulate8(255, 255, 255).Y);
    }

    [DataFact(@"profiles\LutSwitch SDR Rec709 g2.4.nvcal.json")]
    public void ConversionNvcalVersNvbaseIdentiqueAuxCodes8Bits()
    {
        var cal = NvCalibration.Load(TestData.Path(@"profiles\LutSwitch SDR Rec709 g2.4.nvcal.json"));
        var b = NvBase.FromCalibration(cal);
        for (int c = 0; c < 256; c++)
        {
            var o = b.Simulate8(c, c, c);
            var e = cal.Apply(Vec3.All(c / 255.0));
            AssertVec(e, o, 2e-6); // degamma table float32 vs calcul double
        }
    }

    [Fact]
    public void VerificationDetecteBaseAbsenteOuDifferente()
    {
        var b = Identity();
        Assert.False(BaseCheck.Compare(new CscState(2, 0, null, null), b).Ok);
        var m = b.Matrix.Select(v => (float)v).ToArray();
        Assert.True(BaseCheck.Compare(new CscState(2, 2, m, null), b).Ok);
        m[0] = 0.9f;
        var bad = BaseCheck.Compare(new CscState(2, 2, m, null), b);
        Assert.True(bad.Active);
        Assert.False(bad.Ok);
    }

    internal static NvBase Identity()
    {
        var lin = Enumerable.Range(0, 1024).Select(i => i / 1023.0).ToArray();
        return new NvBase(new[] { lin, lin, lin }, new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 }, new[] { lin, lin, lin });
    }

    internal static void AssertVec(Vec3 e, Vec3 a, double tol)
    {
        Assert.True(Math.Abs(e.X - a.X) <= tol && Math.Abs(e.Y - a.Y) <= tol && Math.Abs(e.Z - a.Z) <= tol, $"attendu {e}, obtenu {a}");
    }
}

public class Step1ModeTests
{
    static readonly ProfileAssets Full = new("p", "P", @"C:\b.nvbase", @"C:\full.cube", @"C:\resid.cube", @"C:\hdr.cube");

    [Theory]
    [InlineData(AppMode.LatencyMin, true, DwmLutKind.None, false)]
    [InlineData(AppMode.Hybrid, true, DwmLutKind.Residual, false)]
    [InlineData(AppMode.DwmOnly, false, DwmLutKind.Full, true)]
    [InlineData(AppMode.PerGameRules, true, DwmLutKind.Residual, false)]
    [InlineData(AppMode.None, false, DwmLutKind.None, false)]
    public void PlanSdrParMode(AppMode mode, bool baseGpu, DwmLutKind kind, bool force)
    {
        var p = ModePlanner.Plan(new PlanInput(mode, false, Full));
        Assert.Equal(baseGpu, p.NvBase != null);
        Assert.Equal(kind, p.DwmKind);
        Assert.Equal(force, p.ForceComposition);
        Assert.False(p.IsDoubleCorrection);
    }

    [Fact]
    public void ReglesParJeuForcentLaCompositionSeulementPendantLeJeu()
    {
        Assert.False(ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, Full, false)).ForceComposition);
        var inGame = ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, Full, true, "jeu.exe"));
        Assert.True(inGame.ForceComposition);
        Assert.Equal(DwmLutKind.Residual, inGame.DwmKind); // base + résidu composés = LUT complète, sans double correction
        Assert.NotNull(inGame.NvBase);
        Assert.False(ModePlanner.Plan(new PlanInput(AppMode.Hybrid, false, Full, true)).ForceComposition);
    }

    [Theory]
    [InlineData(AppMode.LatencyMin)]
    [InlineData(AppMode.Hybrid)]
    [InlineData(AppMode.DwmOnly)]
    [InlineData(AppMode.PerGameRules)]
    public void HdrBaseGpuToujoursNeutre(AppMode mode)
    {
        var p = ModePlanner.Plan(new PlanInput(mode, true, Full));
        Assert.Null(p.NvBase);
        Assert.Contains(p.Notes, n => n.Contains("HDR"));
        Assert.Equal(DwmLutKind.Hdr, p.DwmKind);   // LUT HDR du bureau, y compris en latence minimale (choix utilisateur, activé par défaut)
        var off = ModePlanner.Plan(new PlanInput(mode, true, Full, HdrLut: false));
        Assert.Null(off.NvBase);
        Assert.Equal(DwmLutKind.None, off.DwmKind);
        Assert.False(off.ForceComposition);
    }

    [Fact]
    public void FichiersManquants()
    {
        var noResid = Full with { ResidualLut = null };
        var p = ModePlanner.Plan(new PlanInput(AppMode.Hybrid, false, noResid));
        Assert.Equal(DwmLutKind.None, p.DwmKind);
        Assert.NotNull(p.NvBase);
        var noBase = Full with { NvBase = null };
        var q = ModePlanner.Plan(new PlanInput(AppMode.Hybrid, false, noBase));
        Assert.Equal(DwmLutKind.Full, q.DwmKind);
        Assert.Null(q.NvBase);
        var noFull = Full with { FullLut = null };
        var r = ModePlanner.Plan(new PlanInput(AppMode.DwmOnly, false, noFull));
        Assert.NotNull(r.NvBase);
        Assert.False(r.ForceComposition);
    }

    [Fact]
    public void AucuneTransitionNePasseParUneDoubleCorrection()
    {
        var modes = AppModes.All;
        foreach (var a in modes)
            foreach (var b in modes)
                foreach (bool ga in new[] { false, true })
                    foreach (bool gb in new[] { false, true })
                    {
                        var pa = ModePlanner.Plan(new PlanInput(a, false, Full, ga));
                        var pb = ModePlanner.Plan(new PlanInput(b, false, Full, gb));
                        var sa = State(pa); var sb = State(pb);
                        var steps = ModePlanner.Transition(pa.NvBase, sa, pb.NvBase, sb);
                        Assert.True(ModePlanner.IsSafe(pa.NvBase, pa.DwmKind, steps, pb.NvBase, pb.DwmKind), $"{a}->{b} : {string.Join(", ", steps)}");
                        if (a == b && ga == gb) Assert.Empty(steps);
                    }
    }

    [Fact]
    public void HybrideVersDwmSeul_OrdreRetirerPuisAjouter()
    {
        var h = ModePlanner.Plan(new PlanInput(AppMode.Hybrid, false, Full));
        var d = ModePlanner.Plan(new PlanInput(AppMode.DwmOnly, false, Full));
        var steps = ModePlanner.Transition(h.NvBase, State(h), d.NvBase, State(d)).Select(s => s.Kind).ToList();
        Assert.Equal(new[] { ModePlanner.StepKind.DwmRemove, ModePlanner.StepKind.NvNeutral, ModePlanner.StepKind.DwmInject }, steps);
        var back = ModePlanner.Transition(d.NvBase, State(d), h.NvBase, State(h)).Select(s => s.Kind).ToList();
        Assert.Equal(new[] { ModePlanner.StepKind.DwmRemove, ModePlanner.StepKind.NvApplyBase, ModePlanner.StepKind.DwmInject }, back);
    }

    [Fact]
    public void ReglesParJeu_SeulementLaCompositionChangeAChaud()
    {
        var off = ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, Full, false));
        var on = ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, Full, true));
        var steps = ModePlanner.Transition(off.NvBase, State(off), on.NvBase, State(on));
        Assert.Single(steps);
        Assert.Equal(ModePlanner.StepKind.DwmSetComposition, steps[0].Kind);
    }

    static ModePlanner.DwmState State(EnginePlan p) =>
        new(p.DwmLut != null ? new[] { new DwmLutAssignment(0, 0, p.DwmKind == DwmLutKind.Hdr, p.DwmLut) } : Array.Empty<DwmLutAssignment>(), p.ForceComposition);

    [Fact]
    public void ParseDesModes()
    {
        Assert.Null(AppModes.Parse(null));
        Assert.Equal(AppMode.Hybrid, AppModes.Parse("hybride"));
        foreach (var m in AppModes.All) Assert.Equal(m, AppModes.Parse(AppModes.Key(m)));
        Assert.Throws<FormatException>(() => AppModes.Parse("turbo"));
    }
}

public class Step1ControllerTests
{
    sealed class FakeNv : INvBackend
    {
        public List<string> Calls { get; } = new();
        public bool Active;
        public BaseCheck ApplyBase(NvBase b) { Calls.Add("base"); Active = true; return new BaseCheck(true, true, 0, "ok"); }
        public void Neutral() { Calls.Add("neutral"); Active = false; }
        public bool IsActive() => Active;
    }

    sealed class FakeDwm : IDwmBackend
    {
        public List<string> Calls { get; } = new();
        public bool IpcWorks = true;
        public bool LoadedAtStart;
        public bool? IsLoaded() => LoadedAtStart || Calls.Count > 0;
        public void Inject(IReadOnlyList<DwmLutAssignment> luts, bool force) => Calls.Add($"inject {luts.Count} {(force ? "forced" : "native")}");
        public bool Remove() { Calls.Add("remove"); return true; }
        public bool SetComposition(bool force) { Calls.Add($"comp {force}"); return IpcWorks; }
    }

    [Fact]
    public void Moteur_deja_charge_au_demarrage_retire_si_aucune_LUT()
    {
        // tray relancé : la DLL de la session précédente est encore dans DWM avec ses LUT (C49/Elgato le 10/12)
        var nv = new FakeNv(); var dwm = new FakeDwm { LoadedAtStart = true };
        var ctl = new ModeController(nv, dwm, _ => { });
        var assets = new ProfileAssets("p", "P", "b.nvbase", null, null, null);
        var plan = ModePlanner.Plan(new PlanInput(AppMode.LatencyMin, false, assets));
        ctl.Apply(plan, ModeController.DwmTarget(plan, null, Array.Empty<DwmLutAssignment>()), _ => Step1NvBaseTests.Identity());
        Assert.Equal(new[] { "remove" }, dwm.Calls);
        Assert.Equal(new[] { "base" }, nv.Calls);
        Assert.Empty(ctl.Apply(plan, ModeController.DwmTarget(plan, null, Array.Empty<DwmLutAssignment>()), _ => Step1NvBaseTests.Identity()));
    }

    [Fact]
    public void Aucune_correction_apres_changement_de_mode_neutralise_la_base()
    {
        // 10/12 : Hybride → « Aucune correction » depuis la fenêtre laissait la base (Invalidate oubliait qu'elle était active)
        var nv = new FakeNv(); var dwm = new FakeDwm();
        var ctl = new ModeController(nv, dwm, _ => { });
        var assets = new ProfileAssets("p", "P", "b.nvbase", null, null, null);
        NvBase Load(string _) => Step1NvBaseTests.Identity();
        var lat = ModePlanner.Plan(new PlanInput(AppMode.LatencyMin, false, assets));
        var none = ModePlanner.Plan(new PlanInput(AppMode.None, false, assets));
        ctl.Apply(lat, ModeController.DwmTarget(lat, null, Array.Empty<DwmLutAssignment>()), Load);
        ctl.Invalidate();
        ctl.Apply(none, ModeController.DwmTarget(none, null, Array.Empty<DwmLutAssignment>()), Load);
        Assert.Equal(new[] { "base", "neutral" }, nv.Calls);
        // déjà neutre et état inconnu : rien à faire
        ctl.Invalidate();
        Assert.Empty(ctl.Apply(none, ModeController.DwmTarget(none, null, Array.Empty<DwmLutAssignment>()), Load));
        // déclaré neutre (HDR) : aucune écriture tentée
        ctl.Apply(lat, ModeController.DwmTarget(lat, null, Array.Empty<DwmLutAssignment>()), Load);
        ctl.Invalidate(nvUnknown: false);
        Assert.Empty(ctl.Apply(none, ModeController.DwmTarget(none, null, Array.Empty<DwmLutAssignment>()), Load));
    }

    [Fact]
    public void JoueLesEtapesEtNeRefaitRienSiInchange()
    {
        var nv = new FakeNv(); var dwm = new FakeDwm();
        var ctl = new ModeController(nv, dwm, _ => { });
        var assets = new ProfileAssets("p", "P", "b.nvbase", "full.cube", "resid.cube", null);
        NvBase Load(string _) => Step1NvBaseTests.Identity();
        var plan = ModePlanner.Plan(new PlanInput(AppMode.Hybrid, false, assets));
        var tgt = ModeController.DwmTarget(plan, new DwmLutAssignment(0, 0, false, "resid.cube"), new[] { new DwmLutAssignment(2560, 0, false, "c49.cube") });
        ctl.Apply(plan, tgt, Load);
        Assert.Equal(new[] { "base" }, nv.Calls);
        Assert.Equal(new[] { "inject 2 native" }, dwm.Calls);
        Assert.Empty(ctl.Apply(plan, tgt, Load));

        // Pipeline relu neutre (pilote réinitialisé) → la base est réappliquée, DWM non touché.
        nv.Active = false;
        var steps = ctl.Apply(plan, tgt, Load);
        Assert.Single(steps);
        Assert.Equal(2, nv.Calls.Count);
    }

    [Fact]
    public void CompositionSansIpcRetombeSurReinjection()
    {
        var nv = new FakeNv(); var dwm = new FakeDwm { IpcWorks = false };
        var ctl = new ModeController(nv, dwm, _ => { });
        var assets = new ProfileAssets("p", "P", "b.nvbase", "full.cube", "resid.cube", null);
        NvBase Load(string _) => Step1NvBaseTests.Identity();
        var off = ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, assets, false));
        var on = ModePlanner.Plan(new PlanInput(AppMode.PerGameRules, false, assets, true));
        var lut = new DwmLutAssignment(0, 0, false, "resid.cube");
        ctl.Apply(off, ModeController.DwmTarget(off, lut, Array.Empty<DwmLutAssignment>()), Load);
        ctl.Apply(on, ModeController.DwmTarget(on, lut, Array.Empty<DwmLutAssignment>()), Load);
        Assert.Equal(new[] { "inject 1 native", "comp True", "remove", "inject 1 forced" }, dwm.Calls);
    }
}

public class Step1DwmTests
{
    [Fact]
    public void ParseStatusIpc()
    {
        var s = DwmIpc.ParseStatus("OK version=2.0.0 composition=1 luts=3 overlay=5");
        Assert.NotNull(s);
        Assert.True(s!.ForceComposition);
        Assert.Equal(3, s.LutCount);
        Assert.Equal(5, s.OverlayTestMode);
        Assert.Null(DwmIpc.ParseStatus("ERR commande inconnue"));
        Assert.Null(DwmIpc.ParseStatus(null));
        Assert.Equal("COMPOSITION 1", DwmIpc.Composition(true));
    }

    [Fact]
    public void ProtocoleIdentiqueCoteDllEtCoteCSharp()
    {
        var cpp = File.ReadAllText(TestData.Path(@"native\lutdwm\dllmain.cpp"));
        Assert.Contains($"pipe\\\\{DwmIpc.PipeName}", cpp);
        foreach (var token in new[] { "\"PING\"", "\"STATUS\"", "\"COMPOSITION %d\"", "OK composition=%d", "version=%s composition=%d luts=%d overlay=%d" })
            Assert.Contains(token, cpp);
        Assert.Contains("LutSwitch\\\\dwm", cpp);              // dossier propre, pas celui de colordwm
        Assert.Contains("D:P(A;;GA;;;SY)(A;;GA;;;BA)", cpp);   // pipe réservé à SYSTEM + admins
    }

    [DataFact(@"artifacts\native\Release\lutswitch_dwm.dll")]
    public void DllCompileeExposeLesExports()
    {
        var ex = PeExports.ReadFile(TestData.Path(@"artifacts\native\Release\lutswitch_dwm.dll"));
        Assert.Contains("DwmLutInitialize", ex.Keys);
        Assert.Contains("DwmLutShutdown", ex.Keys);
        Assert.Contains("LutSwitchDwmVersion", ex.Keys);
    }

    [DataFact(TestData.RefCube)]
    public void DepotDesLutEtDuDrapeau()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lutswitch-dwm-{Guid.NewGuid():N}");
        try
        {
            var cube = TestData.Path(TestData.RefCube);
            var luts = new[] { new DwmLutAssignment(0, 0, false, cube), new DwmLutAssignment(-1920, 0, true, cube) };
            DwmEngine.ValidateLuts(luts);
            DwmEngine.Stage(root, luts, true);
            Assert.True(File.Exists(Path.Combine(root, "luts", "0_0.cube")));
            Assert.True(File.Exists(Path.Combine(root, "luts", "-1920_0_hdr.cube")));
            Assert.True(File.Exists(Path.Combine(root, "force_composition.on")));
            DwmEngine.Stage(root, luts.Take(1).ToList(), false);
            Assert.False(File.Exists(Path.Combine(root, "force_composition.on")));
            Assert.Single(Directory.GetFiles(Path.Combine(root, "luts")));
            Assert.Throws<InvalidDataException>(() => DwmEngine.ValidateLuts(new[] { luts[0], luts[0] }));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
