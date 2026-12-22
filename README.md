# LutSwitch 2

Display calibration for Windows + NVIDIA with **zero in-game cost**: the correction goes through the GPU's hardware colour
pipeline (NVAPI: degamma → matrix → regamma), applied after composition, instead of a 3D LUT in DWM that makes games lose
Independent Flip. Probe measurement, closed-loop refinement, clean HDR switching, game mode, everything reversible.

*Français : [README.fr.md](README.fr.md). The app is in English and French (language picker at the top right of the window).*

![Home](docs/captures/en-0-accueil.png)

**Measured with a probe and checked in HCFR** (i1 Display Pro):

| Display | Greys ΔE00 avg / max | Colours ΔE00 avg / max |
|---|---|---|
| LG UltraGear OLED (WOLED) | 0.54 / 0.86 | primaries 0.39 / 0.55, ColorChecker 0.61 / 0.92 |
| Samsung Odyssey G60SD (QD-OLED) | 0.35 / 0.64 | 0.44 / 0.57 |

**3.1 – 3.9 ms** input-to-display latency in game with the correction active (native flip kept).
Details, HCFR captures and raw data (in French): [docs/RESULTATS.md](docs/RESULTATS.md).

## Modes (one click, reversible)

| Mode | Applied | In game |
|---|---|---|
| **Lowest latency** | GPU base only (NVAPI) | Independent Flip kept, 0 ms added |
| **Hybrid** | GPU base + **residual** LUT in DWM | desktop = full LUT, games in native flip |
| **DWM only** | full 3D LUT in DWM, forced composition | +3 to 5 ms, maximum accuracy everywhere |
| **Per-game rules** | Hybrid + forced composition for the games you tick | |
| **No correction** | everything neutral | comparison / troubleshooting |

Never a double correction (GPU base + full LUT). In HDR the driver refuses the hardware correction: LutSwitch neutralises
the base **before** turning HDR on, applies the desktop HDR LUT if you want it (built-in DWM engine), and puts the base back
when returning to SDR.

## Features

- **Calibration wizard** (probe through ArgyllCMS): the probe and the display are detected and the matching **CCSS / CCMX
  correction is downloaded** for your colorimeter; full profiling, 3D LUT, GPU base, then grey and white refinement measured
  through the real card, step by step (each grey step must be within tolerance, not just the average).
- **Final check in every mode**: the same patches measured through each mode's real path (full-screen flip like a game for
  Lowest latency, DWM-composed desktop window for Hybrid / DWM only), with an automatic correction kept only if it improves.
- **OLED-friendly patches**: black background (avoids ABL), measurement window, extra readings in the shadows, adaptive
  readings (stop as soon as two readings agree).
- **Per display**: every monitor gets its own correction (GPU base, Hybrid, DWM LUT for the desktop or for composed games,
  or none); the wizard works on any display. Instant switching (hot reload of the LUTs in the DWM engine).
- **Calibrations tab**: history, « Use » to go back to any previous one, « Refine greys (probe) », « Correct GPU base
  (probe) », « Greys from another… » (keep the colours of a LUT, take the greys of another correction).
- **Driven display** (Advanced tab): shadow smoothing against banding (copy of the base, original untouched), NVIDIA
  dithering (original state restored on demand), desktop HDR LUT.
- **Games**: exe list, SDR profile per game, PresentMon latency test (Independent Flip or composed).
- **Hotkeys**: Ctrl+Alt+1…5 (profiles), Ctrl+Alt+0 (next), Ctrl+Alt+F11 (game mode).
- **Restore everything**: neutral NVIDIA pipeline, DWM engine removed, original dithering, DwmLutGUI restarted if it was running.

## Installation

Requirements: Windows 10/11 x64. Nothing else to install: the package contains the .NET runtime, the DWM engine (C++
runtime included), [ArgyllCMS](https://www.argyllcms.com/) 3.5.0 for the probe (AGPL, unmodified) and
[PresentMon](https://github.com/GameTechDev/PresentMon) 2.6.0 for the latency test (MIT). An NVIDIA GPU is needed for the
GPU base; other displays are corrected by the DWM engine.

1. Download `LutSwitch-<version>-win-x64.zip` from [Releases](https://github.com/wartechnology/LutSwitch/releases) and unzip it.
2. Double-click `Installer LutSwitch.cmd` (installs into `%ProgramFiles%\LutSwitch` with a Start menu shortcut; an existing
   configuration is kept). You can also run `LutSwitch.exe` straight from the unzipped folder.
3. Start LutSwitch (administrator rights are requested: NVAPI and DWM engine).

Uninstall: in LutSwitch, *Restore everything…* then *Quit*; then Windows Settings → Installed apps → LutSwitch (asks for
confirmation; profiles and measurements are kept unless you ask).

Updates: Advanced tab → *Check for updates*. Nothing is downloaded automatically: the page of the new version opens.

## Reversibility

On first launch the state of every display (NVIDIA pipeline, colour mode, dithering) is saved to
`sauvegarde\etat-initial.json`. LutSwitch never writes to the monitor's firmware and never deletes anything without
confirmation. Registry: the installer adds one key, the "Installed apps" entry, removed when uninstalling. Every setting is an option that can be put back to its original state.

## Known limits

- Drivers R616+: `SetColorSpaceConversion` returns -104; worked around with a temporary flip-swapchain window.
- Some cards (e.g. RTX 3080) ignore the regamma table they are sent: LutSwitch detects it while measuring through the card
  and switches to a portable base (greys carried by the degamma).
- The DWM engine stays loaded without a LUT when no display needs it any more (hot reload); quitting LutSwitch or
  *Restore everything* removes it, the DLL possibly staying inactive until the next sign-in. An engine update therefore
  needs a sign-out / sign-in.
- Displays whose position DWM does not report: their DWM LUT is not applied (diagnostics in `C:\DWMLOG\dwm.log`).
- The NVIDIA hardware correction only exists in SDR; in HDR only the desktop DWM LUT corrects.
- Tested on RTX 5080 and RTX 3080 with LG UltraGear OLED, Samsung Odyssey G60SD and Samsung C49HG90: feedback welcome.

## Building

Visual Studio 2022 (C++ desktop, v143) + .NET 8 SDK.

```powershell
.\build.ps1              # native DWM engine + C# + tests (no hardware access)
.\build.ps1 -Publish     # + dist\ (LutSwitch.exe, lutswitch_dwm.dll)
.\installer\package.ps1  # release\LutSwitch-<version>-win-x64.zip + .sha256
```

Command-line tool for development: `src\LutSwitch.Cli` (`lutswitch-cli state`, `verify`, `loop`, `steps`, `smooth`,
`dither`…). Commands that touch the hardware require `--yes`.

## License

GPL-3.0 (see `LICENSE`). Third-party components and their licences: `THIRD_PARTY_NOTICES.md`.
