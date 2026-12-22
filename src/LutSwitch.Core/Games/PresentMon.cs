using LutSwitch.Core.Localization;
using System.Globalization;
using LutSwitch.Core.Probe;

namespace LutSwitch.Core.Games;

/// <summary>Statistiques d'une capture PresentMon pour un processus.</summary>
public sealed record LatencyStats(
    string Application,
    int Frames,
    IReadOnlyDictionary<string, double> ModeShare,
    string DominantMode,
    double InputLatencyMean,
    double InputLatencyP99,
    double InputLatencyWorst1Mean,
    double DisplayLatencyMean,
    double FrameTimeMean,
    int InputSamples)
{
    /// <summary>Le jeu n'est pas composé par DWM : Independent Flip (matériel ou non) ou plein écran exclusif.</summary>
    public bool IndependentFlip => DominantMode.Contains("Independent Flip", StringComparison.OrdinalIgnoreCase)
                                   || DominantMode.StartsWith("Hardware: Legacy", StringComparison.OrdinalIgnoreCase);

    public double Fps => FrameTimeMean > 0 ? 1000 / FrameTimeMean : double.NaN;

    public string Summary(CultureInfo? c = null)
    {
        c ??= CultureInfo.CurrentCulture;
        string F(double v) => double.IsNaN(v) ? "—" : v.ToString("0.0", c);
        return string.Format(c, Loc.Pick("{0} ({1:0} %) — entrée→affichage {2} ms moy., 1 % pires {3} ms — {4} img/s", "{0} ({1:0} %) — input→display {2} ms mean, worst 1 % {3} ms — {4} fps"),
            DominantMode, ModeShare.TryGetValue(DominantMode, out var s) ? s * 100 : 0, F(InputLatencyMean), F(InputLatencyP99), F(Fps));
    }
}

/// <summary>
/// Lecture des CSV PresentMon (1.x et 2.x : noms de colonnes « Ms… » ou v2). Utilisé pour le test de latence intégré :
/// mode de présentation (Independent Flip / Composed: Flip) et latence entrée → photon.
/// </summary>
public static class PresentMonCsv
{
    static readonly string[] ModeCols = { "PresentMode" };
    static readonly string[] InputCols = { "MsAllInputToPhotonLatency", "AllInputToPhotonLatency", "MsClickToPhotonLatency", "ClickToPhotonLatency" };
    static readonly string[] DisplayCols = { "MsUntilDisplayed", "DisplayLatency", "MsDisplayLatency" };
    static readonly string[] FrameCols = { "MsBetweenPresents", "FrameTime", "MsBetweenAppStart" };

    public static List<LatencyStats> Load(string path) => Parse(File.ReadLines(path));

    public static List<LatencyStats> Parse(IEnumerable<string> lines)
    {
        using var e = lines.GetEnumerator();
        if (!e.MoveNext()) return new();
        var head = e.Current.Split(',');
        int Col(params string[] names)
        {
            foreach (var n in names)
            {
                int i = Array.FindIndex(head, h => h.Trim().Equals(n, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) return i;
            }
            return -1;
        }
        int app = Col("Application", "ProcessName"), mode = Col(ModeCols), inp = Col(InputCols), disp = Col(DisplayCols), frame = Col(FrameCols);
        if (app < 0 || mode < 0) throw new FormatException("CSV PresentMon : colonnes Application / PresentMode absentes");
        var per = new Dictionary<string, (Dictionary<string, int> Modes, List<double> Inp, List<double> Disp, List<double> Frame)>(StringComparer.OrdinalIgnoreCase);
        while (e.MoveNext())
        {
            var f = e.Current.Split(',');
            if (f.Length <= Math.Max(app, mode)) continue;
            if (!per.TryGetValue(f[app], out var acc)) per[f[app]] = acc = (new(), new(), new(), new());
            acc.Modes[f[mode]] = acc.Modes.GetValueOrDefault(f[mode]) + 1;
            Add(acc.Inp, f, inp); Add(acc.Disp, f, disp); Add(acc.Frame, f, frame);
        }
        return per.Select(kv => Stats(kv.Key, kv.Value.Modes, kv.Value.Inp, kv.Value.Disp, kv.Value.Frame)).OrderByDescending(s => s.Frames).ToList();
    }

    static void Add(List<double> l, string[] f, int i)
    {
        if (i < 0 || i >= f.Length) return;
        if (double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)) l.Add(v);
    }

