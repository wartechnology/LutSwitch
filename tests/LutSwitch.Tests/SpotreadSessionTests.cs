using System.Text;
using System.Threading.Channels;
using LutSwitch.Core.Probe;
using Xunit;

namespace LutSwitch.Tests;

/// <summary>Sonde « session » : spotread lancé une fois, une touche par lecture (faux spotread en mémoire).</summary>
public class SpotreadSessionTests
{
    const string PromptText = "Place instrument on spot to be measured,\nand hit [A-Z] to read white and setup FWA compensation (keyed to letter)\n" +
                              "[a-z] to read and make FWA compensated reading from keyed reference\nHit ESC or Q to exit, any other key to take a reading: ";

    /// <summary>Imite spotread : invite au démarrage, puis pour chaque touche la réponse suivante + nouvelle invite (envoyées en morceaux).</summary>
    sealed class FakeSpotread : TextReader
    {
        readonly Channel<string> _ch = Channel.CreateUnbounded<string>();
        readonly Queue<string> _answers;
        public readonly List<char> Keys = new();
        string _cur = "";
        public FakeSpotread(params string[] answers)
        {
            _answers = new Queue<string>(answers);
            _ch.Writer.TryWrite("Please read an 80% white patch first\n");
            _ch.Writer.TryWrite(PromptText);
            Input = new KeyWriter(this);
        }
        public TextWriter Input { get; }
        void Key(char c)
        {
            Keys.Add(c);
            if (c == '\u001b') { _ch.Writer.TryComplete(); return; }
            var a = _answers.Count > 0 ? _answers.Dequeue() : "";
            int h = a.Length / 2;
            _ch.Writer.TryWrite("\n" + a[..h]);
            _ch.Writer.TryWrite(a[h..] + "\n\n" + PromptText);
        }
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken ct = default)
        {
            if (_cur.Length == 0)
            {
                if (!await _ch.Reader.WaitToReadAsync(ct)) return 0;
                _ch.Reader.TryRead(out var s);
                _cur = s ?? "";
            }
            int n = Math.Min(buffer.Length, _cur.Length);
            _cur.AsSpan(0, n).CopyTo(buffer.Span);
            _cur = _cur[n..];
            return n;
        }
        sealed class KeyWriter : TextWriter
        {
            readonly FakeSpotread _f;
            public KeyWriter(FakeSpotread f) => _f = f;
            public override Encoding Encoding => Encoding.Latin1;
            public override void Write(char value) => _f.Key(value);
        }
    }

    [Fact]
    public async Task Une_touche_par_lecture_et_resultat_lu()
    {
        var f = new FakeSpotread(" Result is XYZ: 380.000000 400.000000 435.000000, D50 Lab: 100 0 0",
                                 " Result is XYZ: 0.800000 0.840000 0.990000, D50 Lab: 7 0 0");
        using var p = new SpotreadSessionProbe(f, f.Input);
        var a = await p.ReadAsync(default);
        var b = await p.ReadAsync(default);
        Assert.Equal(400, a.Y, 6);
        Assert.Equal(0.84, b.Y, 6);
        Assert.Equal(new[] { ' ', ' ' }, f.Keys);       // aucune touche envoyée avant l'invite
        Assert.Equal(2, p.Readings);
    }

    [Fact]
    public async Task Echec_de_lecture_signale_puis_session_reutilisable()
    {
        var f = new FakeSpotread(" Spot read failed due to the sensor being in the wrong position",
                                 " Result is XYZ: 1 2 3, D50 Lab: 0 0 0");
        using var p = new SpotreadSessionProbe(f, f.Input);
        var ex = await Assert.ThrowsAsync<ProbeException>(() => p.ReadAsync(default));
        Assert.Contains("failed", ex.Message);
        Assert.Equal(2, (await p.ReadAsync(default)).Y, 6);
    }

    [Fact]
    public async Task Pas_de_reponse_timeout()
    {
        var f = new FakeSpotread();
        using var p = new SpotreadSessionProbe(f, f.Input, new ProbeOptions { Timeout = TimeSpan.FromMilliseconds(300) });
        var ex = await Assert.ThrowsAsync<ProbeException>(() => p.ReadAsync(default));   // invite sans résultat : on attend, puis délai dépassé
        Assert.Contains("pas de réponse", ex.Message);
        Assert.Single(f.Keys);
    }
}
