using LutSwitch.Core.Icc;
using LutSwitch.Core.Modes;

namespace LutSwitch.Core.Dwm;

/// <summary>
/// Moteur LUT 3D intégré (remplace DwmLutGUI) : dépose les LUT, règle la composition, injecte <c>lutswitch_dwm.dll</c>,
/// change la composition à chaud par le pipe nommé. ⚠ Agit sur dwm.exe : seulement à la demande de l'utilisateur.
/// </summary>
public sealed class DwmEngine : IDwmBackend
{
    readonly string _sourceDll;
    readonly Action<string> _log;

    public DwmEngine(string sourceDll, Action<string> log)
    {
        _sourceDll = sourceDll;
        _log = log;
    }

    public static string DefaultSourceDll(string baseDir) => Path.Combine(baseDir, DwmInjector.DllName);

    public bool? IsLoaded() => DwmInjector.IsLoaded();

    /// <summary>Contrôle les LUT avant de les confier à DWM (taille 2..128, nombre d'entrées, valeurs finies).</summary>
    public static void ValidateLuts(IEnumerable<DwmLutAssignment> luts)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in luts)
        {
            if (!names.Add(l.StagedName)) throw new InvalidDataException($"deux LUT pour le même écran/mode : {l.StagedName}");
            var c = CubeLut.Load(l.CubePath);
            if (c.Size < 2 || c.Size > 128) throw new InvalidDataException($"{Path.GetFileName(l.CubePath)} : taille {c.Size} hors 2..128");
        }
    }

    /// <summary>Dépose les LUT et le drapeau de composition dans un dossier (testable hors ProgramData).</summary>
    public static void Stage(string root, IReadOnlyList<DwmLutAssignment> luts, bool forceComposition)
    {
        var dir = Path.Combine(root, "luts");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        // Copie normalisée : le parseur de la DLL est strict (pas d'espace en début de ligne, pas de DOMAIN_*).
        foreach (var l in luts) CubeLut.Load(l.CubePath).Save(Path.Combine(dir, l.StagedName));
        var marker = Path.Combine(root, "force_composition.on");
        if (forceComposition) File.WriteAllText(marker, "LutSwitch : composition forcée\n");
        else if (File.Exists(marker)) File.Delete(marker);
    }

    public void Inject(IReadOnlyList<DwmLutAssignment> luts, bool forceComposition)
    {
        if (luts.Count == 0) { Remove(); return; }
        ValidateLuts(luts);
        Directory.CreateDirectory(DwmInjector.Root);
        DwmInjector.Secure(DwmInjector.Root, directory: true);
        Stage(DwmInjector.Root, luts, forceComposition);
        foreach (var l in luts) _log($"  LUT DWM {l.StagedName} ← {Path.GetFileName(l.CubePath)}");
        if (DwmInjector.IsLoaded() == true && TryReload(luts.Count, forceComposition)) return;
        DwmInjector.Inject(_sourceDll, _log);
        var st = DwmIpc.QueryStatus(3000);
        _log(st != null ? $"  {st}" : "  (le pipe IPC ne répond pas encore)");
    }

    /// <summary>
    /// Retire les LUT. Moteur 2.2+ actif : rechargement à chaud d'une liste vide (le moteur reste chargé, sans LUT ni
    /// composition forcée : instantané). Sinon (ancienne DLL, moteur dormant) : vrai retrait.
    /// Le retrait complet (quitter, Tout restaurer) passe par <see cref="DwmInjector.Uninject"/>.
    /// </summary>
    public bool Remove()
    {
        if (DwmInjector.IsLoaded() == false) return true;
        try { Stage(DwmInjector.Root, Array.Empty<DwmLutAssignment>(), false); }
        catch (Exception ex) { _log($"  dépôt vide : {ex.Message}"); return DwmInjector.Uninject(_log); }
        if (TryReload(0, false)) return true;
        return DwmInjector.Uninject(_log);
    }

    /// <summary>Rechargement à chaud des LUT déposées (commande RELOAD) puis rafraîchissement complet des écrans.</summary>
    bool TryReload(int expected, bool force)
    {
        var before = DwmIpc.QueryStatus(1000);
        if (before == null) return false;
        var r = DwmIpc.Reload();
        if (r == null) return false;
        if (r.Value.Count != expected) _log($"  rechargement : {r.Value.Count} LUT lues, {expected} attendues");
        if (!SetComposition(force)) _log("  composition : pas de réponse du moteur");
        // DWM ne recompose que les zones modifiées : tout redessiner pour que chaque écran passe entièrement à la nouvelle LUT
        // (et, si personne ne présentait, pour déclencher l'installation).
        Repaint();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool applied = r.Value.Applied;
        while (!applied && sw.ElapsedMilliseconds < 2000)
        {
            Thread.Sleep(50);
            applied = DwmIpc.QueryStatus(500) is { } st && st.Generation > before.Generation;
            if (!applied && sw.ElapsedMilliseconds > 1000) Repaint();
        }
        _log(applied ? $"  LUT DWM rechargées à chaud ({r.Value.Count}, {sw.ElapsedMilliseconds} ms)"
                     : "  LUT DWM rechargées, en attente de la prochaine image de DWM");
        return true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    /// <summary>Invalide toutes les fenêtres (RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_FRAME).</summary>
    static void Repaint()
    {
        try { RedrawWindow(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x4 | 0x80 | 0x400); } catch { }
    }

    public bool SetComposition(bool force)
    {
        bool ok = DwmIpc.SetComposition(force);
        if (ok)
        {
            // Garder le drapeau cohérent pour la prochaine injection.
            try
            {
                if (force) File.WriteAllText(DwmInjector.CompositionMarker, "LutSwitch : composition forcée\n");
                else if (File.Exists(DwmInjector.CompositionMarker)) File.Delete(DwmInjector.CompositionMarker);
            }
            catch (Exception ex) { _log($"  drapeau de composition : {ex.Message}"); }
        }
        return ok;
    }
}
