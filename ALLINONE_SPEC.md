# LutSwitch 2 « tout-en-un » — cahier des charges pour Claude Code

> À lire en entier avant de coder. Complète `CLAUDE.md` (état actuel de LutSwitch 1) : en cas de conflit, ce fichier-ci fait foi.
> Langue de travail : français. Interface : français + anglais. Licence du projet : **GPL-3.0** (open source).

## 1. But
Un seul logiciel Windows qui fait **tout** ce qui demande aujourd'hui DisplayCAL + HCFR + novideo_srgb + colordwm/DwmLutGUI + scripts Python :
1. **Mesurer** l'écran avec une sonde (pilotée directement depuis le logiciel).
2. **Générer** : LUT 3D, base GPU (degamma → matrice → regamma), LUT résiduelle.
3. **Corriger** en boucle fermée (remesure → correction → remesure) jusqu'à la précision de la sonde.
4. **Appliquer** sans que l'utilisateur lance quoi que ce soit d'autre (moteur NVIDIA + moteur DWM intégrés).
5. **Vérifier** (rapports ΔE lisibles) et **basculer** de mode/profil en un clic.

Public : tout le monde. Un débutant suit un assistant ; un expert a accès aux réglages avancés.

## 2. Modes d'application (l'utilisateur choisit, un clic, réversible)
| Mode | Ce qui est appliqué | En jeu | Usage |
|---|---|---|---|
| **Latence minimale** | base GPU seule (NVAPI) | Independent Flip conservé, 0 ms ajoutée | jeux compétitifs |
| **Hybride** (défaut recommandé) | base GPU partout + LUT **résiduelle** dans DWM | jeux en flip natif ; bureau/fenêtres = LUT 3D complète | usage quotidien |
| **DWM seul — composition forcée** (OPTION OBLIGATOIRE) | **LUT 3D complète dans DWM**, base GPU **neutre**, composition forcée **partout** | jeux composés (« Composed: Flip »), +3 à 5 ms | précision maximale partout, latence secondaire |
| **Règles par jeu** (en plus d'Hybride) | liste d'exe → composition forcée pour ces jeux seulement | les autres restent en flip natif | jeux solo |
| **Aucune correction** | tout neutre | | comparaison / dépannage |

Règles : jamais de double correction (base GPU + LUT 3D complète en même temps = interdit ; base + **résidu** seulement). Afficher clairement le mode actif dans le tray et la fenêtre principale.

## 3. Ce qu'on sait déjà (mesuré sur LG 27GX790A-B WOLED 480 Hz, RTX 5080, sonde i1Display Pro)
### Précision (ΔE2000, HCFR, Rec709 gamma 2.4, mode écran Gamer 1)
| Correction | Gris 10–100 % (moy./max) | Prim./sec. 100 % (moy./max) |
|---|---|---|
| Aucune (gamut natif) | 1,12 / 2,23 | 4,04 / 5,94 |
| Base GPU v2 (optimisée au modèle) | 0,66–0,79 / 1,48 | 0,95–1,16 |
| **Base GPU v5 (après boucle fermée)** | **0,31 / 0,96** | ≈ 1,0–1,2 |
| LUT 3D DWM (DisplayCAL 65³) | 0,49 / 1,07 | 0,46 / 0,69 |
→ La base GPU atteint/dépasse la LUT sur les gris ; elle plafonne vers ΔE ≈ 1 sur les couleurs saturées : **limite physique** (WOLED non additif, sous-pixel blanc ; secondaires trop lumineuses +3 à +6 % et un peu hors triangle). Seule une LUT 3D corrige ça.

### Latence (PresentMon 2.6.1, Megabonk, V-Sync, 480 Hz)
| | Entrée→affichage moy. | 1 % pires | Mode |
|---|---|---|---|
| sans DWM LUT | 4,5 ms | 6,1 ms | Hardware Composed: Independent Flip |
| avec DWM LUT (composition) | 7,4 ms | 10,1 ms | Composed: Flip |
Valorant : +5 ms environ. Les FPS ne changent pas, seule la latence augmente.

### Boucle fermée (méthode qui a donné v3 → v5, à automatiser)
- Mesurer les gris 10…100 % **à travers la base GPU réellement appliquée**.
- Pour chaque palier : signal effectif = inverse du modèle d'écran appliqué à la mesure ; signal voulu = inverse du modèle appliqué à la cible ; ratio = voulu / effectif par canal → multiplier la regamma (interpolation PCHIP sur le signal), **amortir à 70 %**, garder la regamma monotone.
- Blanc : la matrice sature (rouge à 1,0) → corriger le blanc **séparément** avec les primaires natives mesurées, raccord doux (smoothstep) à partir de 90 %. **Près du maximum le WOLED réagit ~4× moins que le modèle** : mesurer la sensibilité réelle entre deux itérations et extrapoler.
- **Arrêt** : quand l'amélioration est inférieure au bruit de mesure (sur OLED : ~1–3 % en luminance, ±0,001 en x/y d'une séance à l'autre). Ne jamais « corriger du bruit ».
- Moyenner plusieurs mesures quand c'est possible.

### HDR
- Le pilote NVIDIA refuse la CSC en HDR et novideo_srgb la désactive (`CanClamp => !HdrActive`). En HDR : base GPU neutre, correction éventuelle par LUT HDR dans DWM uniquement. Basculer proprement (neutraliser **avant** d'activer le HDR, réappliquer au retour en SDR).

### Impasses à NE PAS refaire (tout a été essayé, preuves dans `lgtool/`)
- LUT 3D matérielle LG via le protocole LG Calibration Studio : l'écran accepte tout (transfert, état 2, activation `0xE8←8`, enregistrement `0xE4←4` relu 4) mais **n'applique rien** sur ce modèle.
- Clamp Rec709 matériel en mode Gamer : n'existe pas (lié au mode Étalonnage, code `0x15`).
- Contrôle des noirs (`0xF9`) en Étalonnage : verrouillé par le firmware.
- Six couleurs de l'OSD : ne font pas un clamp correct (justes à 100 % seulement).
- ReShade : écarté par l'utilisateur.
→ **Le logiciel n'écrit jamais dans le firmware de l'écran.** Lecture DDC/CI autorisée (info), écriture interdite sauf réglages standard explicitement demandés.

## 4. Architecture
Point de départ : le dépôt `LutSwitch` existant (C# .NET 8, `src/LutSwitch.Core`, tray WinForms, NVAPI + FlipNudge, mode jeu, « Tout restaurer »). On le fait évoluer, on ne repart pas de zéro.

| Module | Rôle | Source à reprendre |
|---|---|---|
| `LutSwitch.App` (WPF) | fenêtre principale + assistant + tray | nouveau (garder le tray actuel) |
| `Core.Nvidia` | appliquer `.nvbase` / neutre, contournement -104 (FlipNudge) | `src/LutSwitch.Core` + patch `valentin-base` de novideo_srgb (`meilleur-des-2-mondes/novideo_srgb-base`, `SetCustomBase`) |
| `Core.Dwm` | injecter/piloter le moteur LUT 3D de DWM **sans DwmLutGUI** : appliquer, retirer, mode composition (aucune / par jeu / globale) | `colordwm-fix` (branche valentin-fix : `lutdwm.dll`, fichier `C:\ProgramData\colordwm\force_composition.on`, cache LUT, anti-gel) — remplacer le fichier-drapeau par une vraie IPC (pipe nommé) pour : LUT par écran, mode composition, liste d'exe |
| `Core.Probe` | piloter la sonde via **ArgyllCMS** (`spotread`, `dispread`, `targen`, `colprof`, `collink`) en processus externes ; détection, correction WOLED (.ccss/.ccmx), étalonnage noir de la sonde | ArgyllCMS (AGPL, exécutables séparés, téléchargés/installés avec licence affichée) |
| `Core.Patterns` | générateur de mires plein écran D3D11 **10 bits**, fenêtres de taille réglable et **APL constant** (fond gris) pour limiter l'ABL OLED, délai de stabilisation réglable | nouveau |
| `Core.Measure` | plans de mesure : gris 21/33 pas, primaires/secondaires 25/50/75/100 %, ColorChecker, jeu de profilage (≥ 1000 patches via `targen`) ; import `.chc` HCFR et `.ti3` Argyll | parseur `.chc` : `meilleur-des-2-mondes/outils/chc.py` (triplets XYZ avant la balise `taMCCxir` ; gris = indices 7,10…34, primaires/secondaires = 307…322) et `score.py` (ΔE2000) |
| `Core.Fit` | (a) LUT 3D : profil Argyll + `collink` → `.cube` 65³ (cible Rec709/P3, gamma 2.4/2.6/BT.1886) ; (b) **base GPU** : optimisation degamma/matrice/regamma contre la LUT (portage de `meilleur-des-2-mondes/outils/opt.py`, JAX → C# : L-BFGS/LM, perte ΔE2000 lissée, poids gris, pénalité d'atteignabilité, paramètres mis à l'échelle) ; (c) **résidu** = LUT ∘ base⁻¹ (`resid.py`) ; (d) **boucle fermée** §3 (`fitH3.py`, `make_v4.py`, `make_v5.py`) | `meilleur-des-2-mondes/outils/` |
| `Core.Games` | détection des jeux (process), règles par jeu, contrôle optionnel du PresentMode via **PresentMon** (console, licence MIT) : afficher « Independent Flip / Composed » et la latence | `lutswitch.json` actuel |
| `Core.Report` | rapports HTML/Markdown : tableaux ΔE, gamma, CIE, avant/après, latence | nouveau |
| `Core.Safety` | état initial, « Tout restaurer », droits admin, aucune suppression sans confirmation | existant |

Formats : `.nvbase` (texte : `NVBASE 1`, commentaires `#`, `DEGAMMA` 1024 lignes r g b, `MATRIX` 3 lignes m0 m1 m2 offset, `REGAMMA` 1024 lignes ; indexation 8 bits `idx = c*4 + c//64`), `.cube` standard, profils JSON.

## 5. Interface (accessible à tous)
- **Accueil** : écran détecté, mode actif (gros bouton), état (base GPU ✔, DWM ✔, HDR), dernier ΔE mesuré.
- **Assistant « Calibrer mon écran »** (5 étapes, textes simples, illustrations) : 1) sonde (brancher, poser, type d'écran WOLED/QD-OLED/LCD) 2) réglages écran conseillés 3) mesure (barre de progression, durée estimée) 4) calcul + aperçu des gains 5) appliquer + vérification auto.
- **Vérifier** : remesure rapide (gris + couleurs) → rapport.
- **Jeux** : liste, mode par jeu, test de latence intégré (PresentMon).
- **Avancé** : choix cible (Rec709/P3, gamma), taille LUT, amortissement, nombre d'itérations, import/export `.cube` `.nvbase` `.chc`.
- Tray : changer de mode/profil, on/off, raccourcis (garder Ctrl+Alt+…).
- Avertissements clairs : « +3 à 5 ms en jeu » sur le mode DWM seul ; « HDR : base GPU désactivée » ; vérification que la base est **vraiment appliquée** (piège vécu : case Clamped décochée → aucune correction sans s'en rendre compte → relire l'état NVAPI et l'afficher).

## 6. Étapes pour Claude Code (une par session, tester avant de passer à la suivante)
0. Organisation du dépôt, licences (GPL-3.0 + tiers : MinHook, NvAPIWrapper…, ArgyllCMS AGPL en externe, PresentMon MIT), compilation de `colordwm-fix` depuis la solution.
1. **Moteurs d'application unifiés** : chargement `.nvbase` dans `Core.Nvidia` ; `Core.Dwm` pilote `lutdwm.dll` directement (IPC) ; les 5 modes du §2 dont **DWM seul composition forcée** ; tray. Critère : PresentMon montre Independent Flip en mode Hybride et Composed: Flip en mode DWM seul ; aucune double correction.
2. **Mires + sonde + mesure** (Argyll) + import `.chc` + rapport. Critère : mêmes valeurs qu'HCFR à ±0,002 en x/y sur les gris.
3. **Vérification + boucle fermée gris/blanc** (méthode §3). Critère : reproduire v2 → v5 (gris ≈ 0,3, blanc D65 à la précision de la sonde).
4. **Génération LUT 3D** (profil Argyll + collink). Critère : ΔE ≈ LUT DisplayCAL actuelle (0,5).
5. **Optimiseur de base GPU + résidu** (portage C#). Critère : simulation = résultats de `simhw.py` ; base+résidu ≈ LUT (ΔE < 0,1 simulé).
6. **Assistant grand public**, localisation FR/EN, aide intégrée.
7. **Jeux + latence + HDR** (règles par jeu, PresentMon, bascule HDR propre).
8. **Distribution** : installeur, mises à jour, GitHub (README, captures, licences).

## 7. Pièges connus
- Pilotes NVIDIA R616+ : `SetColorSpaceConversion` → -104 ; contournement FlipNudge (voir `CLAUDE.md`).
- MPO : `OverlayTestMode=5` déjà posé ; l'avoir réactivé avec la DLL DWM a donné des fenêtres noires (Wallpaper Engine).
- Ne jamais tuer la DLL DWM brutalement (retirer proprement).
- OLED : bruit de mesure, dérive en chauffe, ABL → patches en fenêtre + APL constant + délai ; moyenner.
- Photos au téléphone : trompeuses sur WOLED (métamérisme), ne pas s'en servir pour juger.
- Clamp sRGB « EDID » de novideo : dominante verte sur ce WOLED → toujours une base mesurée.
- Lecture DDC/CI via le SDK LG : certains codes (0x73, 0xAD, 0xB7, 0xFC) font planter `LGMonitorDDCCISDK.dll` → ne pas scanner à l'aveugle.

## 8. Fichiers de référence dans ce dossier
- `inputs/LG_Rec709_Puissance_g24_v1.cube` (LUT DisplayCAL 65³ de référence), `inputs/*.icm/.ti3` (profil).
- `meilleur-des-2-mondes/` : `LG_base_optimisee_v2…v5.nvbase` (v5 = actuelle), `LG_base_optimisee_residuel.cube`, `outils/*.py`, `novideo_srgb-base/`.
- `colordwm-fix/` : moteur DWM + correctifs (`VALENTIN_FIX.md`).
- `lgtool/` : rétro-ingénierie LG (historique, impasses).
- `pm_megabonk_*.csv` : mesures de latence.
