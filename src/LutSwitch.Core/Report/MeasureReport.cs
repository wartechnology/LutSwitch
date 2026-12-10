using System.Globalization;
using System.Text;
using LutSwitch.Core.Color;
using LutSwitch.Core.Measure;

namespace LutSwitch.Core.Report;

/// <summary>Rapport Markdown d'une série de mesures (ΔE2000, gamma, xy) — éventuellement comparé à une série « avant ».</summary>
public static class MeasureReport
{
    static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    static string N(double v, string f = "0.00") => double.IsNaN(v) ? "—" : v.ToString(f, Fr);

    public static string Markdown(ScoreResult s, string title, ScoreResult? before = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}").AppendLine();
        sb.AppendLine($"Cible : **{s.Target.Name}**, blanc D65. Blanc mesuré : **Y = {N(s.WhiteY, "0.0")} cd/m²**, " +
                      $"xy = ({N(s.WhiteXy.x, "0.0000")} ; {N(s.WhiteXy.y, "0.0000")}) [D65 : 0,3127 ; 0,3290]" +
                      (s.BlackY > 0 ? $", noir {N(s.BlackY, "0.0000")} cd/m², contraste {N(s.Contrast, "0")}:1" : "") + ".").AppendLine();

        sb.AppendLine("| | ΔE00 moy. / max |" + (before != null ? " avant |" : ""));
        sb.AppendLine("|---|---|" + (before != null ? "---|" : ""));
        Row(sb, "Gris 10–100 %", s.GrayStats, before?.GrayStats);
        if (s.PrimStats.Count > 0) Row(sb, "Prim./sec. 100 %", s.PrimStats, before?.PrimStats);
        var cc = Stats.Of(s.ColorChecker.Select(p => p.DeltaE));
        if (cc.Count > 0) Row(sb, "ColorChecker", cc, before == null ? null : Stats.Of(before.ColorChecker.Select(p => p.DeltaE)));
        Row(sb, "Tout", s.AllStats, before?.AllStats);
        sb.AppendLine();

        sb.AppendLine("## Gris").AppendLine();
        sb.AppendLine("| Niveau | Y (cd/m²) | Y cible | x | y | gamma | ΔE00 |" + (before != null ? " avant |" : ""));
        sb.AppendLine("|---|---|---|---|---|---|---|" + (before != null ? "---|" : ""));
        foreach (var p in s.Grays(0))
        {
            var xy = p.Measured;
            var prev = before?.Grays(0).FirstOrDefault(q => Math.Abs(q.M.Patch.Rgb.X - p.M.Patch.Rgb.X) < 1e-4);
            sb.AppendLine($"| {N(p.M.Patch.Rgb.X * 100, "0.#")} % | {N(p.M.Xyz.Y, "0.000")} | {N(p.TargetXyz.Y, "0.000")} | {N(xy.x, "0.0000")} | {N(xy.y, "0.0000")} | " +
                          $"{(p.Gamma is { } g ? N(g) : "—")} | {N(p.DeltaE)} |" + (before != null ? $" {(prev != null ? N(prev.DeltaE) : "—")} |" : ""));
        }
        sb.AppendLine();

        var cols = s.Patches.Where(p => p.M.Patch.Kind is not (PatchKind.Gray or PatchKind.White)).ToList();
        if (cols.Count > 0)
        {
            sb.AppendLine("## Couleurs").AppendLine();
            sb.AppendLine("| Mire | x | y | x cible | y cible | Y / Y cible | ΔE00 |");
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
