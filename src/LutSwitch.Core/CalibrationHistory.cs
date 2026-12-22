using LutSwitch.Core.Localization;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LutSwitch.Core;

/// <summary>Une calibration connue : base GPU (jeux) + LUT 3D (bureau), pour l'écran piloté (profil) ou un autre écran.</summary>
public sealed class CalibrationRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTime Date { get; set; } = DateTime.Now;
    /// <summary>null = écran piloté (rattachée à un profil) ; sinon nom de l'autre écran.</summary>
    public string? Screen { get; set; }
    /// <summary>Profil (écran piloté) auquel la calibration s'applique.</summary>
    public string? ProfileId { get; set; }
    /// <summary>« assistant », « fichiers » (sans sonde), « import », « existante » (trouvée au premier lancement).</summary>
    public string Source { get; set; } = "assistant";
    /// <summary>Nom libre donné par l'utilisateur.</summary>
    public string? Name { get; set; }
    public string? NvBase { get; set; }
    public string? Lut3D { get; set; }
    public string? ResidualLut { get; set; }
    public string? Report { get; set; }
    public double? GrayMean { get; set; }
    public double? GrayMax { get; set; }
    public double? ColorMean { get; set; }
    public double? ColorMax { get; set; }
}

/// <summary>
/// Historique des calibrations : rien n'est supprimé ni écrasé ; « Utiliser » rattache les fichiers d'une calibration
/// au profil ou à l'écran, la précédente reste dans la liste (retour arrière en un clic).
/// </summary>
public static class CalibrationHistory
{
    static bool Same(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return true;
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    static bool SameTarget(CalibrationRecord a, CalibrationRecord b) =>
        string.Equals(a.Screen, b.Screen, StringComparison.OrdinalIgnoreCase)
        && (a.Screen != null || string.Equals(a.ProfileId, b.ProfileId, StringComparison.OrdinalIgnoreCase));

    static bool SameFiles(CalibrationRecord a, CalibrationRecord b) => Same(a.NvBase, b.NvBase) && Same(a.Lut3D, b.Lut3D);

    /// <summary>Ajoute (ou met à jour si les mêmes fichiers existent déjà pour cette cible). Renvoie l'entrée gardée.</summary>
    public static CalibrationRecord Add(Settings s, CalibrationRecord r)
    {
        var old = s.Calibrations.FirstOrDefault(x => SameTarget(x, r) && SameFiles(x, r));
        if (old == null) { s.Calibrations.Insert(0, r); return r; }
        if (r.GrayMean != null) { old.GrayMean = r.GrayMean; old.GrayMax = r.GrayMax; old.ColorMean = r.ColorMean; old.ColorMax = r.ColorMax; }
        old.Report ??= r.Report;
        if (old.Source == "existante" && r.Source != "existante") { old.Source = r.Source; old.Date = r.Date; }
        old.ResidualLut ??= r.ResidualLut;
        return old;
    }

    /// <summary>Note ce qui est en service pour ce profil (avant de le remplacer), pour pouvoir y revenir.</summary>
    public static void Keep(Settings s, ProfileDef p, string source = "existante")
    {
        if (p.IsHdr || (string.IsNullOrWhiteSpace(p.NvBase) && string.IsNullOrWhiteSpace(p.Lut3D))) return;
        Add(s, new CalibrationRecord
        {
            Date = Date(p.NvBase ?? p.Lut3D, s), ProfileId = p.Id, Source = source,
            NvBase = Abs(s, p.NvBase), Lut3D = Abs(s, p.Lut3D), ResidualLut = Abs(s, p.ResidualLut),
        });
    }

    public static void Keep(Settings s, ScreenLut e, string source = "existante")
    {
        if (string.IsNullOrWhiteSpace(e.NvBase) && string.IsNullOrWhiteSpace(e.SdrLut)) return;
        Add(s, new CalibrationRecord
        {
            Date = Date(e.NvBase ?? e.SdrLut, s), Screen = e.Display, Source = source,
            NvBase = Abs(s, e.NvBase), Lut3D = Abs(s, e.SdrLut),
        });
    }

    static string? Abs(Settings s, string? f) => string.IsNullOrWhiteSpace(f) ? null : Path.IsPathRooted(f) ? f : s.InputPath(f);

    static DateTime Date(string? f, Settings s)
    {
        try { var p = Abs(s, f); if (p != null && File.Exists(p)) return File.GetLastWriteTime(p); } catch { }
        return DateTime.Now;
    }

    /// <summary>Calibration en service pour sa cible ?</summary>
    public static bool IsActive(Settings s, CalibrationRecord r)
    {
        if (r.Screen == null)
        {
            var p = s.Profiles.FirstOrDefault(x => x.Id == r.ProfileId);
            return p != null && Same(Abs(s, p.NvBase), r.NvBase) && Same(Abs(s, p.Lut3D), r.Lut3D);
        }
        var e = s.DwmEngine.Screens.FirstOrDefault(x => x.Display.Equals(r.Screen, StringComparison.OrdinalIgnoreCase));
        return e != null && Same(Abs(s, e.NvBase), r.NvBase) && Same(Abs(s, e.SdrLut), r.Lut3D);
    }

    /// <summary>
    /// Une calibration de l'écran piloté vient d'être mise en service : si aucun profil n'était choisi (installation neuve),
    /// ce profil devient actif, et le mode « Aucune correction » passe à Hybride (LUT présente) ou Latence minimale (base seule).
    /// Un profil ou un mode déjà choisis ne sont jamais changés.
    /// </summary>
    /// <param name="select">Vrai quand l'utilisateur a demandé cette calibration (Appliquer, Utiliser) : son profil devient actif.</param>
    public static void Activate(Settings s, ProfileDef p, bool select = false)
    {
        if (p.IsHdr) return;
        var cur = s.Profiles.FirstOrDefault(x => x.Id == s.ActiveProfile);
        if (cur == null || select && !cur.IsHdr) { s.ActiveProfile = p.Id; s.LastSdrProfile = p.Id; }
        else if (cur.Id != p.Id) return;
        if (string.Equals(s.Mode, "none", StringComparison.OrdinalIgnoreCase) && (p.NvBase != null || p.Lut3D != null))
            s.Mode = p.Lut3D != null && p.NvBase != null ? "hybrid" : p.NvBase != null ? "latency" : "dwm";
    }

    /// <summary>Met cette calibration en service ; celle d'avant est gardée dans la liste.</summary>
    public static void Use(Settings s, CalibrationRecord r)
    {
        if (r.Screen == null)
        {
            var p = s.Profiles.FirstOrDefault(x => x.Id == r.ProfileId) ?? throw new InvalidOperationException(Loc.Pick("profil introuvable : ", "profile not found: ") + r.ProfileId);
            Keep(s, p);
            p.NvBase = r.NvBase;
            p.Lut3D = r.Lut3D;
            p.ResidualLut = r.ResidualLut;          // null = recalculé depuis la base et la LUT
            Activate(s, p, select: true);
            return;
        }
        var e = s.DwmEngine.Screens.FirstOrDefault(x => x.Display.Equals(r.Screen, StringComparison.OrdinalIgnoreCase));
        if (e == null) { e = new ScreenLut { Display = r.Screen }; s.DwmEngine.Screens.Add(e); }
        else Keep(s, e);
        if (r.NvBase != null) e.NvBase = r.NvBase;
        e.SdrLut = r.Lut3D;
    }

    /// <summary>
    /// Premier lancement de l'historique : ce qui est en service + dossiers calibration-* de l'assistant.
    /// <paramref name="pilotedScreen"/> = nom de l'écran piloté (les dossiers marqués avec ce nom vont au profil).
    /// </summary>
    public static void Seed(Settings s, string? pilotedScreen)
    {
        if (s.CalibrationsSeeded) return;
        s.CalibrationsSeeded = true;
        foreach (var p in s.Profiles) Keep(s, p);
        foreach (var e in s.DwmEngine.Screens) Keep(s, e);
        var root = s.OutputPath;
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.EnumerateDirectories(root, "calibration-*", SearchOption.AllDirectories))
        {
            try { if (FromFolder(s, dir, pilotedScreen) is { } r) Add(s, r); } catch { }
        }
        s.Calibrations.Sort((a, b) => b.Date.CompareTo(a.Date));
    }

