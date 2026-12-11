using LutSwitch.Core.Dwm;
using LutSwitch.Core.Localization;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;

namespace LutSwitch.Core;

public enum HealthLevel { Ok, Warn, Bad }

/// <summary>Une ligne du bilan : niveau, texte, action proposée (« reapply », « calibrations », « refine », « wizard », « restore »).</summary>
public sealed record HealthItem(HealthLevel Level, string Text, string? Action = null);

/// <summary>État réel relu (pas ce que LutSwitch croit avoir appliqué). Rempli par le tray, évalué ici (testable sans matériel).</summary>
public sealed record HealthInput
{
    public bool DisplayFound { get; init; } = true;
    public string Display { get; init; } = "";
    public bool Hdr { get; init; }
    public bool Busy { get; init; }
    /// <summary>Le mode actuel veut une base GPU sur l'écran piloté.</summary>
    public bool ExpectBase { get; init; }
    /// <summary>Relecture du pipeline NVIDIA comparée à la base attendue (null si pas de base attendue).</summary>
    public BaseCheck? BaseReadback { get; init; }
    /// <summary>Pipeline NVIDIA actif alors qu'aucune base n'est attendue.</summary>
    public bool UnexpectedBase { get; init; }
    /// <summary>LUT DWM préparées par LutSwitch (fichiers en place) et composition forcée demandée.</summary>
    public int ExpectedDwmLuts { get; init; }
    public bool ExpectedForceComposition { get; init; }
    /// <summary>Réponse du moteur DWM (null = pas chargé ou ne répond pas).</summary>
    public DwmStatus? Dwm { get; init; }
    public string? Driver { get; init; }
    public string? LastDriver { get; init; }
    public string? Windows { get; init; }
    public string? LastWindows { get; init; }
    public IReadOnlyList<string> MissingFiles { get; init; } = Array.Empty<string>();
    /// <summary>Autres écrans NVIDIA en Base GPU / Hybride : relecture de leur base.</summary>
    public IReadOnlyList<(string Screen, BaseCheck? Check)> ScreenBases { get; init; } = Array.Empty<(string, BaseCheck?)>();
    public DateTime? CalibrationDate { get; init; }
    public bool ArgyllFound { get; init; } = true;
    public int MaxCalibrationAgeDays { get; init; } = 30;
    public DateTime Now { get; init; } = DateTime.Now;
}

public static class Health
{
    public static List<HealthItem> Evaluate(HealthInput i)
    {
        var r = new List<HealthItem>();
        if (!i.DisplayFound) { r.Add(new(HealthLevel.Bad, Loc.F("health.nodisplay", i.Display), "autodisplay")); return r; }
        if (i.Busy) { r.Add(new(HealthLevel.Ok, Loc.T("health.busy"))); return r; }

        bool updated = i.LastDriver != null && i.Driver != null && i.LastDriver != i.Driver;
        bool winUpdated = i.LastWindows != null && i.Windows != null && i.LastWindows != i.Windows;

        // correction GPU relue
        if (i.Hdr) r.Add(new(HealthLevel.Ok, Loc.T("health.hdr")));
        else if (i.ExpectBase)
        {
            if (i.BaseReadback is { Ok: true } b) r.Add(new(HealthLevel.Ok, Loc.F("health.base.ok", b.MaxMatrixError)));
            else r.Add(new(HealthLevel.Bad, Loc.F("health.base.bad", i.BaseReadback?.Detail ?? "?") + (updated ? " " + Loc.T("health.base.driver") : ""), "reapply"));
        }
        else if (i.UnexpectedBase) r.Add(new(HealthLevel.Bad, Loc.T("health.base.unexpected"), "reapply"));
        else r.Add(new(HealthLevel.Ok, Loc.T("health.base.none")));

        foreach (var (screen, chk) in i.ScreenBases)
            r.Add(chk is { Ok: true } ? new(HealthLevel.Ok, Loc.F("health.screen.ok", screen)) : new(HealthLevel.Bad, Loc.F("health.screen.bad", screen, chk?.Detail ?? "?"), "reapply"));

        // moteur DWM
        if (i.ExpectedDwmLuts > 0 || i.ExpectedForceComposition)
        {
            if (i.Dwm == null) r.Add(new(HealthLevel.Bad, Loc.F("health.dwm.down", i.ExpectedDwmLuts), "reapply"));
            else if (i.Dwm.LutCount != i.ExpectedDwmLuts || i.Dwm.ForceComposition != i.ExpectedForceComposition)
                r.Add(new(HealthLevel.Warn, Loc.F("health.dwm.diff", i.Dwm.LutCount, i.ExpectedDwmLuts), "reapply"));
            else r.Add(new(HealthLevel.Ok, Loc.F("health.dwm.ok", i.Dwm.LutCount, i.Dwm.Version)));
        }
        else if (i.Dwm is { LutCount: > 0 } d) r.Add(new(HealthLevel.Warn, Loc.F("health.dwm.extra", d.LutCount), "reapply"));

        // mises à jour
        if (updated) r.Add(new(HealthLevel.Ok, Loc.F("health.driver.updated", i.LastDriver!, i.Driver!)));
        if (winUpdated) r.Add(new(HealthLevel.Ok, Loc.F("health.windows.updated", i.LastWindows!, i.Windows!)));

        // fichiers et calibration
        foreach (var f in i.MissingFiles.Take(3)) r.Add(new(HealthLevel.Bad, Loc.F("health.missing", Path.GetFileName(f)), "calibrations"));
        if (i.CalibrationDate is { } c && (i.Now - c).TotalDays > i.MaxCalibrationAgeDays)
            r.Add(new(HealthLevel.Warn, Loc.F("health.old", (int)(i.Now - c).TotalDays), "refine"));
        if (!i.ArgyllFound) r.Add(new(HealthLevel.Warn, Loc.T("health.argyll")));
        return r;
    }

    public static HealthLevel Worst(IEnumerable<HealthItem> items) => items.Select(x => x.Level).DefaultIfEmpty(HealthLevel.Ok).Max();

    /// <summary>Version du pilote NVIDIA (« 621.47 ») d'après nvapi64.dll ; null hors NVIDIA.</summary>
    public static string? NvidiaDriver()
    {
        try
        {
            var dll = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
            if (!File.Exists(dll)) return null;
            var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
            var digits = $"{v.FileBuildPart}{v.FilePrivatePart:D4}";            // 32.0.16.2147 → « 162147 »
            if (digits.Length < 5) return v.FileVersion;
            var last = digits[^5..];
            return $"{last[..3]}.{last[3..]}";
        }
        catch { return null; }
    }

    /// <summary>Build Windows complet (« 26300.1234 »), lu sans rien modifier.</summary>
    public static string WindowsBuild()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var build = k?.GetValue("CurrentBuildNumber") as string ?? Environment.OSVersion.Version.Build.ToString();
            var ubr = k?.GetValue("UBR");
            return ubr != null ? $"{build}.{ubr}" : build;
        }
        catch { return Environment.OSVersion.Version.Build.ToString(); }
    }
}
