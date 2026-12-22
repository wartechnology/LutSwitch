using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LutSwitch.Core.Probe;

/// <summary>
/// Objet tâche Windows « tuer à la fermeture » : les outils lancés par LutSwitch (spotread, dispread, colprof…) y sont rattachés
/// et s'arrêtent avec lui, même s'il est quitté ou fermé brutalement pendant une mesure (sinon dispread continuait seul).
/// </summary>
public static class ChildJob
{
    const int JobObjectExtendedLimitInformation = 9;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimit { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimit { public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimit info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    static readonly Lazy<IntPtr> Job = new(() =>
    {
        var h = CreateJobObject(IntPtr.Zero, null);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE } };
        SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimit>());
        return h;   // jamais fermé : le système le ferme à la sortie du processus, ce qui arrête les enfants
    });

    /// <summary>Rattache un processus lancé par LutSwitch (sans effet si impossible).</summary>
    public static void Attach(Process p)
    {
        try { if (Job.Value != IntPtr.Zero) AssignProcessToJobObject(Job.Value, p.Handle); } catch { }
    }
}

/// <summary>Numérotation des écrans d'Argyll (option -d), qui n'est pas celle de Windows (ici 1 = DISPLAY2, 3 = DISPLAY1).</summary>
public static class ArgyllDisplays
{
    public sealed record Entry(int Number, string Name);

    /// <summary>Lit les lignes « n = 'DISPLAYk, at x, y, width w, height h' » de l'aide d'un outil Argyll.</summary>
    public static List<Entry> Parse(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text, @"^\s*(\d+)\s*=\s*'([^']*)'", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => new Entry(int.Parse(m.Groups[1].Value), m.Groups[2].Value)).ToList();

    /// <summary>Numéro Argyll de l'écran GDI (\\.\DISPLAYk), ou null.</summary>
    public static int? Find(IEnumerable<Entry> list, string gdiName)
    {
        var shortName = gdiName.Replace(@"\\.\", "").Trim();
        return list.FirstOrDefault(e => e.Name.StartsWith(shortName + ",", StringComparison.OrdinalIgnoreCase)
                                        || e.Name.Contains(@"\\.\" + shortName + " ", StringComparison.OrdinalIgnoreCase)
                                        || e.Name.Contains(@"\\.\" + shortName + ",", StringComparison.OrdinalIgnoreCase))?.Number;
    }

    /// <summary>Numéro Argyll de l'écran à mesurer (lit « dispwin -? »). Erreur plutôt que mesurer un autre écran.</summary>
    public static int Resolve(string bin, string gdiName)
    {
        var psi = new ProcessStartInfo(ArgyllTools.Exe(bin, "dispwin"), "-?")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Pick("dispwin introuvable", "dispwin not found"));
        ChildJob.Attach(p);
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } }
        var list = Parse(outTask.Result + "\n" + errTask.Result);
        return Find(list, gdiName)
            ?? throw new InvalidOperationException(Loc.Pick($"écran {gdiName} absent de la liste d'Argyll ({string.Join(" ; ", list.Select(e => $"{e.Number} = {e.Name}"))}) : mesure annulée", $"display {gdiName} missing from Argyll's list ({string.Join("; ", list.Select(e => $"{e.Number} = {e.Name}"))}): measurement cancelled"));
    }
}
