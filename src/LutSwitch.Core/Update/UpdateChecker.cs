using LutSwitch.Core.Localization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LutSwitch.Core.Update;

public sealed record UpdateInfo(Version Current, Version? Latest, string? Url, string? Name)
{
    public bool IsNewer => Latest != null && Latest > Current;
}

/// <summary>
/// Vérification des mises à jour, uniquement sur demande : dernière release GitHub du dépôt configuré (updateRepo « owner/name »).
/// Rien n'est téléchargé ni installé : on affiche la version et le lien de la page de release.
/// </summary>
public static class UpdateChecker
{
    /// <summary>« v2.1.0 », « 2.1 », « LutSwitch-2.1.0 » → 2.1.0 ; null si illisible.</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(tag, @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
    }

    public static Version CurrentVersion()
    {
        var v = (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(UpdateChecker).Assembly).GetName().Version ?? new Version(0, 0, 0);
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    /// <summary>Analyse la réponse JSON de /releases/latest.</summary>
    public static UpdateInfo Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string? S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new UpdateInfo(current, ParseTag(S("tag_name")), S("html_url"), S("name") ?? S("tag_name"));
    }

    public static async Task<UpdateInfo> CheckAsync(string repo, Version current, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(repo, @"^[\w.-]+/[\w.-]+$")) throw new ArgumentException(Loc.Pick($"dépôt invalide : {repo} (attendu : propriétaire/nom)", $"invalid repository: {repo} (expected: owner/name)"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LutSwitch", current.ToString()));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var resp = await http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return new UpdateInfo(current, null, null, null);
        resp.EnsureSuccessStatusCode();
        return Parse(await resp.Content.ReadAsStringAsync(ct), current);
    }
}
