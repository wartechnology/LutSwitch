using System.Diagnostics;
using System.Security;
using System.Text;

namespace LutSwitch;

/// <summary>
/// Démarrage avec Windows via une tâche planifiée élevée (pas de prompt UAC), comme DwmLutGUI_Autostart.
/// Entièrement annulable : la case du menu supprime la tâche.
/// </summary>
static class Autostart
{
    const string TaskName = "LutSwitch_Autostart";

    public static bool IsEnabled() => RunSchtasks($"/query /tn \"{TaskName}\"") == 0;

    public static bool Enable()
    {
        var exe = Environment.ProcessPath!;
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        string X(string s) => SecurityElement.Escape(s)!;
        // ExecutionTimeLimit PT0S : sinon Windows tue la tâche au bout de 72 h.
        // Délai 20 s : après DwmLutGUI_Autostart (15 s).
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>LutSwitch - mode jeu DwmLut</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><UserId>{X(user)}</UserId><Delay>PT20S</Delay></LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author"><UserId>{X(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{X(exe)}</Command><WorkingDirectory>{X(Path.GetDirectoryName(exe)!)}</WorkingDirectory></Exec>
              </Actions>
            </Task>
            """;
        var tmp = Path.Combine(Path.GetTempPath(), "lutswitch_task.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try { return RunSchtasks($"/create /tn \"{TaskName}\" /xml \"{tmp}\" /f") == 0; }
        finally { File.Delete(tmp); }
    }

    public static bool Disable() => RunSchtasks($"/delete /tn \"{TaskName}\" /f") == 0;

    static int RunSchtasks(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !args.StartsWith("/query")) Log.Warn($"schtasks {args} → {p.ExitCode} {err.Trim()}");
        return p.ExitCode;
    }
}
