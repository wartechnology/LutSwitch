using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Probe;

/// <summary>
/// Sonde rapide : <c>spotread</c> lancé une seule fois (mode interactif, touches lues sur l'entrée standard grâce à
/// <c>ARGYLL_NOT_INTERACTIVE</c>), puis une touche = une lecture. Évite la réinitialisation de la sonde et la mesure de
/// la fréquence de rafraîchissement à chaque lecture (≈ 7 s par lecture avec <c>spotread -O</c> sur l'i1 Display Pro).
/// </summary>
public sealed class SpotreadSessionProbe : IProbe, IDisposable
{
    static readonly Regex Prompt = new(@"any other key to take a reading\s*:\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Failure = new(@"^.*(failed|error|No instruments|Unable to).*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    readonly string? _exe;
    readonly ProbeOptions _o;
    Process? _p;
    TextReader? _out;
    TextWriter? _in;
    readonly StringBuilder _log = new();
    readonly char[] _buf = new char[4096];
    bool _ready;

    public string Name => "ArgyllCMS spotread (session)";
    public int Readings { get; private set; }
    /// <summary>Sortie complète de spotread depuis le lancement (diagnostic).</summary>
    public string Log => _log.ToString();

    public SpotreadSessionProbe(string argyllBin, ProbeOptions? options = null)
    {
        _exe = ArgyllTools.Exe(argyllBin, "spotread");
        _o = options ?? new ProbeOptions();
    }

    /// <summary>Pour les tests : flux simulant spotread.</summary>
    public SpotreadSessionProbe(TextReader output, TextWriter input, ProbeOptions? options = null)
    {
        _out = output;
        _in = input;
        _o = options ?? new ProbeOptions();
    }

    public static List<string> Args(ProbeOptions o) => new[] { "-e" }.Concat(o.CommonArgs()).ToList();

    async Task StartAsync(CancellationToken ct)
    {
        if (_out == null)
        {
            var psi = new ProcessStartInfo(_exe!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Latin1, StandardErrorEncoding = Encoding.Latin1,
            };
            psi.Environment["ARGYLL_NOT_INTERACTIVE"] = "1";
            foreach (var a in Args(_o)) psi.ArgumentList.Add(a);
            _p = Process.Start(psi) ?? throw new ProbeException(Loc.Pick("impossible de lancer spotread", "could not start spotread"));
        ChildJob.Attach(_p);
            _p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_log) _log.AppendLine(e.Data); };
            _p.BeginErrorReadLine();
            _out = _p.StandardOutput;
            _in = _p.StandardInput;
        }
        var text = await ReadUntilAsync(t => Prompt.IsMatch(t) || NoInstrument(t), _o.Timeout, ct);
        if (!Prompt.IsMatch(text))
            throw new ProbeException("spotread : " + (Failure.Match(text) is { Success: true } m ? m.Value.Trim() : Loc.Pick("sonde non prête", "probe not ready")));
        _ready = true;
    }

    static bool NoInstrument(string t) => t.Contains("No instruments", StringComparison.OrdinalIgnoreCase) || t.Contains("usage: spotread", StringComparison.OrdinalIgnoreCase);

    public async Task<Vec3> ReadAsync(CancellationToken ct)
    {
        if (!_ready) await StartAsync(ct);
        if (_p is { HasExited: true }) throw new ProbeException(Loc.Pick("spotread s'est arrêté", "spotread stopped"));
        await _in!.WriteAsync(' ');
        await _in.FlushAsync();
        // Attendre le résultat (ou un échec) puis l'invite suivante, pour ne jamais envoyer une touche en avance.
        var text = await ReadUntilAsync(t => Prompt.IsMatch(t) && (t.Contains("Result is XYZ") || Failure.IsMatch(t)), _o.Timeout, ct);
        var v = Spotread.Parse(text, out var err);
        if (v == null)
            throw new ProbeException("spotread : " + (Failure.Match(text) is { Success: true } m ? m.Value.Trim() : err));
        Readings++;
        return v.Value;
    }

    async Task<string> ReadUntilAsync(Func<string, bool> done, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var sb = new StringBuilder();
        try
        {
            while (true)
            {
                int n = await _out!.ReadAsync(_buf.AsMemory(), cts.Token);
                if (n == 0) { _ready = false; break; }
                sb.Append(_buf, 0, n);
                lock (_log) _log.Append(_buf, 0, n);
                if (done(sb.ToString())) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProbeException(Loc.Pick($"spotread : pas de réponse en {timeout.TotalSeconds:0} s", $"spotread: no answer within {timeout.TotalSeconds:0} s"));
        }
        return sb.ToString();
    }

    /// <summary>Ferme spotread pour libérer la sonde (dispread) ; la prochaine lecture le relance.</summary>
    public void Release()
    {
        if (_p == null) return;
        Dispose();
        _p = null; _out = null; _in = null; _ready = false;
    }

    public void Dispose()
    {
        try
        {
            if (_p is { HasExited: false })
            {
                _in?.Write('\u001b');   // Échap : quitter (les lettres déclenchent des lectures FWA)
                _in?.Flush();
                if (!_p.WaitForExit(3000)) _p.Kill(entireProcessTree: true);   // processus lancé par nous
            }
        }
        catch { }
        _p?.Dispose();
    }
}
