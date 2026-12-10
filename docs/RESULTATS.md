# Résultats mesurés

Toutes les mesures sont réelles, faites le 10 décembre 2026 sur un **LG ULTRAGEAR+ 27GX790A (OLED)** avec une sonde
**X-Rite i1 Display** (ArgyllCMS), RTX 5080, pilote NVIDIA 621.47, Windows 11. Cible : Rec709, gamma 2,4, blanc D65, ≈ 410 cd/m².
Les fichiers bruts (`.ti3`, rapports `.md`, journaux) sont dans [`mesures-sonde/`](../mesures-sonde) et [`resultats/`](resultats).

## 1. Calibration complète par LutSwitch, sans autre logiciel

Assistant « Calibration complète » : profil de l'écran (≈ 1000 mires), LUT 3D, base GPU optimisée, puis gris et blanc
réglés à la sonde. Vérification indépendante à la fin (mires différentes de celles du calcul) :

| Mode | Gris 10–100 % ΔE00 moy. / max | Primaires + secondaires ΔE00 moy. / max |
|---|---|---|
| Latence minimale (base GPU seule, 0 ms ajoutée) | 0,39 / 1,61 | 1,10 / 1,55 |

Réglage des gris et du blanc à la sonde (LUT 3D), extrait de [`affinage-gris-sonde.md`](resultats/affinage-gris-sonde.md) :

| Passe | Gris + blanc ΔE00 moy. / max | Blanc xy | ΔE blanc |
|---|---|---|---|
| Avant | 0,39 / 1,16 | 0,3114 ; 0,3291 | 1,16 |
| 1 | 0,25 / 0,53 | 0,3120 ; 0,3287 | 0,40 |
| 2 | **0,23 / 0,51** | 0,3120 ; 0,3287 | 0,40 |

Rapport complet : [`verification-calibration-complete.md`](resultats/verification-calibration-complete.md).

### Gamma vu par HCFR

Avant le réglage des gris : la LUT 3D seule (comme une LUT Argyll/collink sans étape de calibration des gris) remonte
vers 2,5 en haut de l'échelle.

![Gamma avant affinage](resultats/hcfr-gamma-avant-affinage.png)

Après le réglage des gris à la sonde : gamma plat sur toute l'échelle. Cette capture précède la correction du blanc
ajoutée ensuite (ΔE blanc 2,1 ici, 0,40 depuis, voir le tableau ci-dessus).

![HCFR après affinage des gris](resultats/hcfr-apres-affinage-gris.png)

## 2. Moteur LUT 3D DWM intégré

Une LUT 3D faite avec DisplayCAL, appliquée par le moteur DWM de LutSwitch (à la place de DwmLutGUI) :
ΔE00 moyen 0,56, max 1,07 sur primaires, secondaires et blanc, gamma plat.

![HCFR moteur DWM](resultats/hcfr-moteur-dwm-lut-displaycal.png)

## 3. Latence en jeu (PresentMon)

Jeu en fenêtré sans bordure (Megabonk), latence entrée → affichage :

| Mode | Présentation | Latence |
|---|---|---|
| Latence minimale / Hybride | Hardware: Independent Flip | **3,1 – 3,9 ms** |
| DWM seul (composition forcée) | Composed: Flip | 8,2 ms |

La correction par le pipeline matériel NVIDIA (base GPU) est appliquée après la composition : le jeu garde le flip
natif, donc aucune latence ajoutée.

## Limites honnêtes

- Une seule dalle mesurée (OLED LG), une seule sonde ; les chiffres dépendent de l'écran et de la sonde.
- La base GPU (matrice 3×3 + courbes 1D) ne peut pas corriger toutes les non-linéarités des couleurs saturées :
  c'est pour cela que le mode Hybride ajoute un résidu en LUT 3D sur le bureau.
- Pas de correction dans les jeux HDR (le pilote NVIDIA la refuse en HDR).
