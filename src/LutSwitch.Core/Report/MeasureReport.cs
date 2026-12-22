using System.Globalization;
using System.Text;
using LutSwitch.Core.Color;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Measure;

namespace LutSwitch.Core.Report;

/// <summary>Rapport Markdown d'une série de mesures (ΔE2000, gamma, xy) — éventuellement comparé à une série « avant ».</summary>
public static class MeasureReport
{
    static string N(double v, string f = "0.00") => double.IsNaN(v) ? "—" : v.ToString(f, Loc.Culture);

    public static string Markdown(ScoreResult s, string title, ScoreResult? before = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}").AppendLine();
        string x = N(s.WhiteXy.x, "0.0000"), y = N(s.WhiteXy.y, "0.0000"), prevCol = before != null ? Loc.Pick(" avant |", " before |") : "";
        sb.AppendLine(Loc.Pick($"Cible : **{s.Target.Name}**, blanc D65. Blanc mesuré : **Y = {N(s.WhiteY, "0.0")} cd/m²**, xy = ({x} ; {y}) [D65 : 0,3127 ; 0,3290]",
                               $"Target: **{s.Target.Name}**, D65 white. Measured white: **Y = {N(s.WhiteY, "0.0")} cd/m²**, xy = ({x}; {y}) [D65: 0.3127; 0.3290]") +
                      (s.BlackY > 0 ? Loc.Pick($", noir {N(s.BlackY, "0.0000")} cd/m², contraste {N(s.Contrast, "0")}:1",
                                               $", black {N(s.BlackY, "0.0000")} cd/m², contrast {N(s.Contrast, "0")}:1") : "") + ".").AppendLine();
        var steps = ModeVerification.Steps(s);
        if (steps.Count > 0) sb.AppendLine($"**{StepSummary.Of(steps).Text}**").AppendLine();

        sb.AppendLine(Loc.Pick("| | ΔE00 moy. / max |", "| | ΔE00 mean / max |") + prevCol);
        sb.AppendLine("|---|---|" + (before != null ? "---|" : ""));
        Row(sb, Loc.Pick("Gris 10–100 %", "Greys 10–100 %"), s.GrayStats, before?.GrayStats);
        if (s.PrimStats.Count > 0) Row(sb, Loc.Pick("Prim./sec. 100 %", "Prim./sec. 100 %"), s.PrimStats, before?.PrimStats);
        var cc = Stats.Of(s.ColorChecker.Select(p => p.DeltaE));
        if (cc.Count > 0) Row(sb, "ColorChecker", cc, before == null ? null : Stats.Of(before.ColorChecker.Select(p => p.DeltaE)));
        Row(sb, Loc.Pick("Tout", "All"), s.AllStats, before?.AllStats);
        sb.AppendLine();

        sb.AppendLine(Loc.Pick("## Gris", "## Greys")).AppendLine();
        sb.AppendLine(Loc.Pick("| Niveau | Y (cd/m²) | Y cible | Écart Y | Tolérance | x | y | gamma | ΔE00 |",
                               "| Level | Y (cd/m²) | Target Y | Y deviation | Tolerance | x | y | gamma | ΔE00 |") + prevCol);
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|" + (before != null ? "---|" : ""));
        foreach (var p in s.Grays(0))
        {
            var xy = p.Measured;
            var prev = before?.Grays(0).FirstOrDefault(q => Math.Abs(q.M.Patch.Rgb.X - p.M.Patch.Rgb.X) < 1e-4);
            var st = p.M.Patch.Kind == PatchKind.Gray ? steps.FirstOrDefault(q => q.Code == Fit.BaseRefiner.Code(p.M.Patch.Rgb.X)) : null;
            string dev = st == null ? "— | —" : $"{(st.Deviation * 100).ToString("+0.0;-0.0;0.0", Loc.Culture)} % | " +
                (!st.Counted ? Loc.Pick("indicatif", "info") : $"±{N(st.Tol * 100, "0.#")} % {(st.Ok ? "✔" : "✖")}");
            sb.AppendLine($"| {N(p.M.Patch.Rgb.X * 100, "0.#")} % | {N(p.M.Xyz.Y, "0.000")} | {N(p.TargetXyz.Y, "0.000")} | {dev} | {N(xy.x, "0.0000")} | {N(xy.y, "0.0000")} | " +
                          $"{(p.Gamma is { } g ? N(g) : "—")} | {N(p.DeltaE)} |" + (before != null ? $" {(prev != null ? N(prev.DeltaE) : "—")} |" : ""));
        }
        sb.AppendLine();

        var cols = s.Patches.Where(p => p.M.Patch.Kind is not (PatchKind.Gray or PatchKind.White)).ToList();
        if (cols.Count > 0)
        {
            sb.AppendLine(Loc.Pick("## Couleurs", "## Colours")).AppendLine();
            sb.AppendLine(Loc.Pick("| Mire | x | y | x cible | y cible | Y / Y cible | ΔE00 |", "| Patch | x | y | Target x | Target y | Y / target Y | ΔE00 |"));
            sb.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var p in cols)
            {
                var m = p.Measured; var t = p.Target;
                sb.AppendLine($"| {p.M.Patch.Label} | {N(m.x, "0.0000")} | {N(m.y, "0.0000")} | {N(t.x, "0.0000")} | {N(t.y, "0.0000")} | " +
                              $"{N(p.TargetXyz.Y > 0 ? p.M.Xyz.Y / p.TargetXyz.Y : double.NaN, "0.000")} | {N(p.DeltaE)} |");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    static void Row(StringBuilder sb, string name, Stats now, Stats? before) =>
        sb.AppendLine($"| {name} | {now} |" + (before != null ? $" {before} |" : ""));
}
