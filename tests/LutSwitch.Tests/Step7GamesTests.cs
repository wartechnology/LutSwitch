using System.Globalization;
using LutSwitch.Core.Games;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Probe;
using Xunit;
using Xunit.Abstractions;

namespace LutSwitch.Tests;

/// <summary>Étape 7 : latence (PresentMon), bascule HDR propre.</summary>
public class Step7GamesTests
{
    readonly ITestOutputHelper _out;
    public Step7GamesTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Csv_PresentMon_reproduit_les_mesures_de_la_spec()
    {
        // Spec §3 : sans DWM LUT 4,5 ms moy. / 6,1 ms 1 % pires, Independent Flip ; avec 7,4 / 10,1, Composed: Flip.
        var sans = PresentMonCsv.Load(TestData.Path(TestData.PmWithout)).First(s => s.Application == "Megabonk.exe");
        var avec = PresentMonCsv.Load(TestData.Path(TestData.PmWith)).First(s => s.Application == "Megabonk.exe");
        foreach (var s in new[] { sans, avec })
            _out.WriteLine($"{s.Frames} images, {s.DominantMode} : moy {s.InputLatencyMean:0.00} p99 {s.InputLatencyP99:0.00} pire 1 % {s.InputLatencyWorst1Mean:0.00} ({s.InputSamples} échantillons), {s.Fps:0} img/s — {s.Summary(CultureInfo.GetCultureInfo("fr-FR"))}");
        Assert.True(sans.IndependentFlip);
        Assert.False(avec.IndependentFlip);
        Assert.Equal("Composed: Flip", avec.DominantMode);
        Assert.InRange(sans.InputLatencyMean, 4.3, 4.7);
        Assert.InRange(avec.InputLatencyMean, 7.2, 7.6);
        Assert.InRange(sans.InputLatencyP99, 6.0, 6.2);              // « 1 % pires » de la spec = 99e centile
        Assert.InRange(avec.InputLatencyP99, 10.0, 10.2);
        Assert.InRange(avec.InputLatencyMean - sans.InputLatencyMean, 2.5, 3.5);
        Assert.InRange(Math.Abs(sans.Fps - avec.Fps) / sans.Fps, 0, 0.05);   // « les FPS ne changent pas »
    }

    [Fact]
    public void Csv_noms_de_colonnes_v2_acceptes()
    {
        var lines = new[]
        {
            "Application,ProcessID,PresentMode,FrameTime,DisplayLatency,AllInputToPhotonLatency",
            "game.exe,1,Hardware: Independent Flip,4.0,3.0,5.0",
            "game.exe,1,Hardware: Independent Flip,4.0,3.0,NA",
            "game.exe,1,Composed: Flip,4.0,3.0,9.0",
            "dwm.exe,2,Composed: Flip,16.6,1.0,NA",
        };
        var s = PresentMonCsv.Parse(lines);
        var g = s.First(x => x.Application == "game.exe");
        Assert.Equal(3, g.Frames);
        Assert.True(g.IndependentFlip);
        Assert.Equal(2, g.InputSamples);
        Assert.Equal(7.0, g.InputLatencyMean, 6);
        Assert.Equal(250, g.Fps, 6);
    }

    sealed class FakePresentMon : IProcessRunner
    {
        public List<string> Args = new();
        public Task<ProcResult> RunAsync(string exe, IReadOnlyList<string> args, string? workDir, TimeSpan timeout, CancellationToken ct)
        {
            Args = args.ToList();
            var csv = args[args.ToList().IndexOf("--output_file") + 1];
            File.Copy(TestData.Path(TestData.PmWithout), csv);
            return Task.FromResult(new ProcResult(0, "", "", false));
        }
    }

    [Fact]
    public async Task Capture_PresentMon_arguments_et_resultat()
    {
        var fake = new FakePresentMon();
        var dir = Path.Combine(Path.GetTempPath(), "ls-pm-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (st, csv) = await new PresentMonRunner("PresentMon.exe", fake).CaptureAsync("Megabonk", dir, 20);
            Assert.Equal(new[] { "--process_name", "Megabonk.exe", "--output_file", csv, "--timed", "20", "--terminate_after_timed", "--no_console_stats",
                "--session_name", "LutSwitch_PresentMon", "--stop_existing_session" }, fake.Args);
            Assert.True(st.IndependentFlip);
            Assert.Equal("Megabonk.exe", st.Application);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    /// <summary>Écran + pilote simulés : le pilote refuse de retirer la base une fois en HDR (comportement NVIDIA réel).</summary>
    sealed class FakeTarget : IHdrSwitchTarget
    {
        public bool Hdr, Base = true, StuckBase, HdrRefused;
        public int HdrDelayPolls;
        int _polls;
        public readonly List<string> Log = new();
        public bool IsHdr() { if (_polls > 0) { _polls--; return !Hdr; } return Hdr; }
        public void SetHdr(bool on) { Log.Add("hdr " + on); if (on && HdrRefused) return; Hdr = on; _polls = HdrDelayPolls; }
        public bool BaseActive() => Base;
        public void ApplyPlan(bool hdr)
        {
            Log.Add("plan " + (hdr ? "hdr" : "sdr"));
            if (Hdr && !hdr) throw new InvalidOperationException("plan SDR en HDR");
            if (hdr) { if (!StuckBase && !Hdr) Base = false; }   // en HDR, le pilote refuse toute modification
            else Base = true;
        }
    }

    static Task NoDelay(TimeSpan _) => Task.CompletedTask;

    [Fact]
    public async Task Bascule_HDR_neutralise_avant_d_allumer()
    {
        var t = new FakeTarget { HdrDelayPolls = 3 };
        var r = await HdrSwitch.ToHdrAsync(t, TimeSpan.FromSeconds(5), NoDelay);
        foreach (var s in r.Steps) _out.WriteLine(s);
        Assert.True(r.Ok && r.Hdr);
        Assert.False(t.Base);
        Assert.Equal(new[] { "plan hdr", "hdr True", "plan hdr" }, t.Log);
        var back = await HdrSwitch.ToSdrAsync(t, TimeSpan.FromSeconds(5), NoDelay);
        Assert.True(back.Ok && !back.Hdr);
        Assert.True(t.Base);
        Assert.Equal(new[] { "plan hdr", "hdr True", "plan hdr", "hdr False", "plan sdr" }, t.Log);
    }

    [Fact]
    public async Task Bascule_HDR_refusee_si_la_base_reste_active()
    {
        var t = new FakeTarget { StuckBase = true };
        var r = await HdrSwitch.ToHdrAsync(t, TimeSpan.FromSeconds(1), NoDelay);
        _out.WriteLine(r.Message);
        Assert.False(r.Ok);
        Assert.False(t.Hdr);                                 // HDR jamais allumé
        Assert.DoesNotContain("hdr True", t.Log);
        Assert.True(t.Base);                                 // plan SDR remis
    }

    [Fact]
    public async Task Bascule_HDR_echec_ecran_remet_le_SDR()
    {
        var t = new FakeTarget { HdrRefused = true };
        var r = await HdrSwitch.ToHdrAsync(t, TimeSpan.FromSeconds(1), NoDelay);
        Assert.False(r.Ok);
        Assert.True(t.Base);
        Assert.Equal("plan sdr", t.Log[^1]);
    }
}
