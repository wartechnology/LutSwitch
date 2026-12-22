using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LutSwitch.Core.Probe;

/// <summary>
/// Lancement d'un outil Argyll qui pose des questions au clavier (dispread, spotread interactif).
/// Avec la variable d'environnement <c>ARGYLL_NOT_INTERACTIVE</c>, Argyll lit ses touches sur l'entrée standard
/// (c'est ce que fait DisplayCAL) : on surveille la sortie et on répond aux invites connues.
/// </summary>
public static class ArgyllInteractive
{
    /// <summary>Invites d'Argyll auxquelles on répond « continuer » (espace).</summary>
    public static readonly Regex ContinuePrompt = new(@"(any other key to continue|hit any key to continue|Hit any key|any other key to take a reading)\s*:?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<ProcResult> RunAsync(string exe, IReadOnlyList<string> args, string workDir, TimeSpan timeout,
        Func<string, string?> respond, IProgress<string>? lines = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Latin1, StandardErrorEncoding = Encoding.Latin1,
        };
        psi.Environment["ARGYLL_NOT_INTERACTIVE"] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Pick($"impossible de lancer {exe}", $"could not start {exe}"));
        ChildJob.Attach(p);   // arrêté avec LutSwitch
        var all = new StringBuilder();
        var err = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var buf = new char[4096];
        var pending = new StringBuilder();
        bool timedOut = false;
        try
        {
            while (true)
            {
                int n = await p.StandardOutput.ReadAsync(buf.AsMemory(), cts.Token);
                if (n == 0) break;
                all.Append(buf, 0, n);
                pending.Append(buf, 0, n);
                var text = pending.ToString();
                int nl = text.LastIndexOf('\n');
                if (nl >= 0)
                {
                    foreach (var l in text[..nl].Split('\n')) lines?.Report(l.TrimEnd('\r'));
                    pending.Clear().Append(text[(nl + 1)..]);
                }
                // invite sans retour à la ligne : réponse éventuelle
                var tail = pending.ToString();
                var answer = respond(tail.Length > 0 ? tail : text);
                if (answer != null)
                {
                    await p.StandardInput.WriteAsync(answer);
                    await p.StandardInput.FlushAsync();
                    pending.Clear();
                }
            }
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { p.Kill(entireProcessTree: true); } catch { }   // processus lancé par nous
            if (!timedOut) throw;
        }
        return new ProcResult(timedOut ? -1 : p.ExitCode, all.ToString(), await err, timedOut);
    }

    /// <summary>Réponse par défaut : espace à chaque invite « continuer ».</summary>
    public static string? AutoContinue(string tail) => ContinuePrompt.IsMatch(tail) ? " \n" : null;
}

/// <summary>Profilage complet de l'écran : targen → dispread (sonde, fenêtre Argyll) → .ti3.</summary>
public sealed class ProfilingRun
{
    readonly string _bin;
    public ProfilingRun(string argyllBin) => _bin = argyllBin;

    /// <summary>Génère le jeu de patchs (fichier seulement).</summary>
    public async Task<string> ChartAsync(string workDir, string name, int patches = 1000, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workDir);
        var r = await new ProcessRunner().RunAsync(ArgyllTools.Exe(_bin, "targen"), ArgyllTools.TargenArgs(name, patches), workDir, TimeSpan.FromMinutes(5), ct);
        var ti1 = Path.Combine(workDir, name + ".ti1");
        if (r.ExitCode != 0 || !File.Exists(ti1)) throw new InvalidOperationException(Loc.Pick("targen a échoué :\n", "targen failed:\n") + r.All);
        return ti1;
    }

    /// <summary>
    /// ⚠ Matériel : lance dispread (affiche ses mires sur l'écran <paramref name="display"/> et lit la sonde). Durée ~1 s par patch.
    /// À n'appeler qu'après confirmation de l'utilisateur, base GPU neutre et DWM LUT coupé (mesure native).
    /// </summary>
    public async Task<string> MeasureAsync(string workDir, string name, ProbeOptions o, int display, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var r = await ArgyllInteractive.RunAsync(ArgyllTools.Exe(_bin, "dispread"), Dispread.Args(o, name, display), workDir,
            TimeSpan.FromHours(3), ArgyllInteractive.AutoContinue, log, ct);
        var ti3 = Path.Combine(workDir, name + ".ti3");
        if (r.ExitCode != 0 || !File.Exists(ti3)) throw new InvalidOperationException(Loc.Pick("dispread a échoué :\n", "dispread failed:\n") + string.Join('\n', r.All.Split('\n').TakeLast(15)));
        return ti3;
    }
}