    static LatencyStats Stats(string app, Dictionary<string, int> modes, List<double> inp, List<double> disp, List<double> frame)
    {
        int n = modes.Values.Sum();
        var share = modes.ToDictionary(kv => kv.Key, kv => kv.Value / (double)n);
        var dom = modes.OrderByDescending(kv => kv.Value).First().Key;
        double mean = inp.Count > 0 ? inp.Average() : double.NaN;
        double p99 = double.NaN, worst = double.NaN;
        if (inp.Count > 0)
        {
            var s = inp.OrderBy(v => v).ToArray();
            p99 = s[(int)Math.Min(s.Length - 1, Math.Floor(0.99 * (s.Length - 1)))];
            int k = Math.Max(1, s.Length / 100);
            worst = s.Skip(s.Length - k).Average();
        }
        return new LatencyStats(app, n, share, dom, mean, p99, worst, disp.Count > 0 ? disp.Average() : double.NaN,
            frame.Count > 0 ? frame.Average() : double.NaN, inp.Count);
    }
}

/// <summary>
/// Pilotage de PresentMon (programme externe, licence MIT, non distribué dans l'exe) : capture de N secondes d'un processus.
/// Nécessite les droits administrateur (ETW) — LutSwitch les a.
/// </summary>
public sealed class PresentMonRunner
{
    readonly string _exe;
    readonly IProcessRunner _run;
    public PresentMonRunner(string exe, IProcessRunner? runner = null) { _exe = exe; _run = runner ?? new ProcessRunner(); }

    /// <summary>Arguments PresentMon 2.x (console).</summary>
    public static List<string> Args(string processName, string csv, int seconds) => new()
    {
        "--process_name", processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName : processName + ".exe",
        "--output_file", csv,
        "--timed", seconds.ToString(CultureInfo.InvariantCulture),
        "--terminate_after_timed",
        "--no_console_stats",
        "--session_name", "LutSwitch_PresentMon",
        "--stop_existing_session",
    };

    /// <summary>
    /// PresentMon : réglage explicite, sinon tools\PresentMon*.exe à côté de l'exe (ou en remontant), sinon le PATH.
    /// </summary>
    public static string? Locate(string? configured, string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
        var d = new DirectoryInfo(baseDir);
        for (int i = 0; i < 5 && d != null; i++, d = d.Parent)
            foreach (var sub in new[] { "tools", "." })
            {
                var dir = Path.Combine(d.FullName, sub);
                if (!Directory.Exists(dir)) continue;
                var f = Directory.GetFiles(dir, "PresentMon*.exe").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (f != null) return f;
            }
        // installation officielle d'Intel (PresentMon 2.x : console dans PresentMonConsoleApplication)
        var intel = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Intel", "PresentMon", "PresentMonConsoleApplication");
        if (Directory.Exists(intel) && Directory.GetFiles(intel, "PresentMon*.exe").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } pm) return pm;
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (!Directory.Exists(p)) continue;
                var f = Directory.GetFiles(p, "PresentMon*.exe").FirstOrDefault();
                if (f != null) return f;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Capture <paramref name="seconds"/> s du processus ; renvoie les statistiques et le chemin du CSV.</summary>
    public async Task<(LatencyStats Stats, string Csv)> CaptureAsync(string processName, string workDir, int seconds = 20, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workDir);
        var csv = Path.Combine(workDir, $"presentmon-{Path.GetFileNameWithoutExtension(processName)}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var r = await _run.RunAsync(_exe, Args(processName, csv, seconds), workDir, TimeSpan.FromSeconds(seconds + 30), ct);
        if (!File.Exists(csv))
            throw new InvalidOperationException(Loc.Pick($"PresentMon n'a pas produit de fichier (code {r.ExitCode}) :\n{string.Join('\n', r.All.Split('\n').TakeLast(8))}", $"PresentMon produced no file (code {r.ExitCode}):\n{string.Join('\n', r.All.Split('\n').TakeLast(8))}"));
        var all = PresentMonCsv.Load(csv);
        var stats = all.FirstOrDefault(s => s.Application.Equals(Path.GetFileName(processName), StringComparison.OrdinalIgnoreCase)
                                            || Path.GetFileNameWithoutExtension(s.Application).Equals(Path.GetFileNameWithoutExtension(processName), StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault()
                    ?? throw new InvalidOperationException(Loc.Pick("aucune image capturée : le jeu affiche-t-il quelque chose (pas en pause, au premier plan) ?", "no frame captured: is the game showing something (not paused, in the foreground)?"));
        return (stats, csv);
    }
}
