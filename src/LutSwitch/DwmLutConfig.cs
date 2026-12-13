using System.Xml.Linq;

namespace LutSwitch;

/// <summary>Lecture seule du config.xml de DwmLutGUI (à côté de l'exe) : LUT SDR/HDR déclarées par écran.</summary>
sealed record DwmLutMonitor(string Path, string Name, string? SdrLut, string? HdrLut);

static class DwmLutConfig
{
    public static List<DwmLutMonitor> Read(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return new();   // DwmLutGUI non configuré (installation neuve) : rien à lire, pas d'avertissement
        try
        {
            var file = Path.Combine(Path.GetDirectoryName(exePath)!, "config.xml");
            if (!File.Exists(file)) return new();
            return XDocument.Load(file).Root!.Elements("monitor").Select(m => new DwmLutMonitor(
                (string?)m.Attribute("path") ?? "", (string?)m.Attribute("name") ?? "",
                Empty((string?)m.Attribute("sdr_lut")), Empty((string?)m.Attribute("hdr_lut")))).ToList();
        }
        catch (Exception ex) { Log.Warn($"Lecture config DwmLutGUI : {ex.Message}"); return new(); }
    }

    public static DwmLutMonitor? For(string exePath, string devicePath) =>
        Read(exePath).FirstOrDefault(m => m.Path.Equals(devicePath, StringComparison.OrdinalIgnoreCase));

    static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
