using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Probe;

/// <summary>Résultat d'un processus externe.</summary>
public sealed record ProcResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public string All => StdOut + StdErr;
}

/// <summary>Lancement de processus (abstrait pour les tests : aucun outil de sonde n'est lancé pendant les tests).</summary>
public interface IProcessRunner
{
    Task<ProcResult> RunAsync(string exe, IReadOnlyList<string> args, string? workDir, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcResult> RunAsync(string exe, IReadOnlyList<string> args, string? workDir, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.Latin1, StandardErrorEncoding = Encoding.Latin1,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Pick($"impossible de lancer {exe}", $"could not start {exe}"));
        ChildJob.Attach(p);
        var so = p.StandardOutput.ReadToEndAsync(ct);
        var se = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        bool timedOut = false;
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            // Processus lancé par nous : on peut l'arrêter (jamais un processus système).
            try { p.Kill(entireProcessTree: true); } catch { }
            if (!timedOut) throw;
        }
        return new ProcResult(timedOut ? -1 : p.ExitCode, await so, await se, timedOut);
    }
}

/// <summary>Localisation et lignes de commande ArgyllCMS (exécutables externes, AGPL — jamais liés au programme).</summary>
public static class ArgyllTools
{
    public static readonly string[] Tools = { "spotread", "dispread", "targen", "colprof", "collink", "dispcal" };

    /// <summary>
    /// Cherche le dossier bin d'Argyll : réglage explicite, variable ARGYLL_BIN, copie livrée (tools\argyll\bin), copie téléchargée par DisplayCAL
    /// (%APPDATA%\DisplayCAL\dl\Argyll_V*\bin, la plus récente), puis le PATH.
    /// </summary>
    public static string? Locate(string? configured = null)
    {
        foreach (var c in Candidates(configured))
            if (!string.IsNullOrEmpty(c) && File.Exists(System.IO.Path.Combine(c, "spotread.exe"))) return c;
        return null;
    }

    static IEnumerable<string?> Candidates(string? configured)
    {
        yield return string.IsNullOrEmpty(configured) ? configured : Environment.ExpandEnvironmentVariables(configured);
        yield return Environment.GetEnvironmentVariable("ARGYLL_BIN");
        // copie livrée avec LutSwitch (paquet) : tools\argyll\bin à côté de l'exe
        yield return System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "argyll", "bin");
        var dl = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DisplayCAL", "dl");
        if (Directory.Exists(dl))
            foreach (var d in Directory.GetDirectories(dl, "Argyll_V*").OrderByDescending(VersionOf))
                yield return System.IO.Path.Combine(d, "bin");
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            yield return p.Trim();
    }

    static Version VersionOf(string dir)
    {
        var m = Regex.Match(System.IO.Path.GetFileName(dir), @"(\d+)\.(\d+)\.(\d+)");
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : new Version(0, 0);
    }

    public static string Exe(string bin, string tool) => System.IO.Path.Combine(bin, tool + ".exe");

    /// <summary>Arguments targen pour un jeu de profilage écran (≥ 1000 patchs par défaut).</summary>
    public static List<string> TargenArgs(string basename, int patches = 1000, int singleSteps = 17, int graySteps = 33, int whites = 4, int blacks = 4) =>
        new() { "-v", "-d3", $"-e{whites}", $"-B{blacks}", $"-s{singleSteps}", $"-g{graySteps}", $"-f{patches}", basename };
}

/// <summary>Options de la sonde, communes à spotread et dispread.</summary>
public sealed record ProbeOptions
{
    /// <summary>Numéro de port Argyll (-c), 1 = première sonde USB.</summary>
    public int Port { get; init; } = 1;
    /// <summary>Type d'écran (-y), ex. « r » pour une i1Display Pro en mode rafraîchissement (repris de DisplayCAL : -yr).</summary>
    public string? DisplayType { get; init; } = "r";
    /// <summary>Correction spectrale .ccss ou matrice .ccmx (-X), indispensable sur WOLED.</summary>
    public string? Correction { get; init; }
    /// <summary>Désactive l'étalonnage initial de la sonde si possible (-N).</summary>
    public bool NoCalibration { get; init; }
    /// <summary>Mode haute résolution (-H), sondes spectrales.</summary>
    public bool HighRes { get; init; }
    /// <summary>Délai max. d'une lecture (le lancement de spotread réinitialise la sonde : ~1–3 s).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>spotread lancé une fois pour toute la mesure (rapide) au lieu d'un lancement par lecture.</summary>
    public bool Session { get; init; }

    /// <summary>Sonde réelle selon les options (session ou une lecture par lancement).</summary>
    public IProbe CreateProbe(string argyllBin) => Session ? new SpotreadSessionProbe(argyllBin, this) : new SpotreadProbe(argyllBin, this);

    public IEnumerable<string> CommonArgs()
    {
        yield return $"-c{Port}";
        if (!string.IsNullOrEmpty(DisplayType)) yield return $"-y{DisplayType}";
        if (!string.IsNullOrEmpty(Correction)) { yield return "-X"; yield return Correction!; }
        if (NoCalibration) yield return "-N";
        if (HighRes) yield return "-H";
    }
}

public static class Spotread
{
    /// <summary>Une seule lecture en émission puis sortie (-e -O), sans interaction clavier.</summary>
    public static List<string> Args(ProbeOptions o) => new[] { "-e", "-O" }.Concat(o.CommonArgs()).ToList();

    static readonly Regex Result = new(@"Result is XYZ:\s*([-+0-9.eE]+)\s+([-+0-9.eE]+)\s+([-+0-9.eE]+)", RegexOptions.Compiled);
    static readonly string[] Errors = { "No instruments", "Instrument initialisation failed", "Failed to", "Error -", "Unable to", "Can't open", "failed with" };

    /// <summary>Extrait le dernier « Result is XYZ: X Y Z » (cd/m² en émission). Null + message si erreur.</summary>
    public static Vec3? Parse(string output, out string? error)
    {
        error = null;
        Match? last = null;
        foreach (Match m in Result.Matches(output)) last = m;
        if (last != null)
            return new Vec3(D(last.Groups[1].Value), D(last.Groups[2].Value), D(last.Groups[3].Value));
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => Errors.Any(e => l.Contains(e, StringComparison.OrdinalIgnoreCase)));
        error = line ?? (output.Length == 0 ? "aucune sortie de spotread" : "lecture absente de la sortie de spotread");
        return null;
    }

    static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}

public static class Dispread
{
    /// <summary>
    /// Profilage natif par dispread avec sa propre fenêtre (comme DisplayCAL : -d1 -c1 -yr -X …).
    /// <paramref name="patchScale"/> : taille de la mire (-P 0.5,0.5,scale). <paramref name="whiteDrift"/> : compensation de dérive (-Iw).
    /// </summary>
    public static List<string> Args(ProbeOptions o, string basename, int display = 1, double patchScale = 1.0, bool whiteDrift = true, bool blackBackground = true)
    {
        var a = new List<string> { "-v", $"-d{display}" };
        a.AddRange(o.CommonArgs());
        a.Add($"-P0.5,0.5,{patchScale.ToString("0.###", CultureInfo.InvariantCulture)}");
        if (blackBackground) a.Add("-F");
        if (whiteDrift) a.Add("-Iw");
        a.Add(basename);
        return a;
    }
}
