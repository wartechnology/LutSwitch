# Tests à faire avec Valentin (sonde / yeux / système réel)

Rien de ce qui suit n'a été exécuté sur le vrai système pendant la nuit (règle : pas d'injection DWM, pas de NVAPI, pas de registre, pas de kill).
Ordre conseillé : du moins risqué au plus risqué. Avant tout : `.\build.ps1 -Publish` puis lancer `dist\LutSwitch.exe`.

## Étape 1 — moteurs d'application
1. **Lecture seule** : `dist\lutswitch-cli.exe state` et `lutswitch-cli dwm-status` → l'écran LG est trouvé, le pipe ne répond pas (moteur non chargé).
2. **Base GPU .nvbase (NVAPI)** : `lutswitch-cli apply-base meilleur-des-2-mondes\LG_base_optimisee_v5.nvbase --yes` (écran en SDR, novideo_srgb fermé).
   - attendu : « OK : base active, matrice relue identique » ; image identique à novideo_srgb valentin-base avec la v5.
   - puis `lutswitch-cli neutral`.
3. **Moteur DWM intégré** (première injection de `lutswitch_dwm.dll`, DwmLutGUI coupé automatiquement) :
   - tray → Mode → **DWM seul** (confirmer la boîte). Attendu : LUT complète sur le bureau, `lutswitch-cli dwm-status` → `composition FORCÉE`, journal `C:\DWMLOG\dwm.log` contient « LutSwitch IPC: pipe … pret ».
   - PresentMon sur un jeu fenêtré sans bordure : **Composed: Flip**.
4. tray → Mode → **Hybride** : la DLL est ré-injectée avec le résidu (si un résidu est configuré, étape 5), base GPU appliquée.
   - PresentMon : **Hardware: Independent Flip** ; aucune double correction (gris identiques à la LUT seule à l'œil, puis à la sonde à l'étape 3).
