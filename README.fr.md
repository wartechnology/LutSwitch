# LutSwitch 2

Calibration d'écran pour Windows + NVIDIA **sans coût en jeu** : la correction passe par le pipeline couleur matériel du GPU
(NVAPI : degamma → matrice → regamma), appliqué après la composition, au lieu d'une LUT dans DWM qui fait perdre
l'Independent Flip aux jeux. Mesure à la sonde, boucle fermée, bascule HDR propre, mode jeu, tout réversible.

*English: [README.md](README.md). Interface en français et en anglais (choix en haut à droite de la fenêtre).*

![Accueil](docs/captures/fr-0-accueil.png)

**Mesuré à la sonde** (OLED LG, i1 Display) : gris ΔE00 moyen **0,23** après calibration complète, couleurs 1,10 ;
**3,1 – 3,9 ms** de latence en jeu avec la correction active (flip natif conservé). Détails, captures HCFR et bruts : [docs/RESULTATS.md](docs/RESULTATS.md).

## Modes (un clic, réversibles)

| Mode | Appliqué | En jeu |
|---|---|---|
| **Latence minimale** | base GPU seule (NVAPI) | Independent Flip conservé, 0 ms ajoutée |
| **Hybride** | base GPU + LUT **résiduelle** dans DWM | bureau = LUT complète, jeux en flip natif |
| **DWM seul** | LUT 3D complète dans DWM, composition forcée | +3 à 5 ms, précision maximale partout |
| **Règles par jeu** | Hybride + composition forcée pour les jeux cochés | |
| **Aucune correction** | tout neutre | comparaison / dépannage |

Jamais de double correction (base GPU + LUT complète). En HDR, le pilote refuse la correction matérielle : LutSwitch
neutralise la base **avant** d'allumer le HDR, applique si tu le veux la LUT HDR du bureau (moteur DWM intégré), et
réapplique la base au retour en SDR.

## Fonctions

- **Assistant de calibration** (sonde via ArgyllCMS) : mesure, vérification ΔE2000, boucle fermée gris/blanc (s'arrête seule
  quand le gain tombe sous le bruit de mesure), génération de LUT 3D, optimisation de la base GPU + résidu.
- **Mires OLED** : fond noir (évite l'ABL), fenêtre de mesure, sonde en session (10 gris ≈ 45 s).
- **Écran piloté** (onglet Avancé) : lissage des ombres contre le banding (copie de la base, original intact), tramage
  NVIDIA (état d'origine restauré à la demande), LUT HDR du bureau.
- **Correction par écran** (onglet Avancé, ou menu du tray → *Autres écrans*) : pour chaque autre écran, au choix
  *aucune*, *LUT DWM bureau seulement*, *LUT DWM jeux composés*, *suivre DwmLutGUI* ; sur un écran NVIDIA en plus
  *Base GPU (latence minimale)* et *Hybride*. « Calculer la base… » produit la base GPU d'un écran à partir de son
  profil et de sa LUT. Changement instantané (rechargement à chaud des LUT dans le moteur DWM).
- **Assistant sur n'importe quel écran** : profilage, LUT et base GPU sans DisplayCAL ; **corrections de sonde en
  ligne** (base DisplayCAL : sonde et écran détectés, recherche, filtre, import direct en `%APPDATA%\ArgyllCMS`).
- **Jeux** : liste d'exe, profil SDR par jeu, test de latence PresentMon (Independent Flip ou composé).
- **Raccourcis** : Ctrl+Alt+1…5 (profils), Ctrl+Alt+0 (suivant), Ctrl+Alt+F11 (mode jeu).
- **Tout restaurer** : pipeline NVIDIA neutre, moteur DWM retiré, tramage d'origine, DwmLutGUI relancé s'il tournait.

## Installation

Prérequis : Windows 10/11 x64. Rien d'autre à installer : le paquet contient le runtime .NET, le moteur DWM (runtime C++
intégré), [ArgyllCMS](https://www.argyllcms.com/) 3.5.0 pour la sonde (AGPL, non modifié) et
[PresentMon](https://github.com/GameTechDev/PresentMon) 2.6.0 pour le test de latence (MIT). GPU NVIDIA pour la base GPU ;
les autres écrans sont corrigés par le moteur DWM.

1. Décompresser `LutSwitch-<version>-win-x64.zip`.
2. Double-clic sur `Installer LutSwitch.cmd` (installe dans `%ProgramFiles%\LutSwitch`, raccourci du menu Démarrer ;
   la configuration existante est conservée).
3. Lancer LutSwitch (droits administrateur demandés : NVAPI et moteur DWM).

Désinstallation : dans LutSwitch, *Tout restaurer…* puis *Quitter* ; ensuite Paramètres Windows → Applications
installées → LutSwitch (demande confirmation ; profils et mesures gardés sauf demande).

Mises à jour : onglet Avancé → renseigner le dépôt GitHub (`propriétaire/nom`) → *Vérifier les mises à jour*. Rien n'est
téléchargé automatiquement : la page de la nouvelle version s'ouvre.

## Réversibilité

Au premier lancement, l'état de chaque écran (pipeline NVIDIA, mode couleur, tramage) est sauvegardé dans
`sauvegarde\etat-initial.json`. LutSwitch n'écrit jamais dans le firmware de l'écran et ne supprime rien sans
confirmation. Registre : l'installation ajoute une seule clé, l'entrée « Applications installées », retirée à la désinstallation. Chaque réglage est une option qu'on peut remettre à l'état d'origine.

## Limites connues

- Pilotes R616+ : `SetColorSpaceConversion` renvoie -104 ; contourné par une fenêtre swapchain flip temporaire.
- Le moteur DWM reste chargé sans LUT quand plus aucun écran n'en a besoin (rechargement à chaud) ; quitter LutSwitch ou
  *Tout restaurer* le retirent, la DLL pouvant rester inactive jusqu'à la prochaine ouverture de session. Une mise à jour
  du moteur demande donc une déconnexion/reconnexion.
- Écrans dont DWM ne donne pas la position : leur LUT DWM ne s'applique pas (diagnostic dans `C:\DWMLOG\dwm.log`).
- La correction matérielle NVIDIA n'existe qu'en SDR ; en HDR, seule la LUT DWM du bureau corrige.
- Testé sur une configuration (RTX 5080, LG UltraGear OLED) : retours bienvenus.

## Compiler

Visual Studio 2022 (C++ desktop, v143) + SDK .NET 8.

```powershell
.\build.ps1              # moteur DWM natif + C# + tests (aucun accès au matériel)
.\build.ps1 -Publish     # + dist\ (LutSwitch.exe, lutswitch_dwm.dll)
.\installer\package.ps1  # release\LutSwitch-<version>-win-x64.zip + .sha256
```

Outil en ligne de commande pour le développement : `src\LutSwitch.Cli` (`lutswitch-cli state`, `verify`, `loop`,
`steps`, `smooth`, `dither`…). Les commandes qui touchent au matériel demandent `--yes`.

## Licence

GPL-3.0 (voir `LICENSE`). Composants tiers et leurs licences : `THIRD_PARTY_NOTICES.md`.
