# Composants tiers / Third-party components

LutSwitch est distribué sous **GPL-3.0** (voir `LICENSE`). Il contient ou pilote les composants suivants.
LutSwitch is distributed under **GPL-3.0** (see `LICENSE`). It contains or drives the following components.

| Composant | Licence | Utilisation dans LutSwitch |
|---|---|---|
| **colordwm** / dwm_lut (ledoge → sadlywoke/colordwm, correctif « valentin-fix ») | GPL-3.0 | Moteur LUT 3D dans DWM : `native/lutdwm` (code recopié et modifié : IPC par pipe nommé, nom de DLL `lutswitch_dwm.dll`, dossier `%ProgramData%\LutSwitch\dwm`). L'injecteur C# (`Core.Dwm.DwmInjector`) est un portage de `DwmLutGUI/Injector.cs`. |
| **MinHook** (Tsuda Kageyu) + Hacker Disassembler Engine (Vyacheslav Patkov) | BSD-2-Clause | Lié statiquement dans `lutswitch_dwm.dll` (via vcpkg). Texte complet : `native/lutdwm/LICENSE-THIRD-PARTY`. |
| **novideo_srgb** (ledoge) + patch « valentin-base » | GPL-3.0 | Logique du pipeline NVIDIA (degamma → matrice → regamma, IDs NVAPI, optimisation 8 bits de la degamma), réécrite en C# dans `Core.Nvidia`. |
| **msovideo_srgb** | GPL-3.0 | Idée du contournement -104 (fenêtre swapchain flip) reprise dans `FlipNudge`. |
| **ArgyllCMS 3.5.0** (Graeme Gill) | AGPL-3.0 | **Livré dans le paquet, non modifié** : `tools\argyll\bin` (`spotread`, `dispread`, `dispcal`, `dispwin`, `targen`, `colprof`, `collink`), programmes séparés lancés en processus externes. Licence : `tools\argyll\License.txt` ; code source correspondant : https://www.argyllcms.com/ (archive `Argyll_V3.5.0_src.zip`), voir `tools\argyll\SOURCE.txt`. |
| **PresentMon 2.6.0** (Intel / GameTechDev) | MIT | **Livré dans le paquet, non modifié** : `tools\PresentMon-2.6.0-x64.exe`, console lancée pour mesurer le mode de présentation (Independent Flip / Composed) et la latence. Licence : `tools\PresentMon-LICENSE.txt`. |
| **.NET 8** (Microsoft) | MIT | Runtime inclus dans `LutSwitch.exe` (publication autonome). |
| NVAPI (NVIDIA) | propriétaire (pilote) | Appel des fonctions du pilote installé (`nvapi64.dll`) ; rien n'est redistribué. |

Aucun code du SDK LG (`LGMonitorDDCCISDK.dll` etc.) n'est inclus ni redistribué : LutSwitch n'écrit jamais dans le firmware de l'écran.
No LG SDK code is included or redistributed: LutSwitch never writes to the monitor firmware.
