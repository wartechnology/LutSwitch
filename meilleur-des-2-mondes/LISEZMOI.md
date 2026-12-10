# Le meilleur des 2 mondes : base GPU optimisée + résiduel colordwm

## Principe
- **Base dans la carte graphique** (novideo_srgb modifié, fichier `LG_base_optimisee.nvbase`) :
  courbes 1D par canal → matrice 3×3 → courbes 1D par canal, **optimisées directement contre ta LUT 3D**
  `LG_Rec709_Puissance_g24_v1.cube`. Elle s'applique à TOUT (Independent Flip, MPO, jeux plein écran), sans latence.
- **Résiduel dans colordwm** (`LG_base_optimisee_residuel.cube`) : appliqué seulement sur ce que DWM compose
  (bureau, navigateur, fenêtres). Base + résiduel = ta LUT 3D actuelle.
- colordwm ne force plus la composition : les jeux restent en Independent Flip, le MPO est réactivé.

## Résultats simulés (profil ULTRAGEAR+ #1 2026-11-24, ΔE2000 par rapport à ta LUT 3D)
| | novideo_srgb standard | base optimisée |
|---|---|---|
| Jeux – gris | 0,91 | **0,15** |
| Jeux – primaires/secondaires 100/75/50 % | 1,95 | **1,28** |
| Jeux – couleurs peu saturées (C* < 5) | 1,14 | **0,58** |
| Jeux – tout le cube (moyenne) | 1,62 | **1,06** |
| Bureau (base + résiduel) | 0,29 (max 4,1) | **0,03 (max 0,5)** |

## Fichiers
- `LG_base_optimisee.nvbase` : à charger dans novideo_srgb modifié (Advanced → Browse).
- `LG_base_optimisee_residuel.cube` : à mettre dans DwmLutGUI (SDR) à la place de ta LUT.
- `novideo_srgb-base/` : source de novideo_srgb + patch « valentin-base » (lecture des .nvbase).
- `0001-valentin-base-...patch` : le même patch, seul.
- `outils/` : scripts Python qui ont produit la base (pour recalculer après une nouvelle calibration).

## Retour en arrière
1. novideo_srgb : décocher Clamp.
2. DwmLutGUI : remettre `LG_Rec709_Puissance_g24_v1.cube`, Apply.
3. Optionnel : renommer `C:\ProgramData\colordwm\force_composition.off` en `.on` pour reforcer la composition.

## Recalculer après une nouvelle calibration (DisplayCAL)
Dans `outils/`, adapter `ICC` et `CUBE` en haut de `model.py`, puis :
```
FREEZE_O=1 WG=1 python3 t_gray.py <départ.npy> 0 etape1.npy 1500
FREEZE_O=1 WG=1 python3 t_gray.py etape1.npy 30000 final.npy 900
python3 make_nvbase.py final.npy . LG_base_optimisee
python3 simhw.py LG_base_optimisee.nvbase LG_base_optimisee_residuel.cube
```
(`th_final.npy` = paramètres actuels, utilisables comme point de départ.)
