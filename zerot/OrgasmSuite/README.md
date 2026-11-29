# OrgasmSuite

One BepInEx plugin (`ZeroT.OrgasmSuite.dll`) that carries the original VaM scripts and puts them on every Person atom:

| Script | Role |
|---|---|
| `CheesyFX.BodyLanguage_Lite` + `ArousalHUD` | the "Lite" arousal engine and its HUD |
| `CheesyFX.BodyLanguage` (full) + `ZeroT.StimulationHUD` | the full engine and its HUD (BodyLanguage keeps a static singleton: one Person at a time) |
| `Foost.SexyFluids` | fluid emitters (nipples / squirt for women, penis for men) |
| `ZeroT.FluidBridge` (v28) | listens to Lite or BodyLanguage, starts SexyFluids, wet clothes, orgasm wardrobe, **AutoTremble** and **ZajeShuffle** on every orgasm |
| `DBP.AutoTremble` | tremble on the Person it is added to; the default preset (`Saves/PluginPresets/AutoTremble/AutoTremblePreset.json`) is applied with its target replaced by that Person |
| `ZeroT.ZajeShuffle` | one instance on CoreControl; FluidBridge fires its `Shuffle` action |

The window (same chassis as the other plugins: `S- S+ - x`, resize arrow, DPI scale, collapsed bar, saved layout) switches each Person between **Lite** and **BodyLanguage** and turns Suite / Fluids / AutoTremble / HUD on and off; ZajeShuffle is session wide. A script already on a Person (a scene's own `.var` plugin, even one that is still compiling) is left alone and not duplicated. Choices are saved per Person in `Saves/PluginData/ZeroT/OrgasmSuite/people.tsv`.

## Build

The scripts are **not stored in git**: `prepare_scripts.py` reads them from your own `.var` files (`AddonPackages/keep`), applies the anchored patches (each anchor is asserted), compiles every script set with Roslyn against VaM's own DLLs (target net35, so the compiler emits none of the newer runtime attributes VaM's Mono cannot load) and packs the **assemblies** (plus the SexyFluids shader bundle and shipped presets) into `build/OrgasmSuite.scripts.bin`, which the project embeds. Eight assemblies: BodyLanguage Lite, Arousal HUD, BodyLanguage, Stimulation HUD, SexyFluids, FluidBridge, AutoTremble, ZajeShuffle.

