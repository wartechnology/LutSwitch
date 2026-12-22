using LutSwitch.Core.Localization;
using LutSwitch.Core;

namespace LutSwitch;

static class Program
{
    [STAThread]
    static void Main()
    {
        Loc.Set("auto");   // avant la lecture de la configuration : langue de Windows
        using var mutex = new Mutex(true, @"Local\LutSwitch_SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show(Loc.Pick("LutSwitch est déjà lancé (icône dans la barre des tâches).", "LutSwitch is already running (icon in the taskbar)."), "LutSwitch",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => Log.Error($"Exception UI : {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error($"Exception fatale : {e.ExceptionObject}");

        Settings cfg;
        try { cfg = Settings.LoadOrCreate(); }
        catch (Exception ex)
        {
            MessageBox.Show(Loc.Pick($"Impossible de lire lutswitch.json :\n{ex.Message}", $"Could not read lutswitch.json:\n{ex.Message}"), "LutSwitch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Loc.Set(cfg.Language);
        Loc.ApplyCulture();
        Log.Info("=== LutSwitch démarré ===");
        Application.Run(new TrayApp(cfg));
        Log.Info("=== LutSwitch arrêté ===");
    }
}
