# ZeroT.ClothingKitButton

A small **+K** button in the top-left corner of the preview picture of every *female* clothing card (Person atom -> Clothing tab; var and local items).

One click puts the stocking kit on that clothing item:

1. `Stopper.ClothingPluginManager.7`
2. `Regguise.CustomShaderLoader.11`, then its settings are applied: clothing mode, the **Stocking** shader from `Regguise.Shader_Stocking.3` (`stocking.assetbundle`), all material slots, Stocking.json defaults
3. `lulu.EZStocking.3` (binds to the host clothing item by itself)

The button is teal (`+K`), amber while working (`...`), green (`K`) when the item has all three parts running, red (`!K`) after a failure (the reason is in the VaM message log).
A second click on a green button takes the shader loader and EZStocking off again (Stopper stays).

## How it works (read from VaM's code and the packages)
- Cards: Harmony postfix on `GenerateDAZDynamicSelectorUI.InstantiateControl` + a sweep every 3 s for cards that already exist. The button is a child of the card's preview `RawImage`, anchored to its top-left (26% x 15%), so it follows the card layout.
- Plugin slots are the item's own `MVRPluginManager`. Items made with one have it; **for an item without one it is added at run time (experimental)** on the item's binary-storable object, like the clothing `.vaj` "components" list does.
- Each part gets a few frames before the next: Stopper re-creates the plugin list once the manager is set up, so anything added in the same frame would come back without its settings.
- Nothing is changed unless all five package files are registered (the three scripts, the shader bundle and Stocking.json).
- Settings: `BepInEx\config\com.zerot.clothingkitbutton.cfg` (Active, Button.Scale, Kit.* URLs).

## Limits
- Not run in VaM yet. `KitPlan.cs` (what to add / remove) is tested on its own; the rest needs VaM.
- A plugin list added to an item that had no plugin manager is not part of the item file: after a scene load press the button again.
- Plugin-security prompts of VaM still apply to scripts from var packages.
