using System.Text;
using LutSwitch.Core;
using LutSwitch.Core.Dwm;
using LutSwitch.Core.Color;
using LutSwitch.Core.Fit;
using LutSwitch.Core.Icc;
using LutSwitch.Core.Measure;
using LutSwitch.Core.Patterns;
using LutSwitch.Core.Probe;
using LutSwitch.Core.Report;
using LutSwitch.Core.Modes;
using LutSwitch.Core.Nvidia;
using LutSwitch.Core.Windows;

// Outil de développement, sans l'interface tray :
//   lutswitch-cli gen   [--base <dossier de lutswitch.json>] [--only <id>]   génération + rapport
//   lutswitch-cli diag  [--base <dossier>] --only <id>                       pires échantillons
//   lutswitch-cli state                                                      écrans, HDR/ACM, pipeline NVIDIA, profils (lecture seule)
//   lutswitch-cli apply --only <id> [--base <dossier>]                       applique une calibration NVAPI à l'écran configuré
//   lutswitch-cli neutral [--base <dossier>]                                 remet à neutre le pipeline NVAPI de l'écran configuré
//   lutswitch-cli cleanup-mhc2 [--yes]                                       retire les anciens profils MHC2 LutSwitch
// LutSwitch 2 (étape 1) :
//   lutswitch-cli nvbase-info <f.nvbase>        contrôle + simulation matérielle des gris (lecture seule)
//   lutswitch-cli plan --mode <m> [--hdr] [--only <id>] [--game]   ce que ferait un mode (lecture seule)
//   lutswitch-cli dwm-status                    état du moteur DWM intégré par le pipe (lecture seule)
//   lutswitch-cli apply-base <f.nvbase> --yes   ⚠ applique une base GPU sur l'écran configuré + vérification
//   lutswitch-cli dwm-remove --yes              ⚠ retire lutswitch_dwm.dll de DWM
// Étape 2 (mesure) :
//   lutswitch-cli chc <f.chc> [--target rec709|p3|rec709g26|p3g26] [--out r.md]   import HCFR + rapport ΔE (lecture seule)
//   lutswitch-cli ti3 <f.ti3>                    résumé d'un fichier de mesures Argyll
//   lutswitch-cli plan-ti1 <out.ti1> --plan quick|full|grays21|grays33|grays10|colorchecker|primsec
//   lutswitch-cli targen <nom> [--patches 1000]  jeu de profilage Argyll (fichier seulement)
//   lutswitch-cli simulate --plan quick [--icc f.icm] [--nvbase f] [--nits 335] [--out r.md]   mesure simulée (modèle ICC)
// Étape 4 (LUT 3D) :
//   lutswitch-cli lut-eval <a.cube> [b.cube|c.nvbase …]   score simulé (modèle ICC) + écart à la 1re
//   lutswitch-cli lut-make <mesures.ti3|profil.icm> [--target rec709] [--out f.cube]   colprof + collink (fichiers seulement)
//   lutswitch-cli profile [--patches 1000] [--ccss f] --yes   ⚠ targen + dispread (sonde) + colprof + collink
// Étape 3 (vérification + boucle fermée) :
//   lutswitch-cli loop-sim <depart.nvbase> [--out f.nvbase]   boucle sur écran simulé (aucun matériel)
//   lutswitch-cli verify <f.nvbase> [--ccss f] --yes          ⚠ relecture NVAPI + mesure rapide + rapport
//   lutswitch-cli loop <f.nvbase> [--ccss f] [--iter 6] --yes ⚠ mesure native puis boucle appliquer/mesurer/corriger
//   lutswitch-cli measure --plan quick [--display \\.\DISPLAYn] [--ccss f] [--settle ms] [--readings n] [--area 0.1] --yes   ⚠ mires + sonde

Console.OutputEncoding = Encoding.UTF8;
string? baseDir = null, only = null, modeArg = null;
bool yes = false, hdrArg = false, gameArg = false;
var pos = new List<string>();
var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var cmd = args.Length > 0 ? args[0] : "help";
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--base" && i + 1 < args.Length) baseDir = args[++i];
    else if (args[i] == "--only" && i + 1 < args.Length) only = args[++i];
    else if (args[i] == "--yes") yes = true;
    else if (args[i] == "--mode" && i + 1 < args.Length) modeArg = args[++i];
    else if (args[i] == "--hdr") hdrArg = true;
    else if (args[i] == "--game") gameArg = true;
    else if (args[i].StartsWith("--") && i + 1 < args.Length) opt[args[i][2..]] = args[++i];
    else pos.Add(args[i]);
}
string? Opt(string k) => opt.TryGetValue(k, out var v) ? v : null;
double OptD(string k, double def) => Opt(k) is { } v ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : def;
string Arg(int k, string what) => k < pos.Count ? pos[k] : throw new InvalidOperationException($"argument manquant : {what}");
Settings Cfg() => Settings.LoadOrCreate(baseDir ?? Directory.GetCurrentDirectory());

DisplayInfo Target(Settings s) => Displays.Find(s.Display) ?? throw new InvalidOperationException($"Écran « {s.Display} » non trouvé.");

