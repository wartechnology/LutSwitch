using System.Diagnostics;
using LutSwitch.Core;

namespace LutSwitch;

/// <summary>
/// Pilote DwmLutGUI par ses arguments en ligne de commande. Une seconde instance transmet
/// ses arguments à l'instance déjà lancée (pipe "DwmLutGUI_args_"), donc :
///   -disable -exit  → retire la LUT de DWM (uninject) puis ferme l'appli ;
///   -apply -minimize → relance et réapplique (comme la tâche DwmLutGUI_Autostart).
/// On ne tue JAMAIS le process : la DLL resterait injectée dans DWM.
/// </summary>
sealed class DwmLutController
{
    const string ProcName = "DwmLutGUI";
    readonly Func<HdrSettings> _settings;

    public DwmLutController(Func<HdrSettings> settings) => _settings = settings;

    public static bool IsRunning()
    {
        var ps = Process.GetProcessesByName(ProcName);
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    /// <summary>Chemin de DwmLutGUI en cours d'exécution, sinon null.</summary>
    public static string? DetectPath()
    {
        foreach (var p in Process.GetProcessesByName(ProcName))
        {
            using (p)
            {
                try { if (p.MainModule?.FileName is { } f) return f; } catch { }
            }
        }
        return null;
    }

    public bool Exists => File.Exists(_settings().DwmLutPath);

    /// <summary>Chemin de DwmLutGUI : celui de la config, sinon celui de l'instance lancée (config neuve : chemin vide).</summary>
    string? ExePath()
    {
        var p = _settings().DwmLutPath;
        return !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : DetectPath();
    }

    public async Task<bool> StopAsync()
    {
        if (!IsRunning()) return true;
        var s = _settings();
        Log.Info($"Coupure DwmLut : {s.StopArguments}");
        if (ExePath() is not { } exe || !Launch(exe, s.StopArguments)) return false;
        if (await WaitAsync(() => !IsRunning(), s.TimeoutSeconds)) { Log.Info("DwmLut coupé."); return true; }
        Log.Error("DwmLut ne s'est pas fermé dans le délai (process laissé tel quel, pas de kill).");
        return false;
    }

    public async Task<bool> StartAsync()
    {
        var s = _settings();
        Log.Info($"Lancement DwmLut : {s.StartArguments}");
        if (ExePath() is not { } exe || !Launch(exe, s.StartArguments)) return false;
        await Task.Delay(1500); // laisse une éventuelle instance relais transmettre ses arguments et se fermer
        if (await WaitAsync(IsRunning, s.TimeoutSeconds)) { Log.Info("DwmLut lancé."); return true; }
        Log.Error("DwmLut n'a pas démarré.");
        return false;
    }

    static bool Launch(string path, string args)
    {
        if (!File.Exists(path)) { Log.Error($"DwmLutGUI introuvable : {path}"); return false; }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, args)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex) { Log.Error($"Lancement DwmLutGUI échoué : {ex.Message}"); return false; }
    }

    static async Task<bool> WaitAsync(Func<bool> cond, int timeoutSeconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSeconds)
        {
            if (cond()) return true;
            await Task.Delay(250);
        }
        return cond();
    }
}