5. tray → Mode → **Règles par jeu** + cocher « Composition forcée pendant ce jeu » sur Megabonk : lancer le jeu → PresentMon **Composed: Flip** pendant le jeu, **Independent Flip** pour un jeu non coché ; `dwm-status` change sans ré-injection (pas de gel d'~1 s).
6. tray → Mode → **Latence minimale** : la DLL est retirée de DWM (`dwm-status` : non chargée), base GPU seule.
7. tray → Mode → **Aucune correction** puis **LutSwitch 1** : tout neutre, DwmLutGUI peut être relancé à la main.
8. **Tout restaurer** : retire aussi `lutswitch_dwm.dll` ; vérifier `dwm-status`.
9. Autres écrans (C49, Elgato) : leurs LUT DwmLutGUI sont reprises par le moteur intégré (option `dwmEngine.keepOtherMonitorsFromDwmLutGui`). Vérifier à l'œil qu'ils restent corrigés.
10. Veille / changement de fréquence / rebranchement : la base est réappliquée (relecture NVAPI) ; le moteur DWM tient (sinon le noter).

## Étape 2 — mires, sonde, mesure
Prérequis : sonde i1Display Pro branchée, fichier de correction WOLED `.ccss` (celui utilisé par DisplayCAL : « LG 27GX790A-B Gamer1 WG (i1 Pro 2).ccss », introuvable sur le disque pendant la nuit — l'indiquer avec `--ccss`). Écran en Gamer 1, chauffé 30 min. Base GPU neutre et DWM LUT coupé pour une mesure « native ».
1. **spotread seul** (sonde posée sur un blanc quelconque) : `spotread -e -O -c1 -yr -X <ccss>` dans le dossier bin d'Argyll → vérifier qu'il mesure **sans attendre de touche** et affiche « Result is XYZ: … ». Si `-O` attend une touche, me le dire (il faudra piloter spotread en interactif).
2. **Fenêtre de mires** : `lutswitch-cli measure --plan grays10 --display \\.\DISPLAYn --ccss <ccss> --settle 1000 --readings 3 --yes` (remplacer n par le numéro GDI du LG, voir `lutswitch-cli state`). Vérifier : la fenêtre couvre tout le LG, mire centrée de 10 % de surface, fond gris (APL 18 %), aucun scintillement ; elle disparaît à la fin.
3. **Critère étape 2** : refaire la même échelle de gris 10 pas avec HCFR (même séance, mêmes réglages) → `lutswitch-cli chc <fichier.chc>` ; comparer les xy des gris : écart attendu ≤ 0,002 (et Y à ~1–3 % près).
4. 10 bits : sur une mire de gris 50 %, vérifier avec le menu OSD/infos NVIDIA que le format de sortie reste 10 bits (sinon les mires passent en 8 bits, sans gravité).
5. Profilage (étape 4) : `targen` (fait par le logiciel) puis `dispread -v -d1 -c1 -yr -P0.5,0.5,1 -F -Iw -X <ccss> prof` — à lancer seulement à l'étape 4.

## Étape 3 — vérification + boucle fermée
1. **Vérification** : `lutswitch-cli verify meilleur-des-2-mondes\LG_base_optimisee_v5.nvbase --ccss <ccss> --yes` → n'applique rien, relit NVAPI (doit dire « base GPU active et conforme » si la v5 est appliquée, sinon « NEUTRE »), mesure gris 21 pas + prim./sec., rapport `verification-*.md`. Comparer aux chiffres HCFR de la v5 (gris ≈ 0,31 / 0,96).
2. **Boucle réelle** (≈ 15–25 min, écran chaud) : `lutswitch-cli loop meilleur-des-2-mondes\LG_base_optimisee_v2.nvbase --ccss <ccss> --yes`
   - 1re phase : base neutre, gris + R/G/B natifs (étalon modèle↔sonde, primaires natives réelles), puis v2 réappliquée.
   - itérations : appliquer → relire NVAPI → mesurer gris 10 pas (3 lectures) → corriger gris (70 %) puis blanc (smoothstep 90 %).
   - Attendu (critère étape 3) : gris ≈ 0,3, blanc D65 à ±0,001–0,002, arrêt automatique « gain < bruit » en 3–5 itérations ; base écrite à côté de la v2 (`…_boucle-<date>.nvbase` + `.md`).
   - Comparer à la v5 « à la main » (vérification du point 1). Si le blanc oscille : noter la sensibilité affichée et me la donner.
3. En cas de doute : `lutswitch-cli neutral` remet le pipeline à neutre ; « Tout restaurer » dans le tray aussi.

## Étape 4 — LUT 3D
1. **Profilage natif** (~20–25 min pour 1000 patchs) : `lutswitch-cli neutral`, couper DwmLutGUI, puis `lutswitch-cli profile --ccss <ccss> --yes`. Vérifier : dispread démarre **sans attendre de touche** (mode `ARGYLL_NOT_INTERACTIVE` — si ça bloque, me le dire), ses mires s'affichent sur le LG (sinon changer `--argyll-display`), le profil est créé (colprof affiche « peak err / avg err » : attendu ≈ 1 / 0,3 comme le profil actuel).
2. **Comparaison** : `lutswitch-cli lut-eval inputs\LG_Rec709_Puissance_g24_v1.cube profilage-…\lg_Rec709_g2.4.cube` (simulation) ; puis charger la nouvelle LUT dans le mode « DWM seul » et la vérifier à la sonde (`verify`, ou HCFR) — critère : ΔE gris ≈ 0,5 ou mieux, comme la LUT DisplayCAL (simulation : DisplayCAL 0,44 / LutSwitch 0,10).
3. **Moteur DWM** : une LUT générée par Argyll (espace en début de ligne) doit être acceptée par `lutswitch_dwm.dll` (correctif du parseur + copie normalisée). Vérifier `C:\DWMLOG\dwm.log` : pas de « LUT could not be parsed ».

## Étape 5 — base GPU optimisée + résidu
Tout est calculé hors système (fichiers). Simulation : la base d'origine `LG_base_optimisee.nvbase` redonne exactement les chiffres du LISEZMOI (jeu cube 1,06, gris 0,15, prim./sec. 1,29 ; bureau 0,03 / max 0,50). Une base recalculée par LutSwitch (`lutswitch-cli optimize`, ~1 min 10) donne : jeu cube 1,05, gris 0,15, prim./sec. 1,26 ; bureau 0,03 / max 0,78.
1. **Comparer à la sonde** la base recalculée par LutSwitch et la v5 : `lutswitch-cli optimize --out profiles\LG_base_lutswitch.nvbase` puis `lutswitch-cli verify profiles\LG_base_lutswitch.nvbase --ccss <ccss> --yes` (après l'avoir appliquée en mode Hybride, voir étape 1 point 3). Attendu : gris proches de la base d'origine avant boucle (≈ 0,9 mesuré sur la v2), donc la passer ensuite dans la **boucle fermée** (étape 3) — la boucle corrige ce que le profil ne voit pas.
2. **Résidu automatique** : en mode Hybride, si un profil a une base `.nvbase` + une LUT complète mais pas de résidu, LutSwitch calcule le résidu (`profiles\LutSwitch <profil> residuel.cube`, 0,4 s). Vérifier à l'œil sur le bureau (dégradés gris et couleurs) : pas de banding nouveau, pas de dominante ; à la sonde, bureau ≈ LUT DWM seule (ΔE < 0,3 entre les deux).
3. **À l'œil en jeu** : mode Hybride, un jeu SDR en Independent Flip (vérifier avec PresentMon que `PresentMode` = Hardware: Independent Flip) — les couleurs doivent être celles de la base seule (très proches de la LUT, sauf couleurs saturées : prim./sec. ~1,3 ΔE).
## Étape 6 — fenêtre, assistant, FR/EN
Captures générées hors système (écran simulé) : `docs/captures/fr-*.png` et `en-*.png`.
1. **Ouverture** : double-clic sur l'icône du tray (ou menu « Ouvrir LutSwitch… »). Vérifier : la fenêtre s'ouvre, l'accueil montre le LG, le mode actif, « Base GPU ✔ appliquée et relue » en mode Hybride, la ligne DWM ; fermer la fenêtre ne quitte pas LutSwitch ; la saisie clavier fonctionne dans les champs (interop WinForms/WPF).
2. **Changement de mode** depuis l'accueil : mêmes effets que le menu tray (confirmation pour le moteur DWM, avertissement +3 à 5 ms en DWM seul).
3. **Piège « base non appliquée »** : mettre le mode Hybride, puis `lutswitch-cli neutral` dans un terminal → l'accueil doit passer en rouge « ⚠ Base GPU NON appliquée » (après la prochaine relecture, ~2 s) puis redevenir vert quand le tray réapplique.
4. **Assistant — Affiner** (≈ 7 min, sonde posée) : onglet « Calibrer mon écran », étapes 1-2, puis « Lancer la mesure ». Vérifier : la fenêtre de mires s'ouvre sur le LG, le moteur DWM est retiré pendant la mesure (le bureau perd le résidu), le tray ne réapplique rien pendant la mesure, la barre de progression avance ; étape 4 : tableau avant/après avec la ligne « Gris (sonde) » ; étape 5 : « Appliquer et vérifier » → message « Terminé : gris …, couleurs … » ; ensuite le mode revient (résidu recalculé pour la nouvelle base). Fichiers dans `profiles\calibration-<date>\` (base.nvbase, residuel.cube, boucle.md, verification.md).
5. **Assistant — Complet** (≈ 33 min) : vérifier d'abord le numéro d'écran Argyll (`calibration.argyllDisplay`, défaut 1 : `dispwin -?` liste les écrans) ; dispread doit afficher ses mires sur le LG sans attendre de touche.
6. **Annuler** pendant la mesure : la base précédente doit être remise (relecture verte sur l'accueil).
7. **Vérifier** (onglet) : ne neutralise rien. ⚠ À observer : la fenêtre de mires est-elle composée par DWM (le résidu s'applique) ou en Independent Flip (base seule) ? PresentMon sur LutSwitch.exe pendant une vérification le dit ; le noter.
8. **Langue** : Avancé → Langue → English, Enregistrer, fermer/rouvrir la fenêtre (et le tray pour le menu) → tout en anglais.

## Étape 7 — jeux, latence, HDR
1. **PresentMon** : renseigner `gameMode.presentMonPath` (un PresentMon-2.6.0-x64.exe existe dans un dossier HYDRA de Documents ; préférer une copie officielle dans `tools\`). Onglet Jeux → ▶ sur Megabonk lancé. Vérifier que les arguments `--process_name … --output_file … --timed 20 --terminate_after_timed --no_console_stats --session_name … --stop_existing_session` sont acceptés par la 2.6 et qu'un CSV sort dans `profiles\latence\`.
2. **Critère étape 1/7** : mode Hybride → « Independent Flip », ~4,5 ms (p99 ~6,1) ; mode DWM seul → « Composed: Flip », ~7,4 ms (p99 ~10,1). Le parseur reproduit exactement ces chiffres sur `pm_megabonk_*.csv`.
3. **HDR propre** : la séquence `HdrSwitch` (neutraliser → relire → allumer HDR → LUT HDR ; retour : éteindre → réappliquer) est codée et testée en simulation, mais **pas encore branchée** sur le tray en modes LutSwitch 2 (le mode LutSwitch 1 fait déjà « neutre avant HDR » via Ctrl+Alt+5).

## Ajouté le 10/12/2026
- PresentMon : jeu plein écran sur le LG pendant qu'une LUT DWM est active sur un autre écran (C49) en composition native → le LG doit rester en Independent Flip.
- Lissage des ombres « Moyen » (base 709 g2.4) : vérification sonde des gris 1-25 %, et confirmation visuelle du banding (amélioré à l'œil le 10/12).
- Test instable : Step6WizardTests.Assistant_annule_remet_la_base_precedente (annulation via Progress asynchrone, 1 échec sur 4).
- DWM : E_NOINTERFACE à dllmain.cpp:1728 (GetDevice) et retrait laissant le module mappé (« module toujours chargé »).
