using LutSwitch.Core.Localization;
using System.Diagnostics;
using LutSwitch.App;
using LutSwitch.Core;
using LutSwitch.Core.Games;

namespace LutSwitch;

sealed partial class TrayApp
{
    /// <summary>Test de latence : capture PresentMon du jeu en cours (mode de présentation + latence entrée → affichage).</summary>
    async Task<LatencyReport> LatencyTestCoreAsync(GameEntry game, CancellationToken ct)
    {
        var exe = PresentMonRunner.Locate(_cfg.GameMode.PresentMonPath, AppContext.BaseDirectory)
                  ?? throw new InvalidOperationException(Loc.Pick("PresentMon introuvable : indiquer gameMode.presentMonPath dans lutswitch.json (PresentMon 2.x, licence MIT)", "PresentMon not found: set gameMode.presentMonPath in lutswitch.json (PresentMon 2.x, MIT licence)"));
        var procs = Process.GetProcessesByName(game.ProcessName);
        bool running = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        if (!running) throw new InvalidOperationException(Loc.Pick($"{game.Exe} n'est pas lancé : lancez le jeu, puis le test", $"{game.Exe} is not running: start the game, then the test"));
        var (st, csv) = await new PresentMonRunner(exe).CaptureAsync(game.Exe, Path.Combine(_cfg.OutputPath, "latence"), Math.Clamp(_cfg.GameMode.LatencySeconds, 5, 120), ct);
        Log.Info($"Latence {game.Exe} : {st.Summary()} ({csv})");
        return new LatencyReport(st.Summary(), st.IndependentFlip, csv, st);
    }
}
