using LutSwitch.Core.Localization;
using LutSwitch.Core.Color;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;

namespace LutSwitch.Core.Measure;

public sealed record MeasureProgress(int Done, int Total, Patch Patch, Vec3? Xyz, TimeSpan Elapsed, TimeSpan Remaining);

/// <summary>
/// Déroulé d'une mesure : pour chaque mire, afficher → attendre la stabilisation → N lectures → moyenne.
/// Indépendant du matériel (fenêtre D3D11 + spotread en réel, écran simulé en test).
/// </summary>
public sealed class MeasureSession
{
    readonly IPatternDisplay _display;
    readonly IProbe _probe;
    readonly PatternSettings _s;
    readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public MeasureSession(IPatternDisplay display, IProbe probe, PatternSettings? settings = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _display = display;
        _probe = probe;
        _s = settings ?? new PatternSettings();
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Durée estimée (stabilisation + lectures à ~<paramref name="perReading"/> chacune).</summary>
    public TimeSpan Estimate(int patches, TimeSpan? perReading = null) =>
        TimeSpan.FromTicks(patches * (_s.Settle.Ticks + Math.Max(1, _s.Readings) * (perReading ?? TimeSpan.FromSeconds(2)).Ticks));

    public async Task<MeasurementSet> RunAsync(IReadOnlyList<Patch> plan, IProgress<MeasureProgress>? progress = null, CancellationToken ct = default, string source = "mesure")
    {
        var set = new MeasurementSet { Source = source, Instrument = _probe.Name };
        var t0 = DateTime.UtcNow;
        try
        {
            // Sonde en session : spotread calibre le rafraîchissement sur sa 1re lecture et demande un blanc à 80 % ;
            // sur une mire sombre la synchro est moins bonne (constaté : blanc −1,2 %, gris +1–2 % vs une lecture par lancement).
            if (_probe is SpotreadSessionProbe { Readings: 0 })
            {
                await _display.ShowAsync(new Patch("Blanc 80 % (calibration du rafraîchissement)", Vec3.All(0.8), PatchKind.White), ct);
                if (_s.Settle > TimeSpan.Zero) await _delay(_s.Settle, ct);
                await _probe.ReadAsync(ct);
            }
            for (int i = 0; i < plan.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = plan[i];
                await _display.ShowAsync(p, ct);
                if (_s.Settle > TimeSpan.Zero) await _delay(_s.Settle, ct);
                int n = Math.Max(1, _s.Readings);
                if (Math.Max(p.Rgb.X, Math.Max(p.Rgb.Y, p.Rgb.Z)) < _s.DarkLevel) n = Math.Max(n, _s.DarkReadings);
                var reads = new List<Vec3>(n);
                for (int k = 0; k < n; k++)
                {
                    var v = await _probe.ReadAsync(ct);
                    // Une mire à ≥ 5 % qui donne un XYZ nul : sonde retirée / retournée, ou écran éteint. On arrête plutôt que d'enregistrer des zéros.
                    if (Math.Max(p.Rgb.X, Math.Max(p.Rgb.Y, p.Rgb.Z)) >= 0.05 && v.X <= 0 && v.Y <= 0 && v.Z <= 0)
                        throw new ProbeException(Loc.Pick($"lecture nulle sur « {p.Label} » : sonde retirée ou mal posée, ou écran éteint ?", $"zero reading on “{p.Label}”: probe removed or badly placed, or display off?"));
                    reads.Add(v);
                    if (_s.Adaptive && reads.Count >= 2 && Agree(reads)) break;
                }
                n = reads.Count;
                var mean = reads.Aggregate(new Vec3(0, 0, 0), (a, v) => a + v) / n;
                double std = n > 1 ? Math.Sqrt(reads.Sum(v => (v.Y - mean.Y) * (v.Y - mean.Y)) / (n - 1)) : 0;
                set.Items.Add(new Measurement(p, mean, n, std));
                var el = DateTime.UtcNow - t0;
                progress?.Report(new MeasureProgress(i + 1, plan.Count, p, mean, el, TimeSpan.FromTicks(el.Ticks / (i + 1) * (plan.Count - i - 1))));
            }
        }
        finally { _display.Hide(); }
        return set;
    }

    /// <summary>Lectures concordantes : écart de luminance ≤ 0,4 % + 0,004 cd/m² et écart xy ≤ 0,0006 entre extrêmes.</summary>
    internal static bool Agree(IReadOnlyList<Vec3> reads)
    {
        double ymin = reads.Min(v => v.Y), ymax = reads.Max(v => v.Y), ym = reads.Average(v => v.Y);
        if (ymax - ymin > 0.004 * Math.Abs(ym) + 0.004) return false;
        var xy = reads.Select(Xy.FromXYZ).ToList();
        return xy.Max(q => q.x) - xy.Min(q => q.x) <= 0.0006 && xy.Max(q => q.y) - xy.Min(q => q.y) <= 0.0006;
    }
}
