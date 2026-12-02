# ZeroT.ClothingKitButton

A small **+K** button in the top-left corner of the preview picture of every *female* clothing card (Person atom -> Clothing tab; var and local items).

One click puts the stocking kit on that clothing item:

1. `Stopper.ClothingPluginManager` (newest enabled; .7 here)
2. `Regguise.CustomShaderLoader` (newest enabled; .11 here), then its settings are applied: clothing mode, the **Stocking** shader from `Regguise.Shader_Stocking` (newest enabled; .3 here) (`stocking.assetbundle`), all material slots, Stocking.json defaults
3. `lulu.EZStocking` (newest enabled; .4 here) (binds to the host clothing item by itself; an item that has an older EZStocking, e.g. .3, gets it replaced; an old `Kit.EzStockingUrl` default of .3 in the config is moved up automatically)

The button is teal (`+K`), amber while working (`...`), green (`K`) when the item has all three parts running, red (`!K`) after a failure (the reason is in the VaM message log).
A second click on a green button takes the shader loader and EZStocking off again (Stopper stays).

## Versions: the newest enabled one, automatically
`Kit.UseNewestVersions` (default on): the kit asks VaM which versions of `Stopper.ClothingPluginManager`, `Regguise.CustomShaderLoader`, `lulu.EZStocking` and `Regguise.Shader_Stocking` are **enabled** and uses the highest of each (re-checked every 5 s and on every click; the log says which versions it uses, and when a higher one is present but not enabled). The `Kit.*Url` entries are only the fallback when a package is not found; switch the option off to use exactly those URLs. An item that carries an older EZStocking / CustomShaderLoader gets it replaced by the newest when you press the button (remembered items: when they are worn). A Stopper that is already on an item is kept whatever its version.

## How it works (read from VaM's code and the packages)
- Cards: Harmony postfix on `GenerateDAZDynamicSelectorUI.InstantiateControl` + a sweep every 3 s for cards that already exist. The button is a child of the card's preview `RawImage`, anchored to its top-left (26% x 15%), so it follows the card layout.
- Plugin slots are the item's own `MVRPluginManager`. Items made with one have it; **for an item without one it is added at run time (experimental)** on the item's binary-storable object, like the clothing `.vaj` "components" list does.
- Each part gets a few frames before the next: Stopper re-creates the plugin list once the manager is set up, so anything added in the same frame would come back without its settings.
- Nothing is changed unless all five package files are registered (the three scripts, the shader bundle and Stocking.json).
- Settings: `BepInEx\config\com.zerot.clothingkitbutton.cfg` (Active, Button.Scale, Kit.* URLs).

## Var clothing (items inside a .var)
The button is on every female clothing card, var or local. A var item cannot be edited, and a plugin manager added to an item at run time is not saved with the scene, so the plugin **remembers the clothing items that got the kit** (their own uid, e.g. `Package.1:/Custom/Clothing/Female/x/x.vam`, in `Saves\PluginData\ZeroT\ClothingKit\items.txt`) and puts the kit on again, by itself, when a female Person wears one of them (`Kit.AutoApplyToRememberedItems`, default on; 8 s after a scene finished loading, at most twice per item and scene load). Pressing a green button forgets the item. A new package version is a new uid: press the button once on it.

## Limits
- Not run in VaM yet. `KitPlan.cs` (what to add / remove) is tested on its own; the rest needs VaM.
- Plugin-security prompts of VaM still apply to scripts from var packages.
