using System.Text.RegularExpressions;
using LutSwitch.Core;
using LutSwitch.Core.Color;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Report;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>Verdict de luminance des vérifications rapide et complète, rapports dans les deux langues, textes sans tutoiement.</summary>
public class Lot1Tests
{
    /// <summary>Écran parfait à 200 cd/m², avec un facteur de luminance choisi sur un niveau de gris.</summary>
    static MeasurementSet Perfect(ColorTarget t, double badLevel = -1, double factor = 1)
    {
        var set = new MeasurementSet();
        foreach (var p in MeasurementPlans.QuickVerify())
        {
            var q = p.Quantized(10);
            var xyz = t.Primaries.RgbToXyz() * q.Map(v => t.Eotf(v)) * 200;
            if (Math.Abs(p.Rgb.X - badLevel) < 1e-6 && p.Kind == PatchKind.Gray) xyz *= factor;
            set.Items.Add(new Measurement(p, xyz));
        }
        return set;
    }

    [Fact]
    public void Ombre_trop_claire_signalee_malgre_un_bon_deltaE()
    {
        Loc.Set("fr");
        var t = ColorTarget.Rec709G24;
        var ok = StepSummary.Of(ModeVerification.Steps(Scoring.Score(Perfect(t), t)));
        Assert.True(ok.Counted >= 15);
        Assert.Equal(0, ok.Bad);
        Assert.True(Math.Abs(ok.WorstDeviation) < 0.002, $"{ok.WorstDeviation}");      // cible prise au niveau 10 bits réellement affiché

        var score = Scoring.Score(Perfect(t, 0.10, 1.19), t);
        var steps = ModeVerification.Steps(score);
        var sum = StepSummary.Of(steps);
        Assert.Equal(1, sum.Bad);
        Assert.Equal(0.19, sum.WorstDeviation, 2);
        Assert.Equal(0.10, sum.WorstLevel, 2);
        Assert.False(ModeVerification.Conform(score, sum));
        Assert.Contains("+19 % à 10 %", MeasureReport.Markdown(score, "Vérification"));
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("en")]
    public void Rapport_relu_par_l_historique_dans_les_deux_langues(string lang)
    {
        try
        {
            Loc.Set(lang);
            var s = Scoring.Score(Perfect(ColorTarget.Rec709G24, 0.5, 1.10), ColorTarget.Rec709G24);
            var md = MeasureReport.Markdown(s, "x");
            var r = new CalibrationRecord();
            CalibrationHistory.ReadScores(r, md);
            Assert.Equal(s.GrayStats.Max, r.GrayMax!.Value, 2);
            Assert.NotNull(r.ColorMean);
            if (lang == "en") Assert.DoesNotMatch("[éèàç«»]", md);
        }
        finally { Loc.Set("fr"); }
    }

    [Fact]
    public void Description_du_plan_traduite_sans_changer_la_signature()
    {
        try
        {
            var plan = new EnginePlan(AppMode.Hybrid, @"C:\\a\\b.nvbase", DwmLutKind.Residual, @"C:\\a\\r.cube", false, Array.Empty<string>());
            Loc.Set("fr"); var sig = plan.Describe(); Assert.Equal(sig, plan.Text);
            Loc.Set("en"); Assert.Equal(sig, plan.Describe());
            Assert.Equal("GPU base b.nvbase + residual LUT in DWM (r.cube); native composition", plan.Text);
        }
        finally { Loc.Set("fr"); }
    }

    [Fact]
    public void Textes_francais_au_vouvoiement_et_anglais_sans_accents_francais()
    {
        var src = File.ReadAllText(TestData.Path(@"src\LutSwitch.Core\Localization\Loc.cs"));
        int cut = src.IndexOf("[\"common.ok\"]", src.IndexOf("[\"common.ok\"]", StringComparison.Ordinal) + 5, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)\b(tu|ton|tes|toi|clique|choisis)\b", src[..cut]);
        Assert.DoesNotMatch(@"[«»]|Minimum latency|[Pp]iloted display", src[cut..]);
    }

    [Fact]
    public void Scripts_d_installation_lisibles_par_Windows_PowerShell()
    {
        foreach (var f in new[] { "Install-LutSwitch.ps1", "Uninstall-LutSwitch.ps1" })
        {
            var b = File.ReadAllBytes(TestData.Path(@"installer\" + f));
            Assert.True(b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF, f + " : BOM absent (accents illisibles sous PowerShell 5.1)");
            var t = System.Text.Encoding.UTF8.GetString(b);
            Assert.DoesNotMatch(@"\bpwsh\b", t);
            Assert.DoesNotMatch("[\u201C\u201D]", t);      // guillemets que PowerShell prend pour des délimiteurs
        }
    }
}