    /// <summary>Calibration lue dans un dossier de l'assistant (base.nvbase + lut_*.cube + verification.md).</summary>
    public static CalibrationRecord? FromFolder(Settings s, string dir, string? pilotedScreen)
    {
        var b = Path.Combine(dir, "base.nvbase");
        var lut = Directory.EnumerateFiles(dir, "lut_*.cube").FirstOrDefault();
        if (!File.Exists(b) && lut == null) return null;
        string? screen = null;
        var marker = Path.Combine(dir, "ecran.screen");
        if (File.Exists(marker))
        {
            var name = File.ReadAllText(marker).Split('|').Last().Trim();
            if (name.Length > 0 && (pilotedScreen == null || !name.Contains(pilotedScreen, StringComparison.OrdinalIgnoreCase)
                                    && !pilotedScreen.Contains(name, StringComparison.OrdinalIgnoreCase))) screen = name;
        }
        var res = Path.Combine(dir, "residuel.cube");
        var r = new CalibrationRecord
        {
            Date = File.GetLastWriteTime(File.Exists(b) ? b : lut!), Screen = screen, Source = "assistant",
            NvBase = File.Exists(b) ? b : null, Lut3D = lut, ResidualLut = File.Exists(res) ? res : null,
            ProfileId = screen == null ? ProfileFor(s, lut) : null,
        };
        var ver = Path.Combine(dir, "verification.md");
        if (File.Exists(ver)) { r.Report = ver; ReadScores(r, File.ReadAllText(ver)); }
        return r;
    }

