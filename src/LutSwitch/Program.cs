using LutSwitch.Core;

namespace LutSwitch;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\LutSwitch_SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("LutSwitch est déjà lancé (icône dans la barre des tâches).", "LutSwitch",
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
            MessageBox.Show($"Impossible de lire lutswitch.json :\n{ex.Message}", "LutSwitch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Core.Localization.Loc.Set(cfg.Language);
        Log.Info("=== LutSwitch démarré ===");
        Application.Run(new TrayApp(cfg));
        Log.Info("=== LutSwitch arrêté ===");
    }
}