Why assemblies and not loose `.cslist` source: the first build attached loose scripts and VaM (with LeanCore's plugin compile cache) crashed inside Mono reflection (`mono_method_body_get_object`) right after the first attach, on every scene load. Precompiled plugin DLLs are the path the other standalone plugins use, and VaM's script compiler / cache is not involved.

    python zerot/tools/vamdev.py test orgasmsuite     # builds, compiles every script set, runs the scenarios + UI check
    python zerot/tools/vamdev.py deploy orgasmsuite

Patches: SexyFluids' shader bundle gets a fixed file name; FluidBridge gets the orgasm hooks, per-Person settings files and a gender check; AutoTremble gets "Target Self" and the default-preset load.

## Switching the whole suite off

`Suite.Active` (the HUD Dock's ON / OFF button for the Orgasm Suite) is a real off switch: with it off every suite script is removed from the Persons and from CoreControl (one per scan, like attaching) and nothing is attached; each Person's choices are kept and come back when it is switched on again. The window shows **Switched off: turn on** while it is off.

## Auto-add on scene load

The window has an **Auto-add on scene load** switch (config `Suite.AutoAddOnLoad`, default off). Off: when a scene loads (and for Persons added later) nothing is attached; the window shows **Add to this person** for the selected Person, and touching any of its switches adds it too. Turning the switch on brings every waiting Person in. A Person's saved choices (`people.tsv`) are kept either way.

## Safety while a scene loads

Nothing is attached until the scene has settled: `SettleSeconds` (15) after VaM says loading is done AND `QuietSeconds` (6) with no change to atoms, plugin slots or registered storables (the suite's own changes do not count). Each attach is logged *before* the call ("attaching X to Y...") so a crash log names the culprit. `AutoAttach=false` (config `Suite`) makes the suite never touch a Person.

## What the simulator covers

`vamdev.py suitetargets` builds the assemblies and copies them into `UiSim/in/suite`; the `orgasmsuite` scenario runs the host against the REAL Lite, ArousalHUD, FluidBridge, AutoTremble and ZajeShuffle scripts (attach, engine switch, parts on/off, orgasm -> tremble + shuffle, scene reload, external scripts). `orgasmsuite_hud` renders the real HUD scripts to `UiSim/out/hud` (copies in `preview/`).

Not covered: SexyFluids (needs the Person's skinned mesh and the shader bundle) and BodyLanguage (full) are attached/detached for real but their own Init/frames cannot run in the simulator. Nothing here has been run in VaM itself.

## Random look on orgasm

A per-Person switch next to ZajeShuffle (**Random look**, off by default, female Persons only). When it is on and that Person has an orgasm
(Lite or BodyLanguage - FluidBridge counts both in its hidden `Orgasm seq`, which the window's *Orgasm now* also raises), the suite presses the
**VPB Random Look** plugin's own button for that Person (`VpbRandomLookPlugin.RandomLookFor(uid)`: that Person's saved creator and ticked types
from `targets.json`, exactly like the window's button). Two bars appear while it is on: **Random look delay** (0-30 s after the orgasm) and
**Random look cooldown** (1-10 min, default 3, session wide: a look change is heavy). If VPB refuses (not ready, nothing ticked) the status line
says so and the cooldown is not used up; if the Random Look plugin is not loaded it says that. Saved per Person in `people.tsv` (columns 14-16).

## Rebuilding after a source package moved on

`prepare_scripts.py` recompiles every script from the `.var` files and asserts its patches, so it stops when a package version it names has been
replaced (BodyLanguage Lite .38 -> .39, AutoTremble disabled). `python rebuild_fluidbridge.py` rebuilds only the FluidBridge assembly and keeps every
other script byte for byte from the existing `build/OrgasmSuite.scripts.bin`; use `SUITE_REUSE_BIN=1 python ../tools/vamdev.py build orgasmsuite`
afterwards so vamdev does not run the full prepare again.

## Frame cost

Every IMGUI call is paid for on every frame, so the window is built to issue few of them (the full window: 225 draw commands -> 86, three collapsed rows: 126 -> 70, a collapsed single bar: 37 -> 15):

- frames, corner brackets and the amber `[ ]` buttons are ONE 9-sliced style draw each (a tiny hollow texture with a border) instead of 4 / 8 / 6 solid fills; the segmented bar is two tiled texture draws; the section rule with its end dots is one 3-sliced draw
- buttons and toggles are hit-tested by hand on mouse events (press + release inside one rectangle), no IMGUI control per button
- layout / key / move events return before any drawing code runs, the event type is read once per pass, text styles and captions are cached, the status text is rebuilt twice a second, the package list is scanned every 10 s instead of on every event
- the reconcile scan backs off to every 3 s once the scene is quiet; a UI change or an attach asks for the next scan itself
- AutoTremble, ZajeShuffle and FluidBridge cost nothing while idle; the BodyLanguage / Lite engines are the originals and cost what they cost

## Source packages and the sim (so a rebuild keeps working)

- `prepare_scripts.py` finds each source `.var` in AddonPackages (any subfolder), as `<name>.DISABLED` (VPB's disabled form), in `<VaM>/moved`,
  `AllPackages` or `Cache/VPB/ondemand`, and keeps a copy of every package it used in `build/sourcecache/` (not in git). When VaM / VPB later move or
  replace one, the build says so and uses the kept copy, so scripts are never silently rebuilt from a different version. The exact versions are the
  ones in `PKG` at the top of the script.
- `vamdev.py test|simall` rebuild `vamsim.exe` first whenever a scenario or shim source is newer than it. A stale exe runs the OLD scenarios, so new
  checks never ran while the check count looked fine; if the scenarios do not compile the run now stops with the compiler errors.