    /// <summary>Profil d'après le nom de la LUT (lut_Rec709_g2,4.cube) ; sinon le premier profil SDR.</summary>
    static string? ProfileFor(Settings s, string? lut)
    {
        var sdr = s.Profiles.Where(p => !p.IsHdr).ToList();
        if (lut != null)
        {
            var n = Path.GetFileNameWithoutExtension(lut).ToLowerInvariant();
            var m = Regex.Match(n, @"g(\d)[,.](\d)");
            double? g = m.Success ? double.Parse($"{m.Groups[1].Value}.{m.Groups[2].Value}", CultureInfo.InvariantCulture) : null;
            bool p3 = n.Contains("p3") || n.Contains("natif") || n.Contains("native");
            var hit = sdr.FirstOrDefault(p => (g == null || Math.Abs(p.Gamma - g.Value) < 0.01) && (p3 ? p.Primaries != "rec709" : p.Primaries == "rec709"));
            if (hit != null) return hit.Id;
        }
        return sdr.FirstOrDefault()?.Id;
    }

    /// <summary>ΔE00 moyen / max des gris et des primaires/secondaires lus dans un rapport de vérification.</summary>
    public static void ReadScores(CalibrationRecord r, string md)
    {
        static (double, double)? Row(string md, string head)
        {
            var m = Regex.Match(md, @"\|\s*" + head + @"[^|]*\|\s*([\d,\.]+)\s*/\s*([\d,\.]+)\s*\|");
            if (!m.Success) return null;
            double P(string x) => double.Parse(x.Replace(',', '.'), CultureInfo.InvariantCulture);
            return (P(m.Groups[1].Value), P(m.Groups[2].Value));
        }
        if (Row(md, "(?:Gris|Greys)") is { } g) { r.GrayMean = g.Item1; r.GrayMax = g.Item2; }
        if (Row(md, @"Prim") is { } c) { r.ColorMean = c.Item1; r.ColorMax = c.Item2; }
    }
}