try
{
    switch (cmd)
    {
        case "gen":
        {
            var s = Cfg();
            new Generator(s, Console.WriteLine).Run(s.Profiles.Where(p => only == null || p.Id == only));
            break;
        }
        case "diag":
        {
            var s = Cfg();
            var gen = new Generator(s, _ => { });
            foreach (var d in s.Profiles.Where(p => !p.IsHdr && (only == null || p.Id == only)))
            {
                var (t, sol) = gen.Diagnose(d);
                Console.WriteLine($"=== {d.Name}\nR = {sol.Matrix}");
                foreach (var line in Generator.Worst(t, sol, 12)) Console.WriteLine(line);
            }
            break;
        }
        case "state":
        {
            foreach (var d in Displays.GetActive())
            {
                var cs = Displays.GetColorState(d);
                Console.WriteLine($"=== {d.FriendlyName}  ({d.GdiName}, luid {d.AdapterId} source {d.SourceId} target {d.TargetId})");
                Console.WriteLine($"    mode {cs.Mode}  HDR supporté {cs.HdrSupported} activé {cs.HdrEnabled}  ACM {cs.WcgEnabled}");
                try
                {
                    var id = NvApi.DisplayIdFromGdiName(d.GdiName);
                    Console.WriteLine($"    NVAPI 0x{id:X8} : {NvApi.Get(id)}");
                }
                catch (Exception ex) { Console.WriteLine($"    NVAPI : {ex.Message}"); }
                try
                {
                    var scope = ColorProfiles.GetUserScope(d);
                    Console.WriteLine($"    profils Windows ({scope}) : défaut SDR {ColorProfiles.GetDefault(d, scope, false) ?? "(aucun)"} · défaut avancé {ColorProfiles.GetDefault(d, scope, true) ?? "(aucun)"}");
                }
                catch (Exception ex) { Console.WriteLine($"    profils : {ex.Message}"); }
            }
            var legacy = LegacyMhc2.FindInstalled();
            Console.WriteLine($"Anciens profils MHC2 LutSwitch installés : {(legacy.Count == 0 ? "aucun" : string.Join(", ", legacy))}");
            break;
        }
        case "apply":
        {
            var s = Cfg();
            var def = s.Profiles.FirstOrDefault(p => p.Id == only) ?? throw new InvalidOperationException("--only <id> requis");
            var cal = NvCalibration.Load(Path.Combine(s.OutputPath, def.FileName));
            var d = Target(s);
            if (Displays.GetColorState(d).Mode != ColorMode.Sdr) throw new InvalidOperationException($"{d.FriendlyName} n'est pas en SDR (HDR ou ACM actif).");
            NvPipeline.Apply(d, cal, Console.WriteLine);
            Console.WriteLine($"Appliqué : {cal} sur {d.FriendlyName}\nÉtat : {NvPipeline.State(d)}");
            break;
        }
        case "neutral":
        {
            var d = Target(Cfg());
            NvPipeline.Neutral(d, Console.WriteLine);
            Console.WriteLine($"{d.FriendlyName} : {NvPipeline.State(d)}");
            break;
        }
        case "cleanup-mhc2":
        {
            var names = LegacyMhc2.FindInstalled();
            if (names.Count == 0) { Console.WriteLine("Aucun ancien profil MHC2 LutSwitch installé."); break; }
            Console.WriteLine("À retirer : " + string.Join(", ", names));
            if (!yes) { Console.WriteLine("Relancer avec --yes pour confirmer."); break; }
            var errors = LegacyMhc2.Remove(names, Console.WriteLine);
            Console.WriteLine(errors.Count == 0 ? "Terminé." : "Erreurs :\n" + string.Join("\n", errors));
            break;
        }
        case "nvbase-info":
        {
            var b = NvBase.Load(Arg(0, "fichier .nvbase"));
            Console.WriteLine($"{b}  ({string.Join(" / ", b.Comments)})");
            var pb = b.Validate();
            Console.WriteLine(pb.Count == 0 ? "structure et valeurs OK" : "PROBLÈMES : " + string.Join(" ; ", pb));
            for (int r = 0; r < 3; r++) Console.WriteLine($"  matrice {b.Matrix[r * 4]:0.000000} {b.Matrix[r * 4 + 1]:0.000000} {b.Matrix[r * 4 + 2]:0.000000}  offset {b.Matrix[r * 4 + 3]:0.000000}");
            Console.WriteLine("  code →  sortie matérielle R G B (simulation exacte, comme simhw.py)");
            foreach (var code in new[] { 0, 1, 2, 4, 8, 16, 26, 51, 77, 102, 128, 153, 179, 204, 230, 255 })
            {
                var o = b.Simulate8(code, code, code);
                Console.WriteLine($"  {code,4}  →  {o.X:0.000000} {o.Y:0.000000} {o.Z:0.000000}");
            }
            break;
        }
        case "plan":
        {
            var s = Cfg();
            var mode = AppModes.Parse(modeArg ?? s.Mode) ?? throw new InvalidOperationException("--mode none|latency|hybrid|dwm|rules");
            var def = s.Profiles.FirstOrDefault(p => p.Id == (only ?? s.ActiveProfile)) ?? s.Profiles.First(p => !p.IsHdr);
            var assets = ProfileResolver.Resolve(s, def);
            Console.WriteLine($"Profil {def.Name} : base {assets.NvBase ?? "-"}\n  LUT complète {assets.FullLut ?? "-"}\n  résidu {assets.ResidualLut ?? "-"}\n  HDR {assets.HdrLut ?? "-"}");
            var plan = ModePlanner.Plan(new PlanInput(mode, hdrArg, assets, gameArg, gameArg ? "jeu de test" : null));
            Console.WriteLine($"Mode {AppModes.Key(mode)}{(hdrArg ? " (HDR)" : "")} → {plan.Describe()}");
            foreach (var n in plan.Notes) Console.WriteLine($"  note : {n}");
            var tgt = new ModePlanner.DwmState(plan.DwmLut != null ? new[] { new DwmLutAssignment(0, 0, plan.DwmKind == DwmLutKind.Hdr, plan.DwmLut) } : Array.Empty<DwmLutAssignment>(), plan.ForceComposition);
            foreach (var st in ModePlanner.Transition(null, ModePlanner.DwmState.Empty, plan.NvBase, tgt)) Console.WriteLine($"  étape : {st}");
            break;
        }
        case "dwm-status":
        {
            Console.WriteLine($"lutswitch_dwm.dll chargée dans DWM : {DwmInjector.IsLoaded()?.ToString() ?? "inconnu (droits)"} ; dwm_lut.dll (DwmLutGUI) : {DwmInjector.IsForeignLoaded()?.ToString() ?? "inconnu"}");
            Console.WriteLine(DwmIpc.QueryStatus() is { } st ? st.ToString() : "pipe \\\\.\\pipe\\LutSwitchDwm : pas de réponse");
            break;
        }
        case "apply-base":
        {
            var b = NvBase.Load(Arg(0, "fichier .nvbase"));
            var d = Target(Cfg());
            if (!yes) { Console.WriteLine($"Appliquerait {b} sur {d.FriendlyName}. Relancer avec --yes."); break; }
            if (Displays.GetColorState(d).Mode != ColorMode.Sdr) throw new InvalidOperationException($"{d.FriendlyName} n'est pas en SDR (HDR ou ACM actif).");
            var chk = NvPipeline.ApplyBase(d, b, Console.WriteLine);
            Console.WriteLine($"{(chk.Ok ? "OK" : "ATTENTION")} : {chk.Detail}");
            break;
        }
        case "steps":
        {
            // Diagnostic du banding : pour chaque code gris 8 bits, signal envoyé à l'écran après la base et taille de la marche
            // par rapport à la marche native (1/255). > 1 : la base agrandit la marche (banding plus visible), < 1 : la resserre.
            var b = NvBase.Load(Arg(0, "fichier .nvbase"));
            var s = Enumerable.Range(0, 256).Select(i => b.Simulate8(i, i, i)).ToArray();
            double Lum(Vec3 v) => 0.2126 * v.X + 0.7152 * v.Y + 0.0722 * v.Z;
            var rows = Enumerable.Range(1, 255).Select(i => (code: i, ratio: (Lum(s[i]) - Lum(s[i - 1])) * 255, sig: Lum(s[i]))).ToList();
            Console.WriteLine($"{b} : marche moyenne ×{rows.Average(r => r.ratio):0.00}");
            foreach (var band in new[] { (1, 16), (17, 32), (33, 64), (65, 128), (129, 192), (193, 255) })
            {
                var r = rows.Where(x => x.code >= band.Item1 && x.code <= band.Item2).ToList();
                var mx = r.MaxBy(x => x.ratio);
                Console.WriteLine($"  codes {band.Item1,3}-{band.Item2,3} : marche ×{r.Min(x => x.ratio):0.00} à ×{mx.ratio:0.00} (max au code {mx.code}), marches nulles {r.Count(x => x.ratio <= 0.05)}");
            }
            var worst = rows.OrderByDescending(x => x.ratio).Take(8).OrderBy(x => x.code);
            Console.WriteLine("  plus grandes marches : " + string.Join(", ", worst.Select(x => $"{x.code} ×{x.ratio:0.00}")));
            break;
        }
        case "smooth":
        {
            // Copie lissée d'une base (ombres), avec comparaison des marches et de l'écart de luminance. L'original n'est pas modifié.
            var src = NvBase.Load(Arg(0, "fichier .nvbase"));
            var before = ShadowSmoothing.StepRatios(src);
            foreach (int lv in Opt("level") is { } one ? new[] { int.Parse(one) } : new[] { 1, 2, 3 })
            {
                var sm = ShadowSmoothing.Apply(src, lv);
                var after = ShadowSmoothing.StepRatios(sm);
                var shift = ShadowSmoothing.LuminanceShiftPercent(src, sm);
                int worst = Array.IndexOf(shift, shift.MaxBy(Math.Abs));
                Console.WriteLine($"niveau {lv} ({ShadowSmoothing.NameOf(lv)}) : marche max codes 1-64 ×{before.Take(64).Max():0.00} → ×{after.Take(64).Max():0.00}, " +
                                  $"codes 17-32 ×{before.Skip(16).Take(16).Max():0.00} → ×{after.Skip(16).Take(16).Max():0.00} ; écart de luminance max {shift[worst]:+0.0;-0.0} % (code {worst + 1}), ΔL* max {ShadowSmoothing.LightnessShift(src, sm).Max(Math.Abs):0.00} ; " +
                                  $"au-delà de 64 identique : {Enumerable.Range(65, 191).All(c => src.Simulate8(c, c, c) == sm.Simulate8(c, c, c))} ; problèmes : {(sm.Validate() is { Count: > 0 } pb ? string.Join(", ", pb) : "aucun")}");
                if (Opt("out") is { } o && Opt("level") != null) { sm.Save(o); Console.WriteLine($"  → {o}"); }
            }
            break;
        }
        case "dither":
        {
            // Lecture (sans --set) : état du tramage NVIDIA de chaque écran. Avec --set on|off|default : règle l'écran cible.
            if (Opt("set") is not { } set)
            {
                foreach (var dd in Displays.GetActive())
                {
                    try
                    {
                        var id = NvApi.DisplayIdFromGdiName(dd.GdiName);
                        var di = NvDither.Get(id);
                        var (gpu, outId) = NvDither.Output(id);
                        Console.WriteLine($"{dd.FriendlyName} ({dd.GdiName}) : sortie {Displays.GetColorState(dd).BitsPerChannel} bits, tramage {di}  [gpu 0x{gpu:X}, sortie 0x{outId:X}, bits possibles 0x{di.BitsCaps:X}, modes possibles 0x{di.ModeCaps:X}]");
                    }
                    catch (Exception ex) { Console.WriteLine($"{dd.FriendlyName} ({dd.GdiName}) : {ex.Message}"); }
                }
                break;
            }
            var d = Target(Cfg());
            var state = DitherInfo.ParseState(set);
            var bits = DitherInfo.ParseBits((int)OptD("bits", 10));
            var mode = DitherInfo.ParseMode(Opt("dither-mode") ?? modeArg ?? "Temporal");   // --mode est aussi lu globalement (ligne 55)
            var did = NvApi.DisplayIdFromGdiName(d.GdiName);
            var before = NvDither.Get(did);
            Console.WriteLine($"{d.FriendlyName} : tramage actuel {before} → demandé {state} {DitherInfo.BitCount(bits)} bits {mode}");
            if (state == DitherState.Enabled && (!before.Supports(bits) || !before.Supports(mode)))
                throw new InvalidOperationException($"le pilote n'annonce pas {DitherInfo.BitCount(bits)} bits / {mode} pour cet écran");
            if (!yes) { Console.WriteLine("Relancer avec --yes pour appliquer."); break; }
            var after = NvDither.Set(did, state, bits, mode);
            Console.WriteLine($"{(NvDither.Matches(after, state, bits, mode) ? "OK" : "ATTENTION")} : relu {after}");
            break;
        }
        case "dwm-remove":
        {
            if (!yes) { Console.WriteLine("Retirerait lutswitch_dwm.dll de DWM. Relancer avec --yes."); break; }
            Console.WriteLine(DwmInjector.Uninject(Console.WriteLine) ? "Retiré." : "Retrait incomplet.");
            break;
        }
        case "chc":
        {
            var f = ChcFile.Load(Arg(0, "fichier .chc"));
            Console.WriteLine($"{f.Path} : {f.Triplets.Count} triplets, gris {(f.HasGrays ? "OK" : "absents")}, primaires/secondaires {(f.PrimStart >= 0 ? $"à l'indice {f.PrimStart}" : "absentes")}");
            var sc = Scoring.Score(f.ToSet(), ColorTarget.Parse(Opt("target") ?? "rec709"));
            var md = MeasureReport.Markdown(sc, $"Mesures HCFR — {Path.GetFileName(f.Path)}");
            if (Opt("out") is { } o) { File.WriteAllText(o, md); Console.WriteLine($"Rapport : {o}"); }
            Console.WriteLine(md);
            break;
        }
        case "ti3":
        {
            var t = Ti3File.Load(Arg(0, "fichier .ti3"));
            Console.WriteLine($"{t.Path} : {t.Patches.Count} patchs, instrument {t.Table.Keyword("TARGET_INSTRUMENT") ?? "?"}, " +
                              $"blanc {(t.WhiteAbsolute is { } w ? $"{w.Y:0.0} cd/m² xy {Xy.FromXYZ(w).x:0.0000} {Xy.FromXYZ(w).y:0.0000}" : "?")}, calibration {(t.Calibration != null ? "présente" : "absente")}");
            var grays = t.ToSet().Grays.ToList();
            Console.WriteLine($"  {grays.Count} niveaux de gris distincts ; 50 % → {(t.Average(Vec3.All(0.5)) is { } g50 ? $"Y {g50.Y:0.00}" : "absent")}");
            break;
        }
        case "plan-ti1":
        {
            var plan = PlanByName(Opt("plan") ?? "quick");
            var o = Arg(0, "fichier .ti1 de sortie");
            File.WriteAllText(o, MeasurementPlans.ToTi1(plan));
            Console.WriteLine($"{plan.Count} mires → {o}");
            break;
        }
        case "targen":
        {
            var bin = ArgyllTools.Locate(Opt("argyll")) ?? throw new InvalidOperationException("ArgyllCMS introuvable (--argyll <dossier bin>)");
            var name = Arg(0, "nom de base");
            var a = ArgyllTools.TargenArgs(Path.GetFileName(name), (int)OptD("patches", 1000));
            var dir = Path.GetDirectoryName(Path.GetFullPath(name))!;
            var r = await new ProcessRunner().RunAsync(ArgyllTools.Exe(bin, "targen"), a, dir, TimeSpan.FromMinutes(5), default);
            Console.WriteLine(r.ExitCode == 0 ? $"{MeasurementPlans.FromTi1(Path.GetFullPath(name) + ".ti1").Count} patchs → {name}.ti1" : "targen : échec\n" + r.All);
            break;
        }
        case "simulate":
        {
            var icc = Opt("icc") ?? Cfg().InputPath(Cfg().DisplayIcc);
            var model = new IccDisplayModel(IccFile.Load(icc));
            var sim = new SimulatedDisplay(model, OptD("nits", model.WhiteNits));
            if (Opt("nvbase") is { } nb) sim.Base = NvBase.Load(nb);
            var plan = PlanByName(Opt("plan") ?? "quick");
            var set = await new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero }).RunAsync(plan, source: "simulation");
            var sc = Scoring.Score(set, ColorTarget.Parse(Opt("target") ?? "rec709"));
            var md = MeasureReport.Markdown(sc, $"Mesure simulée — {(sim.Base != null ? Path.GetFileName(Opt("nvbase")) : "sans base GPU")}");
            if (Opt("out") is { } o) File.WriteAllText(o, md);
            Console.WriteLine(md);
            break;
        }
        case "measure":
        {
            var plan = PlanByName(Opt("plan") ?? "quick");
            var gdi = Opt("display") ?? Target(Cfg()).GdiName;
            var bin = ArgyllTools.Locate(Opt("argyll")) ?? throw new InvalidOperationException("ArgyllCMS introuvable (--argyll <dossier bin>)");
            var ps = new PatternSettings
            {
                Settle = TimeSpan.FromMilliseconds(OptD("settle", 3000)), Readings = (int)OptD("readings", 1),
                WindowArea = OptD("area", 0.10), TargetApl = OptD("apl", 0.18),
                Background = Apl.ParseBackground(Opt("background")).Mode, BackgroundLevel = Apl.ParseBackground(Opt("background")).Level,
            };
            var probeOpt = new ProbeOptions { Correction = Opt("ccss"), Port = (int)OptD("port", 1), DisplayType = Opt("ytype") ?? "r", Session = Opt("probe") != "oneshot" };
            Console.WriteLine($"{plan.Count} mires sur {gdi}, fenêtre {ps.WindowArea:P0}, fond {(ps.Background == BackgroundMode.ConstantApl ? $"APL {ps.TargetApl:P0}" : ps.Background == BackgroundMode.Black ? "noir" : $"gris {ps.BackgroundLevel:0.###}")}, stabilisation {ps.Settle.TotalMilliseconds} ms, sonde : spotread {string.Join(' ', probeOpt.Session ? SpotreadSessionProbe.Args(probeOpt) : Spotread.Args(probeOpt))}{(probeOpt.Session ? " (session)" : "")}");
            if (!yes) { Console.WriteLine("Affiche des mires plein écran et lance la sonde. Relancer avec --yes."); break; }
            using var win = await PatternWindow.OpenAsync(gdi, ps);
            var probe = probeOpt.CreateProbe(bin);
            using var probeLife = probe as IDisposable;
            var prog = new Progress<MeasureProgress>(p => Console.WriteLine($"  {p.Done}/{p.Total} {p.Patch.Label} → {p.Xyz}  (reste ~{p.Remaining:mm\\:ss})"));
            var set = await new MeasureSession(win, probe, ps).RunAsync(plan, prog, source: gdi);
            var sc = Scoring.Score(set, ColorTarget.Parse(Opt("target") ?? "rec709"));
            var md = MeasureReport.Markdown(sc, $"Mesure {DateTime.Now:yyyy-MM-dd HH:mm}");
            var o = Opt("out") ?? $"mesure-{DateTime.Now:yyyyMMdd-HHmmss}.md";
            File.WriteAllText(o, md);
            File.WriteAllText(Path.ChangeExtension(o, ".ti3"), MeasurementIo.ToTi3(set));
            Console.WriteLine(md + $"\nRapport : {o}");
            break;
        }
        case "lut-eval":
        {
            // Score simulé (modèle ICC) de chaque .cube / .nvbase donné, et écart au premier.
            var model = new IccDisplayModel(IccFile.Load(Opt("icc") ?? Cfg().InputPath(Cfg().DisplayIcc)));
            var target = ColorTarget.Parse(Opt("target") ?? "rec709");
            var plan = LutEvaluation.StandardPlan();
            Func<Vec3, Vec3>? first = null;
            foreach (var f in pos.Prepend("(aucune)"))
            {
                Func<Vec3, Vec3>? corr = f == "(aucune)" ? null
                    : f.EndsWith(".nvbase", StringComparison.OrdinalIgnoreCase) ? NvBase.Load(f).Simulate : CubeLut.Load(f).SampleTetra;
                var sc = LutEvaluation.Simulate(model, 335, corr, plan, target);
                var cc = Stats.Of(sc.ColorChecker.Select(p => p.DeltaE));
                var w = corr?.Invoke(Vec3.All(1)) ?? Vec3.All(1);
                string cmp = "";
                if (corr != null) { if (first == null) first = corr; else cmp = $" | vs 1re : {LutEvaluation.Compare(model, first, corr)}"; }
                Console.WriteLine($"{Path.GetFileName(f),-45} gris {sc.GrayStats}  prim {sc.PrimStats}  CC {cc}  tout {sc.AllStats}  blanc→ {w.X:0.0000} {w.Y:0.0000} {w.Z:0.0000}{cmp}");
            }
            break;
        }
        case "lut-make":
        {
            // Mesures .ti3 (ou profil .icm) → LUT 3D .cube via colprof + collink (fichiers seulement).
            var bin = ArgyllTools.Locate(Opt("argyll")) ?? throw new InvalidOperationException("ArgyllCMS introuvable (--argyll <dossier bin>)");
            var src = Path.GetFullPath(Arg(0, "mesures .ti3 ou profil .icm"));
            var target = ColorTarget.Parse(Opt("target") ?? "rec709");
            var o = Lut3DOptions.For(target) with { Intent = Opt("intent") ?? "aw", Size = (int)OptD("size", 65) };
            var outCube = Path.GetFullPath(Opt("out") ?? Path.ChangeExtension(src, $".{target.Name.Replace(" ", "_").Replace("γ", "g")}.cube"));
            var work = Path.Combine(Path.GetTempPath(), "lutswitch-lut-" + Guid.NewGuid().ToString("N")[..8]);
            var builder = new Lut3DBuilder(bin, log: Console.WriteLine);
            var icm = src.EndsWith(".ti3", StringComparison.OrdinalIgnoreCase) ? await builder.ProfileAsync(src, work) : src;
            var cube = await builder.LinkAsync(icm, work, "lien", o);
            File.Copy(cube, outCube, true);
            if (icm != src) File.Copy(icm, Path.ChangeExtension(outCube, ".icm"), true);
            Directory.Delete(work, true);
            Console.WriteLine($"LUT → {outCube}");
            break;
        }
        case "profile":
        {
            // Profilage natif complet : targen → dispread (⚠ sonde + mires Argyll) → colprof → collink → .cube
            var bin = ArgyllTools.Locate(Opt("argyll")) ?? throw new InvalidOperationException("ArgyllCMS introuvable (--argyll <dossier bin>)");
            var s = Cfg();
            var d = Target(s);
            var target = ColorTarget.Parse(Opt("target") ?? "rec709");
            var work = Path.GetFullPath(Opt("dir") ?? $"profilage-{DateTime.Now:yyyyMMdd-HHmm}");
            int n = (int)OptD("patches", 1000), disp = (int)OptD("argyll-display", 1);
            Console.WriteLine($"Profilage de {d.FriendlyName} : {n} patchs (~{n * 1.2 / 60:0} min), écran Argyll n°{disp} (-d{disp}, vérifier qu'il s'agit du LG), dossier {work}.");
            Console.WriteLine("Avant : base GPU neutre (lutswitch-cli neutral), DwmLutGUI/moteur DWM coupés, écran chauffé, sonde posée au centre.");
            if (!yes) { Console.WriteLine("Lance la sonde et affiche des mires. Relancer avec --yes."); break; }
            var run = new ProfilingRun(bin);
            await run.ChartAsync(work, "lg", n);
            var ti3 = await run.MeasureAsync(work, "lg", new ProbeOptions { Correction = Opt("ccss"), Port = (int)OptD("port", 1), DisplayType = Opt("ytype") ?? "r" }, disp,
                new Progress<string>(Console.WriteLine));
            var builder = new Lut3DBuilder(bin, log: Console.WriteLine);
            var icm = await builder.ProfileAsync(ti3, work, "lg_profil");
            var cube = await builder.LinkAsync(icm, work, "lg_" + target.Name.Replace(" ", "_").Replace("γ", "g"), Lut3DOptions.For(target));
            Console.WriteLine($"Profil {icm}\nLUT {cube}");
            break;
        }
        case "hwsim":
        {
            // simhw.py : base seule (jeu) et base + résidu (bureau) contre la LUT de référence, dans le PCS du profil.
            var s = Cfg();
            var pcs = new PcsDisplayModel(new IccDisplayModel(IccFile.Load(Opt("icc") ?? s.InputPath(s.DisplayIcc))));
            var lut = CubeLut.Load(Opt("lut") ?? s.InputPath("LG_Rec709_Puissance_g24_v1.cube"));
            var b = NvBase.Load(Arg(0, "base .nvbase"));
            var res = pos.Count > 1 ? CubeLut.Load(pos[1]) : null;
            var r = HwSim.Run(pcs, b, lut, res, (int)OptD("samples", 60000));
            var (gr, ps) = HwSim.GameChecks(pcs, b, lut);
            Console.WriteLine($"SIMU MATÉRIELLE  jeu : moy {r.Game.Mean:0.000} p95 {r.GameP95:0.000} max {r.Game.Max:0.000} | gris moy {r.GameGrays.Mean:0.000} max {r.GameGrays.Max:0.000}");
            Console.WriteLine($"                 check_base : gris 21 pas {gr} ; prim./sec. 100/75/50 % {ps}");
            if (res != null) Console.WriteLine($"                 bureau : moy {r.Desktop.Mean:0.000} p95 {r.DesktopP95:0.000} p99 {r.DesktopP99:0.000} max {r.Desktop.Max:0.000}");
            break;
        }
        case "residual":
        {
            var s = Cfg();
            var lut = CubeLut.Load(Opt("lut") ?? s.InputPath("LG_Rec709_Puissance_g24_v1.cube"));
            var b = NvBase.Load(Arg(0, "base .nvbase"));
            var o = Opt("out") ?? Path.ChangeExtension(Arg(0, ""), null) + "_residuel.cube";
            var t0 = DateTime.Now;
            Residual.Compute(b, lut).Save(o, Path.GetFileNameWithoutExtension(o));
            Console.WriteLine($"résidu {lut.Size}³ → {o} ({(DateTime.Now - t0).TotalSeconds:0.0} s)");
            break;
        }
        case "optimize":
        {
            // opt.py + t_gray.py : base GPU optimisée contre la LUT, puis résidu. Fichiers seulement.
            var s = Cfg();
            var icc = new IccDisplayModel(IccFile.Load(Opt("icc") ?? s.InputPath(s.DisplayIcc)));
            var pcs = new PcsDisplayModel(icc);
            var lut = CubeLut.Load(Opt("lut") ?? s.InputPath("LG_Rec709_Puissance_g24_v1.cube"));
            var target = ColorTarget.Parse(Opt("target") ?? "rec709");
            var o1 = new BaseOptimizerOptions { GridStep = (int)OptD("step", 4), GrayWeight = OptD("wg", 1), Iterations = (int)OptD("iter", 300) };
            var th = BaseParams.InitNovideo(icc, target.Primaries, target.Gamma);
            var t0 = DateTime.Now;
            var optim = new BaseOptimizer(pcs, lut, o1, Console.WriteLine);
            Console.WriteLine($"phase 1 : {optim.Points} points, λ = 0, perte initiale {optim.Loss(th, true):0.0000}");
            th = optim.Optimize(th);
            double lam = OptD("reach", 30000);
            if (lam > 0)
            {
                var opt2 = new BaseOptimizer(pcs, lut, o1 with { Reach = lam, Iterations = (int)OptD("iter2", 150) }, Console.WriteLine);
                Console.WriteLine($"phase 2 : atteignabilité λ = {lam}");
                th = opt2.Optimize(th);
            }
            var outBase = Opt("out") ?? "LG_base_optimisee_lutswitch.nvbase";
            var nb = BaseParams.ToNvBase(th, $"base GPU optimisée par LutSwitch contre {Path.GetFileName(lut.Path)} ({DateTime.Now:yyyy-MM-dd})");
            nb.Save(outBase);
            var resid = Residual.Compute(nb, lut);
            var outRes = Path.ChangeExtension(outBase, null) + "_residuel.cube";
            resid.Save(outRes, Path.GetFileNameWithoutExtension(outRes));
            var r = HwSim.Run(pcs, nb, lut, resid, 20000);
            var (gr, ps) = HwSim.GameChecks(pcs, nb, lut);
            Console.WriteLine($"({(DateTime.Now - t0).TotalMinutes:0.0} min) → {outBase} + {outRes}");
            Console.WriteLine($"jeu : cube {r.Game}, gris {gr}, prim./sec. {ps} | bureau (base + résidu) : {r.Desktop}");
            break;
        }
        case "loop-sim":
        {
            // Boucle fermée sur écran simulé (modèle ICC légèrement faussé + bruit OLED) : démonstration sans matériel.
            var model = new IccDisplayModel(IccFile.Load(Opt("icc") ?? Cfg().InputPath(Cfg().DisplayIcc)));
            double nits = OptD("nits", 335), scale = nits / model.ToXyz(Vec3.All(1)).Y;
            var sim = new SimulatedDisplay(model, nits) { NoiseY = OptD("noise", 0.01), NoiseXy = 0.0005, Distort = s => new Vec3(Math.Pow(s.X, 1.02), s.Y, Math.Pow(s.Z, 0.98)) };
            var start = NvBase.Load(Arg(0, "base de départ .nvbase"));
            var runner = new ClosedLoopRunner(model, ClosedLoop.ModelCalibration.FromScale(scale), ClosedLoop.ModelPrimaries(model, scale), new ClosedLoopOptions(), Console.WriteLine);
            var res = await runner.RunAsync(start, (b, ct) => { sim.Base = b; return new MeasureSession(sim, sim, new PatternSettings { Settle = TimeSpan.Zero, Readings = 3 }).RunAsync(MeasurementPlans.Grays10(), null, ct); });
            Console.WriteLine(Calibrator.LoopReport(res));
            if (Opt("out") is { } o) { res.Best.Save(o); Console.WriteLine($"Base retenue → {o}"); }
            break;
        }
        case "verify":
        case "loop":
        {
            var s = Cfg();
            var d = Target(s);
            var b = NvBase.Load(Arg(0, "fichier .nvbase"));
            var bin = ArgyllTools.Locate(Opt("argyll")) ?? throw new InvalidOperationException("ArgyllCMS introuvable (--argyll <dossier bin>)");
            var ps = new PatternSettings { Settle = TimeSpan.FromMilliseconds(OptD("settle", 3000)), Readings = (int)OptD("readings", 3), WindowArea = OptD("area", 0.10), TargetApl = OptD("apl", 0.18),
                Background = Apl.ParseBackground(Opt("background")).Mode, BackgroundLevel = Apl.ParseBackground(Opt("background")).Level };
            var probeOpt = new ProbeOptions { Correction = Opt("ccss"), Port = (int)OptD("port", 1), DisplayType = Opt("ytype") ?? "r", Session = Opt("probe") != "oneshot" };
            var target = ColorTarget.Parse(Opt("target") ?? "rec709");
            Console.WriteLine(cmd == "verify"
                ? $"Vérifierait {b} sur {d.FriendlyName} : relecture NVAPI puis {MeasurementPlans.QuickVerify().Count} mires."
                : $"Boucle fermée depuis {b} sur {d.FriendlyName} : mesure native (base neutre), puis jusqu'à {OptD("iter", 6)} itérations appliquer → mesurer → corriger.");
            if (!yes) { Console.WriteLine("Applique des bases NVAPI, affiche des mires et lance la sonde. Relancer avec --yes."); break; }
            if (Displays.GetColorState(d).Mode != ColorMode.Sdr) throw new InvalidOperationException($"{d.FriendlyName} n'est pas en SDR.");
            using var win = await PatternWindow.OpenAsync(d.GdiName, ps);
            var probe = probeOpt.CreateProbe(bin);
            using var probeLife = probe as IDisposable;
            var session = new MeasureSession(win, probe, ps);
            var cal = new Calibrator(new NvPipelineApplier(d, Console.WriteLine), session, Console.WriteLine);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            if (cmd == "verify")
            {
                var r = await cal.VerifyAsync(b, MeasurementPlans.QuickVerify(), target);
                File.WriteAllText($"verification-{stamp}.md", r.Markdown);
                File.WriteAllText($"verification-{stamp}.ti3", MeasurementIo.ToTi3(r.Measured));
                Console.WriteLine(r.Markdown);
            }
            else
            {
                var model = new IccDisplayModel(IccFile.Load(Opt("icc") ?? s.InputPath(s.DisplayIcc)));
                var (mcal, native, natSet) = await cal.MeasureNativeAsync(model, b);
                File.WriteAllText($"natif-{stamp}.ti3", MeasurementIo.ToTi3(natSet));
                var res = await cal.LoopAsync(b, model, mcal, native, new ClosedLoopOptions { Target = target, Damping = OptD("damping", 0.7) }, (int)OptD("iter", 6));
                var outFile = Opt("out") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Arg(0, "")))!, Path.GetFileNameWithoutExtension(Arg(0, "")) + $"_boucle-{stamp}.nvbase");
                res.Best.Save(outFile);
                var applied = new NvPipelineApplier(d).Apply(res.Best);
                File.WriteAllText(Path.ChangeExtension(outFile, ".md"), Calibrator.LoopReport(res));
                Console.WriteLine(Calibrator.LoopReport(res) + $"\nBase retenue → {outFile} ({(applied.Ok ? "appliquée" : "NON appliquée : " + applied.Detail)})");
            }
            break;
        }
        default:
            Console.WriteLine("Usage : lutswitch-cli gen|diag|state|apply|neutral|cleanup-mhc2|nvbase-info|plan|dwm-status|apply-base|dither|steps|smooth|dwm-remove|chc|ti3|plan-ti1|targen|simulate|measure|loop-sim|verify|loop|lut-eval|lut-make|profile|hwsim|residual|optimize [--base <dossier>] [--only <id>] [--yes]");
            break;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("Erreur : " + ex.Message);
    Environment.ExitCode = 1;
}

static List<Patch> PlanByName(string name) => name.ToLowerInvariant() switch
{
    "quick" => MeasurementPlans.QuickVerify(),
    "full" => MeasurementPlans.FullVerify(),
    "grays21" => MeasurementPlans.Grays(21),
    "grays33" => MeasurementPlans.Grays(33),
    "grays10" => MeasurementPlans.Grays10(),
    "colorchecker" => MeasurementPlans.ColorChecker(),
    "primsec" => MeasurementPlans.PrimariesSecondaries(),
    _ => File.Exists(name) ? MeasurementPlans.FromTi1(name) : throw new ArgumentException($"plan inconnu : {name}"),
};
