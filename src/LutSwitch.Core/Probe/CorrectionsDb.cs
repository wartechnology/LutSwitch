using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LutSwitch.Core.Probe;

/// <summary>Une correction de sonde de la base en ligne de DisplayCAL (fichier CCSS/CCMX complet dans <see cref="Cgats"/>).</summary>
public sealed record CorrectionEntry(string Hash, string Type, string Description, string Display, string Manufacturer, string Technology,
    string Instrument, string Reference, string Created, string Cgats)
{
    public string Label => $"{Display} — {Technology} — {Type.ToUpperInvariant()} ({Reference}, {Created[..Math.Min(10, Created.Length)]})";
}

/// <summary>
/// Base en ligne des corrections de sonde (colorimetercorrections.displaycal.net, API documentée : ?get=1 … &amp;json=1).
/// Lecture seule : rien n'est envoyé hormis la requête (fabricant PnP, nom d'écran, modèle de sonde). L'import écrit le fichier
/// dans %APPDATA%\ArgyllCMS, dossier standard d'ArgyllCMS, sans écraser un fichier existant.
/// </summary>
public static class CorrectionsDb
{
    public const string Site = "https://colorimetercorrections.displaycal.net/";

    /// <summary>« \\?\DISPLAY#GSM5BD1#… » → « GSM » (identifiant PnP du fabricant, comme dans l'EDID).</summary>
    public static string? ManufacturerId(string devicePath)
    {
        var m = Regex.Match(devicePath ?? "", @"DISPLAY#([A-Z@]{3})[0-9A-F]{4}#", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>« X-Rite i1 DisplayPro, ColorMunki Display » → « i1 DisplayPro, ColorMunki Display » (préfixe fabricant omis, accepté par la base).</summary>
    public static string InstrumentQuery(string instrument) =>
        Regex.Replace(instrument.Trim(), @"^(X-Rite|Xrite|GretagMacbeth|Datacolor|Gretag Macbeth)\s+", "", RegexOptions.IgnoreCase);

    public static string Url(string? manufacturerId, string? display, string? instrument)
    {
        var q = new List<string> { "get=1", "type=*" };
        if (!string.IsNullOrEmpty(manufacturerId)) q.Add("manufacturer_id=" + Uri.EscapeDataString(manufacturerId));
        q.Add("display=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(display) ? "*" : display));
        if (!string.IsNullOrWhiteSpace(instrument)) q.Add("instrument=" + Uri.EscapeDataString(InstrumentQuery(instrument)));
        q.Add("json=1");
        return Site + "?" + string.Join("&", q);
    }

    public static List<CorrectionEntry> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<CorrectionEntry>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            string S(string k) => e.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
            var cg = S("cgats");
            if (cg.Length == 0) continue;
            list.Add(new(S("hash"), S("type"), S("description"), S("display"), S("manufacturer"), S("technology"), S("instrument"), S("reference"), S("created"), cg));
        }
        return list;
    }

    /// <summary>
    /// Corrections utilisables par la sonde : CCSS (spectrales, valables pour les sondes qui les acceptent, dont i1 Display Pro)
    /// et CCMX faites avec ce modèle de sonde. Les plus récentes d'abord, CCSS en tête.
    /// </summary>
    public static List<CorrectionEntry> Usable(IEnumerable<CorrectionEntry> all, string? instrument)
    {
        var ins = instrument == null ? null : InstrumentQuery(instrument);
        return all.Where(e => e.Type.Equals("ccss", StringComparison.OrdinalIgnoreCase)
                              || ins == null || e.Instrument.Contains(ins, StringComparison.OrdinalIgnoreCase) || ins.Contains(e.Instrument, StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Hash).Select(g => g.First())
            .OrderBy(e => e.Type.Equals("ccss", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenByDescending(e => e.Created)
            .ToList();
    }

    /// <summary>Requête : d'abord l'écran exact, puis tout le fabricant si rien n'est trouvé.</summary>
    public static async Task<(List<CorrectionEntry> Entries, bool ExactDisplay)> SearchAsync(string? manufacturerId, string? display, string? instrument, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LutSwitch", "2"));
        async Task<List<CorrectionEntry>> Q(string? disp)
        {
            var r = await http.GetAsync(Url(manufacturerId, disp, instrument), ct);
            if ((int)r.StatusCode == 400 || r.StatusCode == System.Net.HttpStatusCode.NotFound) return new();
            r.EnsureSuccessStatusCode();
            return Usable(Parse(await r.Content.ReadAsStringAsync(ct)), instrument);
        }
        if (!string.IsNullOrWhiteSpace(display))
        {
            var exact = await Q(display);
            if (exact.Count > 0) return (exact, true);
        }
        return (await Q(null), false);
    }

    /// <summary>
    /// Dossier utilisateur standard des corrections ArgyllCMS (%APPDATA%\color, celui d'oeminst) : c'est là que HCFR
    /// et les autres logiciels basés sur Argyll cherchent les .ccss / .ccmx installés.
    /// </summary>
    public static string ArgyllDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "color");

    /// <summary>Écrit la correction (nom lisible, jamais d'écrasement : suffixe si le nom existe avec un autre contenu). Renvoie le chemin.</summary>
    public static string Import(CorrectionEntry e, string? dir = null)
    {
        dir ??= ArgyllDir;
        Directory.CreateDirectory(dir);
        var ext = e.Type.Equals("ccmx", StringComparison.OrdinalIgnoreCase) ? ".ccmx" : ".ccss";
        var name = string.Concat((e.Description.Length > 0 ? e.Description : e.Display).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        if (name.Length > 120) name = name[..120];
        var path = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(path) && File.ReadAllText(path) != e.Cgats; i++) path = Path.Combine(dir, $"{name} ({i}){ext}");
        if (!File.Exists(path)) File.WriteAllText(path, e.Cgats);
        return path;
    }

    /// <summary>
    /// Sonde branchée, d'après la liste des ports de « spotread -? » (ArgyllCMS) : « 1 = 'usb:… (X-Rite i1 DisplayPro, ColorMunki Display)' ».
    /// Null si aucune sonde ou ArgyllCMS absent.
    /// </summary>
    public static async Task<string?> DetectInstrumentAsync(string argyllBin, CancellationToken ct = default)
    {
        var exe = Path.Combine(argyllBin, "spotread.exe");
        if (!File.Exists(exe)) return null;
        var psi = new ProcessStartInfo(exe, "-?") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { p.Kill(); } catch { } return null; }
        return ParseInstrument(await outTask + "\n" + await errTask);
    }

    public static string? ParseInstrument(string usage)
    {
        var m = Regex.Match(usage, @"^\s*\d+\s*=\s*'[^']*\(([^)]+)\)'", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }
}
