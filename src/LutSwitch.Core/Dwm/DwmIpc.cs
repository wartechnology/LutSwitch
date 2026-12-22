using LutSwitch.Core.Localization;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace LutSwitch.Core.Dwm;

/// <summary>État renvoyé par la DLL dans DWM (commande STATUS).</summary>
public sealed record DwmStatus(string Version, bool ForceComposition, int LutCount, int OverlayTestMode, int FlipHooks = -1, int Generation = -1)
{

    public override string ToString() =>
        $"lutswitch_dwm {Version} : {LutCount} LUT, composition {(ForceComposition ? Loc.Pick("FORCÉE", "FORCED") : Loc.Pick("native (flips autorisés)", "native (flips allowed)"))}, OverlayTestMode={OverlayTestMode}"
        // 0/4 sur Windows 26H2 (dwmcore 26100.9278) : le hook COverlayContext suffit, jeu mesuré en Composed: Flip.
        + (FlipHooks >= 0 ? $", hooks de flip annexes={FlipHooks}/4" : "");
}

/// <summary>
/// Client du pipe nommé <c>\\.\pipe\LutSwitchDwm</c> ouvert par <c>lutswitch_dwm.dll</c> dans DWM.
/// Protocole : une ligne ASCII par connexion, une réponse « OK … » ou « ERR … ». Accès admin/SYSTEM uniquement.
/// </summary>
public static class DwmIpc
{
    public const string PipeName = "LutSwitchDwm";

    public static string Ping() => "PING";
    public static string Status() => "STATUS";
    public static string Composition(bool force) => force ? "COMPOSITION 1" : "COMPOSITION 0";

    /// <summary>Envoie une commande ; null si la DLL ne répond pas (non injectée, ancienne version…).</summary>
    public static string? Send(string command, int timeoutMs = 1500)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            c.Connect(timeoutMs);
            c.ReadMode = PipeTransmissionMode.Message;
            var req = Encoding.ASCII.GetBytes(command);
            c.Write(req, 0, req.Length);
            c.Flush();
            var buf = new byte[512];
            var task = c.ReadAsync(buf, 0, buf.Length);
            if (!task.Wait(timeoutMs)) return null;
            return Encoding.ASCII.GetString(buf, 0, task.Result).Trim();
        }
        catch (Exception) { return null; }
    }

    public static bool IsOk(string? reply) => reply != null && reply.StartsWith("OK", StringComparison.Ordinal);

    /// <summary>« OK version=2.0.0 composition=1 luts=2 overlay=5 » → <see cref="DwmStatus"/>.</summary>
    public static DwmStatus? ParseStatus(string? reply)
    {
        if (!IsOk(reply)) return null;
        var kv = reply![2..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
        if (!kv.TryGetValue("composition", out var comp)) return null;
        int I(string k) => kv.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1;
        return new DwmStatus(kv.GetValueOrDefault("version", "?"), comp == "1", I("luts"), I("overlay"), I("flips"), I("gen"));
    }

    public static DwmStatus? QueryStatus(int timeoutMs = 1500) => ParseStatus(Send(Status(), timeoutMs));

    /// <summary>« OK reload=3 applied=1 » → (3, vrai) ; null si refusé (ancienne DLL, moteur dormant, LUT illisibles).</summary>
    public static (int Count, bool Applied)? ParseReload(string? reply)
    {
        if (!IsOk(reply)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(reply!, @"reload=(\d+)\s+applied=([01])");
        return m.Success ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value == "1") : null;
    }

    /// <summary>Recharge à chaud les LUT du dossier de dépôt (moteur 2.2+), sans retrait ni ré-injection.</summary>
    public static (int Count, bool Applied)? Reload(int timeoutMs = 3000) => ParseReload(Send("RELOAD", timeoutMs));

    /// <summary>Change la composition à chaud ; vrai si la DLL a confirmé.</summary>
    public static bool SetComposition(bool force, int timeoutMs = 1500) =>
        Send(Composition(force), timeoutMs) is { } r && r == (force ? "OK composition=1" : "OK composition=0");
}
