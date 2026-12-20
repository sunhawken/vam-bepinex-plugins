# Orgasm Suite family - versions

Family release **osuite-1.8.0** (git tag `osuite-1.8.0`; earlier: `osuite-1.7.0`, `osuite-1.6.0`, `osuite-1.5.0`, `osuite-1.4.0`, `osuite-1.3.0`). Each plugin carries its own version in its `[BepInPlugin]` attribute (shown in
`BepInEx/LogOutput.log` at start-up; the suite also logs `Orgasm Suite 1.8.0 (scripts: ...)`).

## Plugins (BepInEx DLLs)

| Plugin | GUID | Version | Role |
|---|---|---|---|
| Orgasm Suite (`ZeroT.OrgasmSuite.dll`) | `com.zerot.orgasmsuite` | **1.8.0** | host: attaches the embedded scripts below to every Person, window, per-Person switches, Random look hook |
| VPB Random Look (`VpbRandomLook.dll`) | `com.zerot.vpbrandomlook` | **1.1.0** | one-button random look; its `RandomLookFor(uid)` is what the suite presses on orgasm |
| FluidBridge Helper (`ZeroT.FluidBridgeHelper.1.1.0.dll`) | `zerot.fluidbridge.helper` | **1.1.0** | headless helper for the standalone FluidBridge v27 script (window skin / Active follow) |
| BodyLanguage Helper (`ZeroT.BodyLanguageHelper.dll`) | `com.zerot.bodylanguage.helper` | **1.0.0** | headless BodyLanguage Lite / ArousalHUD speed patches |
| ZajeShuffle Helper (`ZeroT.ZajeShuffleHelper.dll`) | `com.zerot.zajeshuffle.helper` | **1.0.0** | headless ZajeShuffle (shuffle action, grid label, skip list) |

## Scripts embedded in the Orgasm Suite DLL (source packages; not stored in git)

| Script | Source package | Notes |
|---|---|---|
| BodyLanguage Lite + ArousalHUD | `CheesyFX.BodyLanguage_Lite.38` | Watch Me / Pose Me defaults off (suite config) |
| BodyLanguage (full) + StimulationHUD | `CheesyFX.BodyLanguage.73`, `ZeroT.StimulationHUD.2` | women only |
| SexyFluids | `Foost.SexyFluids.20` | shader bundle gets a fixed file name |
| FluidBridge | `ZeroT.FluidBridge.27` -> **v28** (patched) | orgasm hooks, per-Person files, gender check, random look |
| AutoTremble | `DBP.AutoTremble.2` | "Target Self" + default preset |
| ZajeShuffle | `ZeroT.ZajeShuffle.7` | one instance on CoreControl |

## Orgasm Suite changelog

- **1.8.1** (2026-12-20): the embedded ZajeShuffle is now `ZeroT.ZajeShuffle.7`: it also picks from a second UIAssist grid, `Zaje2` (settings Grid Label 2 / Skip Buttons 2; empty = off).
- **1.8.0** (2026-12-20): `Suite.ReplaceVarVersions` (on by default) - when a Person already carries the .var version of BodyLanguage, BodyLanguage Lite, SexyFluids, FluidBridge, AutoTremble, ZajeShuffle or a HUD, the .var plugin slot is taken off, the suite's own (faster, patched, hooked-in) version goes on, and the .var instance's settings are carried over once the new one has initialised. The two never run side by side. Set it to false in `BepInEx/config/com.zerot.orgasmsuite.cfg` to keep the old "use the .var one as it is" behaviour.

- **1.7.0** (2026-12-20): Orgasm wardrobe fixes + FPS - clothing items are switched on / off one at a time (0.35 s apart) instead of in a burst (each switch rebuilds meshes + cloth sim = hitch); the wet-clothes restore no longer strips the wardrobe's own items and no longer re-sets ~570 unchanged clothing items; a new orgasm while the items are fading eases them back to opaque instead of snapping; the per-item renderer search (10x a second) is cached.

- **1.6.0** (2026-12-20): `Suite.PerfLog` (off by default) logs the suite's own Update / OnGUI cost in ms every 10 s, to find what really costs FPS.

- **1.5.0** (2026-12-20): GPU/FPS pass 2 - SexyFluids screen-space fluid renders at half resolution (Main Resolution Divider 2, was 1: a quarter of the pixels in blur + compose) with 2 filter passes (was 3). Scenes/presets that saved their own values keep them; the sliders in SexyFluids' renderer settings still go back to full quality.

- **1.4.0** (2026-12-20): GPU/FPS pass 1 - ArousalHUD / StimulationHUD no longer rebuild their label string every frame (text only when the shown percent changes, self-stimulation button only when its state changes); FluidBridge orgasm-edge reflection reads limited to 20 Hz.

- **1.3.0** (2026-12-19): Watch Me / Pose Me switched off by default (`Suite.DisableWatchMe`, `Suite.DisablePoseMe`); start-up log line with versions.
- **1.2.0** (2026-12-15): BodyLanguage null-ref guards (orgasm, moan library, Gaze, Ahegao, PoseMe), ZajeShuffle switch enforced every scan.
- **1.1.0** (2026-11-29/30): Random look on orgasm (switch, delay, cooldown, live counter), women-only BodyLanguage, build finds source packages anywhere.
- **1.0.0** (2026-10-12/13): one plugin carrying all scripts, precompiled assemblies, settle-before-attach, per-Person engine switches, Suite.Active really off, Auto-add on scene load.

## VPB Random Look changelog

- **1.1.0**: Layout-pass skip (less IMGUI cost), `RandomLookFor(uid)` used by the suite, Close All / Create Gallery buttons.
- **1.0.0**: one-button random female look.
