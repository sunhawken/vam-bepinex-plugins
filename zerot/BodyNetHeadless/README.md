# BodyNet Headless

BepInEx plugin that drives the user's own `TBD.BodyNet_PRO` (or `_CREATOR`) var hands-free. It does not copy or re-implement BodyNet.

Per Person atom, once the scene has settled:

1. **Add** - adds the BodyNet person plugin (`TBD.BodyNet_PRO.<newest>:/Custom/Scripts/TBD/TBD.BodyNet.PRO.dll`, the same URL TBD's session plugin uses) if the atom has no BodyNet slot.
2. **Apply on appearance change** - switches that toggle on (BodyNet then re-applies itself whenever an appearance / morph preset is loaded on the atom).
3. **Apply** - presses BodyNet's `Apply` action once after it was added; `Ctrl+Shift+B` presses it on every handled atom.

BodyNet is built on the female morph bank and female morph presets (its own session plugin skips males), so `Male` is off by default.
Config: `BepInEx/config/com.zerot.bodynetheadless.cfg`. Not run in VaM yet.
