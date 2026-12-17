using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using MeshVR;
using MVR.FileManagement;
using SimpleJSON;
using UnityEngine;
using UnityEngine.UI;

namespace ZeroT.ClothingKitButton
{
	// A small "+K" button in the top-left corner of the preview picture of every FEMALE clothing card in a Person's Clothing tab.
	// One click puts the stocking kit on that clothing item (see KitPlan.cs): Stopper.ClothingPluginManager, then Regguise.CustomShaderLoader with the
	// stocking shader from Regguise.Shader_Stocking loaded onto the item, then lulu.EZStocking. A second click takes the shader loader and EZStocking off again.
	//
	// An item needs an MVRPluginManager (its plugin slots). Items made with one already have it; for an item without one it is ADDED at run time
	// (experimental): on the item's own binary-storable object, like the clothing's .vaj "components" list does when VaM builds the item.
	// Plugin lists of such an item are not part of the item file (and an item inside a .var cannot be edited at all), so the plugin REMEMBERS which clothing items
	// got the kit (by the item's own uid - for a .var item that is 'Package.N:/Custom/Clothing/...vam') and puts it on again, by itself, whenever a female Person wears one
	// of them after a scene has loaded (Kit.AutoApplyToRememberedItems). Pressing a green button forgets the item.
	[BepInPlugin("com.zerot.clothingkitbutton", "Clothing Kit Button", "1.0.0")]
	public sealed class ClothingKitButtonPlugin : BaseUnityPlugin
	{
		private const string ButtonName = "ZeroT_KitButton";
		private static ClothingKitButtonPlugin I;

		private ConfigEntry<bool> cfgActive, cfgVerbose;
		private ConfigEntry<float> cfgSweepSeconds, cfgSize;
		private Harmony harmony;
		private readonly List<CardButton> buttons = new List<CardButton>();
		private float nextSweep, nextRefresh;
		private FieldInfo toggleMapField;
		private ConfigEntry<bool> cfgAuto;
		private ConfigEntry<bool> cfgNewest;
		private float nextVersionCheck;
		private string lastVersions = "";
		private string cfgStopper, cfgShaderLoader, cfgEz, cfgBundle, cfgProps;
		private ConfigEntry<float> cfgAutoDelay;
		private readonly HashSet<string> remembered = new HashSet<string>();
		private readonly Dictionary<string, int> attempts = new Dictionary<string, int>();
		private readonly Dictionary<string, float> nextTry = new Dictionary<string, float>();
		private readonly HashSet<string> autoBusy = new HashSet<string>();
		private float loadedAt, nextAuto, nextClosetPoll, nextKitState;
		private string lastKitSig = "";
		private bool wasLoading = true;
		private string MemoryPath { get { return System.IO.Path.Combine(System.IO.Path.Combine(System.IO.Path.Combine(System.IO.Path.Combine(Paths.GameRootPath, "Saves"), "PluginData"), "ZeroT"), System.IO.Path.Combine("ClothingKit", "items.txt")); } }

		private sealed class CardButton
		{
			public DAZClothingItem Item;
			public DAZCharacterSelector Selector;
			public GameObject Go;
			public Image Image;
			public Text Label;
			public string State = "";
			public bool Busy;
		}

		private static readonly Color Idle = new Color(0.11f, 0.59f, 0.55f, 1f);
		private static readonly Color Applied = new Color(0.15f, 0.65f, 0.35f, 1f);
		private static readonly Color Working = new Color(0.85f, 0.62f, 0.10f, 1f);
		private static readonly Color Failed = new Color(0.75f, 0.18f, 0.18f, 1f);

		private void Awake()
		{
			I = this;
			cfgActive = Config.Bind<bool>("General", "Active", true, "Show the +K button on the clothing cards. Off removes the buttons.");
			cfgVerbose = Config.Bind<bool>("General", "Verbose", false, "Log every step of a kit application.");
			cfgSweepSeconds = Config.Bind<float>("Button", "SweepSeconds", 3f, "How often cards that already exist are checked for a missing button (1 - 30).");
			cfgSize = Config.Bind<float>("Button", "Scale", 1f, "Size of the button relative to its default (0.5 - 3). Default = the top-left 26% x 15% of the preview picture.");
			cfgAuto = Config.Bind<bool>("Kit", "AutoApplyToRememberedItems", true, "Put the kit on again by itself when a female Person wears a clothing item that got it before (var items cannot keep it in the item file; a scene load forgets a manager added at run time).");
			cfgAutoDelay = Config.Bind<float>("Kit", "AutoApplySettleSeconds", 8f, "Seconds after a scene finished loading before remembered items are given the kit again (0 - 60).");
			LoadMemory();
			Kit.StopperUrl = Config.Bind<string>("Kit", "StopperUrl", Kit.StopperUrl, "Plugin 1: the clothing plugin manager.").Value;
			Kit.ShaderLoaderUrl = Config.Bind<string>("Kit", "ShaderLoaderUrl", Kit.ShaderLoaderUrl, "Plugin 2: loads the shader onto the clothing item.").Value;
			cfgNewest = Config.Bind<bool>("Kit", "UseNewestVersions", true, "Use the highest ENABLED version of Stopper.ClothingPluginManager, Regguise.CustomShaderLoader, lulu.EZStocking and Regguise.Shader_Stocking by itself (the URLs below are then only the fallback when a package is not found). Off = exactly the URLs below.");
			ConfigEntry<string> ezUrl = Config.Bind<string>("Kit", "EzStockingUrl", Kit.EzStockingUrl, "Plugin 3: EZStocking.");
			// older builds wrote their default into the config file: the kit moves up to EZStocking.6 with it (a URL you changed yourself is left alone)
			string ezNow = (ezUrl.Value ?? "").Replace('\\', '/').Trim();
			if (string.Equals(ezNow, "lulu.EZStocking.3:/Custom/Scripts/lulu/EZStocking/EZStocking.cslist", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(ezNow, "lulu.EZStocking.4:/Custom/Scripts/lulu/EZStocking/EZStocking.cslist", StringComparison.OrdinalIgnoreCase))
			{
				ezUrl.Value = Kit.EzStockingUrl;
				Config.Save();
				Logger.LogInfo("Clothing Kit Button: Kit.EzStockingUrl moved from " + ezNow.Substring(0, ezNow.IndexOf(':')) + " to " + Kit.EzStockingUrl);
			}
			Kit.EzStockingUrl = ezUrl.Value;
			Kit.ShaderBundle = Config.Bind<string>("Kit", "ShaderBundle", Kit.ShaderBundle, "The shader asset bundle the shader loader is pointed at.").Value;
			Kit.ShaderProperties = Config.Bind<string>("Kit", "ShaderProperties", Kit.ShaderProperties, "The shader's property list (.json).").Value;
			Kit.ShaderName = Config.Bind<string>("Kit", "ShaderName", Kit.ShaderName, "Which shader of the bundle to select.").Value;
			cfgStopper = Kit.StopperUrl; cfgShaderLoader = Kit.ShaderLoaderUrl; cfgEz = Kit.EzStockingUrl; cfgBundle = Kit.ShaderBundle; cfgProps = Kit.ShaderProperties;
			RefreshVersions(true);
			try
			{
				harmony = new Harmony("com.zerot.clothingkitbutton");
				MethodInfo create = AccessTools.Method(typeof(GenerateDAZDynamicSelectorUI), "InstantiateControl", new Type[] { typeof(Transform), typeof(int) });
				if (create == null) Logger.LogWarning("Clothing Kit Button: GenerateDAZDynamicSelectorUI.InstantiateControl not found - buttons are added by the periodic sweep only.");
				else harmony.Patch(create, null, new HarmonyMethod(typeof(ClothingKitButtonPlugin).GetMethod("CardPostfix", BindingFlags.Static | BindingFlags.Public)));
			}
			catch (Exception e) { Logger.LogWarning("Clothing Kit Button: could not hook the clothing cards (" + e.Message + ") - buttons are added by the periodic sweep only."); }
			toggleMapField = typeof(GenerateDAZDynamicSelectorUI).GetField("dynamicItemToToggle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		}

		private void OnDestroy()
		{
			try { if (harmony != null) harmony.UnpatchAll("com.zerot.clothingkitbutton"); } catch { }
			for (int i = 0; i < buttons.Count; i++) if (buttons[i].Go != null) Destroy(buttons[i].Go);
			buttons.Clear();
			if (I == this) I = null;
		}

		// Harmony: a card was just built
		public static void CardPostfix(GenerateDAZDynamicSelectorUI __instance, Transform __result, int index)
		{
			if (I == null || !I.cfgActive.Value || __instance == null || __result == null) return;
			try
			{
				FieldInfo f = typeof(GenerateDAZDynamicSelectorUI).GetField("filteredDynamicItems", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				List<DAZDynamicItem> items = f == null ? null : f.GetValue(__instance) as List<DAZDynamicItem>;
				if (items == null || index < 0 || index >= items.Count) return;
				I.EnsureButton(__instance, __result, items[index]);
			}
			catch (Exception e) { I.Logger.LogWarning("Clothing Kit Button: card hook: " + e.Message); }
		}

		private void Update()
		{
			float now = Time.unscaledTime;
			if (now >= nextSweep)
			{
				nextSweep = now + Mathf.Clamp(cfgSweepSeconds.Value, 1f, 30f);
				if (cfgActive.Value) { try { Sweep(); } catch (Exception e) { Logger.LogWarning("Clothing Kit Button: sweep: " + e.Message); } }
				else RemoveAllButtons();
			}
			RefreshVersions(false);
			AutoApply(now);
			if (now >= nextClosetPoll) { nextClosetPoll = now + 0.5f; try { ClosetBridge(now); } catch (Exception e) { Logger.LogWarning("Clothing Kit Button: closet bridge: " + e.Message); } }
			if (now >= nextRefresh)
			{
				nextRefresh = now + 1f;
				for (int i = buttons.Count - 1; i >= 0; i--)
				{
					CardButton b = buttons[i];
					if (b.Go == null || b.Item == null) { buttons.RemoveAt(i); continue; }
					if (b.Busy) continue;
					try { SetState(b, Inspect(b.Item) ? "applied" : "idle"); } catch { }
				}
			}
		}

		// ------------------------------------------------------------------ VaM Closet (the desktop clothing app)
		// <VaM>\Qvaro_Data\kit_queue\<job>.json  {job, atom, items:[{uid}]}   toggles the kit on each of those worn items (kit on -> off, off -> on)
		// <VaM>\Qvaro_Data\clothing_kit_state.json {atoms:[{uid, items:[uid of every worn item that has the whole kit]}]}   rewritten when it changes
		// The result of a request goes to <VaM>\Qvaro_Data\applyvam_status_<job>.json, like the other Closet requests.
		private static string QData { get { return System.IO.Path.Combine(Paths.GameRootPath, "Qvaro_Data"); } }

		// The Closet app touches Qvaro_Data\closet_alive.txt while its window is open and visible. Without it (app closed / minimised) this plugin does no Closet work at all.
		private float aliveCheck; private bool aliveCache;
		private static bool AppAliveFile(string dir)
		{
			try { string p = System.IO.Path.Combine(dir, "closet_alive.txt"); return System.IO.File.Exists(p) && (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(p)).TotalSeconds < 8.0; }
			catch { return false; }
		}
		private bool AppAlive(float now, string dir) { if (now >= aliveCheck) { aliveCheck = now + 1f; aliveCache = AppAliveFile(dir); } return aliveCache; }

		private readonly HashSet<string> closetBusy = new HashSet<string>();

		private static void WriteStatus(string job, string state, string message)
		{
			try
			{
				JSONClass c = new JSONClass(); c["job"] = job; c["state"] = state; c["message"] = message;
				System.IO.File.WriteAllText(System.IO.Path.Combine(QData, "applyvam_status_" + job + ".json"), c.ToString(), new UTF8Encoding(false));
			}
			catch { }
		}

		private static bool FemalePerson(Atom a, out DAZCharacterSelector cs)
		{
			cs = null;
			if (a == null || a.type != "Person") return false;
			cs = a.GetStorableByID("geometry") as DAZCharacterSelector;
			return cs != null && cs.gender == DAZCharacterSelector.Gender.Female && cs.clothingItems != null;
		}

		private void ClosetBridge(float now)
		{
			SuperController sc = SuperController.singleton;
			if (sc == null || !cfgActive.Value) return;
			if (!AppAlive(now, QData)) { nextClosetPoll = now + 1f; return; }
			string dir = System.IO.Path.Combine(QData, "kit_queue");
			if (System.IO.Directory.Exists(dir))
			{
				string[] files = System.IO.Directory.GetFiles(dir, "*.json");
				Array.Sort(files, StringComparer.Ordinal);
				for (int f = 0; f < files.Length && f < 3; f++)
				{
					string text;
					try { text = System.IO.File.ReadAllText(files[f]); } catch { continue; }
					JSONNode req;
					try { req = JSON.Parse(text); } catch { req = null; }
					double age = (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(files[f])).TotalSeconds;
					if (req == null) { if (age > 5) try { System.IO.File.Delete(files[f]); } catch { } continue; }
					try { System.IO.File.Delete(files[f]); } catch { }
					string job = req["job"].Value; foreach (char ch in System.IO.Path.GetInvalidFileNameChars()) job = job.Replace(ch, '_');
					if (job.Length == 0) job = "kit" + f;
					if (age > 60) { WriteStatus(job, "error", "the request was older than 60 s, so it was dropped"); continue; }
					StartCoroutine(KitJob(job, req));
				}
			}
			if (now >= nextKitState)
			{
				nextKitState = now + 2.5f;
				JSONClass root = new JSONClass(); JSONArray atoms = new JSONArray(); System.Text.StringBuilder sig = new System.Text.StringBuilder();
				foreach (Atom a in sc.GetAtoms())
				{
					DAZCharacterSelector cs;
					if (!FemalePerson(a, out cs)) continue;
					JSONClass aj = new JSONClass(); aj["uid"] = a.uid; JSONArray items = new JSONArray();
					sig.Append('|').Append(a.uid);
					foreach (DAZClothingItem it in cs.clothingItems)
					{
						if (it == null || !it.active || IsCreatorItem(it, cs)) continue;
						bool has = false; try { has = Inspect(it); } catch { }
						if (has) { items.Add(new JSONData(it.uid)); sig.Append(';').Append(it.uid); }
					}
					aj.Add("items", items); atoms.Add(aj);
				}
				root.Add("atoms", atoms);
				string s = sig.ToString();
				if (s != lastKitSig)
				{
					lastKitSig = s;
					try
					{
						System.IO.Directory.CreateDirectory(QData);
						string path = System.IO.Path.Combine(QData, "clothing_kit_state.json");
						System.IO.File.WriteAllText(path + ".tmp", root.ToString(), new UTF8Encoding(false));
						System.IO.File.Copy(path + ".tmp", path, true);
						System.IO.File.Delete(path + ".tmp");
					}
					catch { }
				}
			}
		}

		private IEnumerator KitJob(string job, JSONNode req)
		{
			SuperController sc = SuperController.singleton;
			if (sc == null || sc.isLoading) { WriteStatus(job, "error", "a scene is loading - try again in a moment"); yield break; }
			Atom atom = null; DAZCharacterSelector cs = null;
			string uid = req["atom"].Value;
			if (uid.Length > 0) { Atom a = sc.GetAtomByUid(uid); if (FemalePerson(a, out cs)) atom = a; }
			if (atom == null) { WriteStatus(job, "error", "'" + uid + "' is not a female Person in this scene"); yield break; }
			int on = 0, off = 0, bad = 0; List<string> notes = new List<string>();
			if (req["items"] == null || req["items"].Count == 0) { WriteStatus(job, "error", "no clothing item named"); yield break; }
			foreach (JSONNode n in req["items"].AsArray)
			{
				string iu = n["uid"].Value;
				DAZClothingItem item = null;
				foreach (DAZClothingItem it in cs.clothingItems) if (it != null && it.active && it.uid == iu) { item = it; break; }
				string key = atom.uid + "|" + iu;
				if (item == null) { bad++; notes.Add("not worn: " + iu); continue; }
				if (IsCreatorItem(item, cs)) { bad++; notes.Add(item.displayName + ": not a real clothing item"); continue; }
				if (closetBusy.Contains(key) || autoBusy.Contains(key)) { bad++; notes.Add(item.displayName + ": already busy"); continue; }
				closetBusy.Add(key);
				WriteStatus(job, "running", "Kit on '" + item.displayName + "'...");
				RefreshVersions(true);
				bool had = false; try { had = Inspect(item); } catch { }
				CardButton ghost = new CardButton(); ghost.Item = item; ghost.Selector = cs; ghost.Busy = true;
				IEnumerator run = had ? RemoveKit(ghost) : ApplyKit(ghost);
				while (true)
				{
					bool more;
					try { more = run.MoveNext(); } catch (Exception e) { Logger.LogWarning("Clothing Kit Button: " + e); ghost.State = "error"; more = false; }
					if (!more) break;
					yield return run.Current;
				}
				closetBusy.Remove(key);
				bool now = false; try { now = Inspect(item); } catch { }
				if (ghost.State == "error") { bad++; notes.Add(item.displayName + ": failed (see the VaM message log)"); }
				else if (had && !now) off++;
				else if (!had && now) on++;
				else { bad++; notes.Add(item.displayName + ": " + (had ? "kit is still on" : "kit did not stay on (a plugin may be waiting for a security confirmation in VaM)")); }
			}
			string msg = (on > 0 ? "kit put on " + on + " piece(s)" : "") + (on > 0 && off > 0 ? ", " : "") + (off > 0 ? "kit taken off " + off + " piece(s)" : "");
			if (bad > 0) msg += (msg.Length > 0 ? "; " : "") + string.Join("; ", notes.ToArray());
			WriteStatus(job, on + off > 0 ? "done" : "error", msg.Length > 0 ? msg : "nothing done");
			lastKitSig = "";
		}

		// cards that were built before this plugin started (or by another path)
		private void Sweep()
		{
			if (toggleMapField == null) return;
			GenerateDAZDynamicSelectorUI[] uis = Resources.FindObjectsOfTypeAll<GenerateDAZDynamicSelectorUI>();
			for (int i = 0; i < uis.Length; i++)
			{
				GenerateDAZDynamicSelectorUI ui = uis[i];
				if (ui == null) continue;
				IDictionary map = toggleMapField.GetValue(ui) as IDictionary;
				if (map == null) continue;
				foreach (DictionaryEntry kv in map)
				{
					DAZDynamicItem item = kv.Key as DAZDynamicItem;
					Toggle toggle = kv.Value as Toggle;
					if (item != null && toggle != null) EnsureButton(ui, toggle.transform, item);
				}
			}
		}

		private void RemoveAllButtons()
		{
			for (int i = 0; i < buttons.Count; i++) if (buttons[i].Go != null) Destroy(buttons[i].Go);
			buttons.Clear();
		}

		// ------------------------------------------------------------------ newest versions
		// the highest ENABLED version of a package group, as VaM has it registered ("lulu.EZStocking.6"), or null
		private static string NewestUid(string group, out int newestAny, out int newestEnabled)
		{
			newestAny = 0; newestEnabled = 0;
			try
			{
				VarPackageGroup g = FileManager.GetPackageGroup(group);
				if (g == null) return null;
				newestAny = g.NewestVersion; newestEnabled = g.NewestEnabledVersion;
				return g.NewestEnabledPackage != null ? g.NewestEnabledPackage.Uid : null;
			}
			catch { return null; }
		}

		// every few seconds (and before an apply): the kit's URLs follow the packages that are enabled right now
		private void RefreshVersions(bool force)
		{
			float now = Time.unscaledTime;
			if (!force && now < nextVersionCheck) return;
			nextVersionCheck = now + 5f;
			// start from the config values, then let the newest enabled versions override them
			Kit.StopperUrl = cfgStopper; Kit.ShaderLoaderUrl = cfgShaderLoader; Kit.EzStockingUrl = cfgEz; Kit.ShaderBundle = cfgBundle; Kit.ShaderProperties = cfgProps;
			if (!cfgNewest.Value) return;
			int any, en, notes = 0;
			StringBuilder hint = new StringBuilder();
			string st = NewestUid(Kit.StopperGroup, out any, out en); if (any > en) hint.Append(Kit.StopperGroup + "." + any + " is present but not enabled; ");
			string sl = NewestUid(Kit.ShaderLoaderGroup, out any, out en); if (any > en) hint.Append(Kit.ShaderLoaderGroup + "." + any + " is present but not enabled; ");
			string ez = NewestUid(Kit.EzStockingGroup, out any, out en); if (any > en) hint.Append(Kit.EzStockingGroup + "." + any + " is present but not enabled; ");
			string sp = NewestUid(Kit.ShaderPackGroup, out any, out en); if (any > en) hint.Append(Kit.ShaderPackGroup + "." + any + " is present but not enabled; ");
			notes = hint.Length;
			Kit.UseVersions(st, sl, ez, sp);
			string text = Kit.VersionsText() + (notes > 0 ? " | " + hint : "");
			if (text != lastVersions)
			{
				lastVersions = text;
				Logger.LogInfo("Clothing Kit Button: kit versions: " + text);
			}
		}

		// ------------------------------------------------------------------ remembered items get the kit again (var clothing, run-time plugin managers)
		private void LoadMemory()
		{
			try
			{
				string path = MemoryPath;
				if (!System.IO.File.Exists(path)) return;
				string[] lines = System.IO.File.ReadAllText(path).Split((char)10);
				for (int i = 0; i < lines.Length; i++) { string l = lines[i].Trim((char)13, ' ', (char)9); if (l.Length > 0 && l[0] != '#') remembered.Add(l); }
			}
			catch (Exception e) { Logger.LogWarning("Clothing Kit Button: could not read the remembered items: " + e.Message); }
		}

		private void SaveMemory()
		{
			try
			{
				string path = MemoryPath;
				System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
				StringBuilder sb = new StringBuilder();
				sb.Append("# Clothing Kit Button: clothing items (uid) that got the kit; they get it again when worn").Append((char)10);
				foreach (string u in remembered) sb.Append(u).Append((char)10);
				System.IO.File.WriteAllText(path, sb.ToString());
			}
			catch (Exception e) { Logger.LogWarning("Clothing Kit Button: could not save the remembered items: " + e.Message); }
		}

		private void Remember(DAZClothingItem item) { if (item != null && !string.IsNullOrEmpty(item.uid) && remembered.Add(item.uid)) SaveMemory(); }
		private void Forget(DAZClothingItem item) { if (item != null && !string.IsNullOrEmpty(item.uid) && remembered.Remove(item.uid)) SaveMemory(); }

		private void AutoApply(float now)
		{
			SuperController sc = SuperController.singleton;
			if (sc == null || !cfgActive.Value) return;
			if (sc.isLoading) { wasLoading = true; return; }
			if (wasLoading) { wasLoading = false; loadedAt = now; attempts.Clear(); nextTry.Clear(); }
			if (!cfgAuto.Value || remembered.Count == 0 || now < nextAuto || now < loadedAt + Mathf.Clamp(cfgAutoDelay.Value, 0f, 60f)) return;
			nextAuto = now + 2f;
			try
			{
				List<Atom> atoms = sc.GetAtoms();
				for (int i = 0; atoms != null && i < atoms.Count; i++)
				{
					Atom atom = atoms[i];
					if (atom == null || atom.type != "Person" || !atom.on) continue;
					DAZCharacterSelector cs = atom.GetStorableByID("geometry") as DAZCharacterSelector;
					if (cs == null || cs.gender != DAZCharacterSelector.Gender.Female || cs.clothingItems == null) continue;
					for (int k = 0; k < cs.clothingItems.Length; k++)
					{
						DAZClothingItem item = cs.clothingItems[k];
						if (item == null || !item.active || string.IsNullOrEmpty(item.uid) || !remembered.Contains(item.uid) || IsCreatorItem(item, cs)) continue;
						string key = atom.uid + "|" + item.uid;
						int n; attempts.TryGetValue(key, out n);
						float t; nextTry.TryGetValue(key, out t);
						if (n >= 2 || now < t || autoBusy.Contains(key) || Inspect(item)) continue;
						attempts[key] = n + 1; nextTry[key] = now + 20f;
						autoBusy.Add(key);
						CardButton ghost = new CardButton();
						ghost.Item = item; ghost.Selector = cs; ghost.Busy = true;
						StartCoroutine(AutoRun(ghost, key));
						return;   // one item per pass
					}
				}
			}
			catch (Exception e) { Logger.LogWarning("Clothing Kit Button: auto apply: " + e.Message); }
		}

		private IEnumerator AutoRun(CardButton ghost, string key)
		{
			Say("'" + ghost.Item.displayName + "' got the kit before: putting it on again");
			IEnumerator run = ApplyKit(ghost);
			while (true)
			{
				bool more;
				try { more = run.MoveNext(); } catch (Exception e) { Logger.LogWarning("Clothing Kit Button: " + e); more = false; }
				if (!more) break;
				yield return run.Current;
			}
			autoBusy.Remove(key);
		}

		// ------------------------------------------------------------------ the button
		private void EnsureButton(GenerateDAZDynamicSelectorUI ui, Transform card, DAZDynamicItem dyn)
		{
			DAZClothingItem item = dyn as DAZClothingItem;
			if (item == null || card == null || ui.characterSelector == null) return;
			if (ui.characterSelector.gender != DAZCharacterSelector.Gender.Female) return;   // the kit is a stocking kit: women's clothing only
			DAZDynamicItemUI ddiui = card.GetComponent<DAZDynamicItemUI>();
			if (ddiui == null || ddiui.rawImage == null) return;
			Transform host = ddiui.rawImage.transform;
			if (IsCreatorItem(item, ui.characterSelector))   // the "Clothing Creator" card is a tool, not a garment: no button (and remove one an earlier pass made)
			{
				Transform old = host.Find(ButtonName);
				if (old != null) { for (int i = buttons.Count - 1; i >= 0; i--) if (buttons[i].Go == old.gameObject) buttons.RemoveAt(i); Destroy(old.gameObject); }
				return;
			}
			Transform existing = host.Find(ButtonName);
			if (existing != null)
			{
				for (int i = 0; i < buttons.Count; i++) if (buttons[i].Go == existing.gameObject) { buttons[i].Item = item; buttons[i].Selector = ui.characterSelector; return; }
			}
			if (existing != null) Destroy(existing.gameObject);   // a button of an older instance of this plugin
			CardButton b = new CardButton();
			b.Item = item; b.Selector = ui.characterSelector;
			BuildButton(b, host, ddiui);
			buttons.Add(b);
		}

		private static bool IsCreatorItem(DAZClothingItem item, DAZCharacterSelector cs)
		{
			if (item == null) return true;
			if (cs != null && (item == cs.femaleClothingCreatorItem || item == cs.maleClothingCreatorItem)) return true;
			string name = item.displayName ?? "";
			return name == "Clothing Creator" || (item.uid != null && item.uid.IndexOf("ClothingCreator", StringComparison.OrdinalIgnoreCase) >= 0);
		}

		private void BuildButton(CardButton b, Transform host, DAZDynamicItemUI ddiui)
		{
			GameObject go = new GameObject(ButtonName, typeof(RectTransform));
			go.layer = host.gameObject.layer;
			RectTransform rt = go.GetComponent<RectTransform>();
			rt.SetParent(host, false);
			float s = Mathf.Clamp(cfgSize.Value, 0.5f, 3f);
			rt.anchorMin = new Vector2(0.02f, 0.98f - 0.15f * s);
			rt.anchorMax = new Vector2(0.02f + 0.26f * s, 0.98f);
			rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
			rt.pivot = new Vector2(0f, 1f);
			Image img = go.AddComponent<Image>();
			img.color = Idle;
			Button btn = go.AddComponent<Button>();
			btn.targetGraphic = img;
			ColorBlock cb = btn.colors; cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f, 1f); cb.pressedColor = new Color(0.7f, 0.7f, 0.7f, 1f); btn.colors = cb;
			GameObject tgo = new GameObject("Text", typeof(RectTransform));
			tgo.layer = go.layer;
			RectTransform trt = tgo.GetComponent<RectTransform>();
			trt.SetParent(rt, false);
			trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one; trt.offsetMin = Vector2.zero; trt.offsetMax = Vector2.zero;
			Text txt = tgo.AddComponent<Text>();
			txt.font = ddiui.displayNameText != null && ddiui.displayNameText.font != null ? ddiui.displayNameText.font : Resources.GetBuiltinResource<Font>("Arial.ttf");
			txt.alignment = TextAnchor.MiddleCenter;
			txt.resizeTextForBestFit = true; txt.resizeTextMinSize = 3; txt.resizeTextMaxSize = 14;
			txt.color = Color.white; txt.fontStyle = FontStyle.Bold; txt.raycastTarget = false;
			txt.text = "+K";
			b.Go = go; b.Image = img; b.Label = txt; b.State = "idle";
			CardButton captured = b;
			btn.onClick.AddListener(delegate { OnClick(captured); });
		}

		private void SetState(CardButton b, string state)
		{
			if (b.State == state) return;
			b.State = state;
			if (b.Image == null || b.Label == null) return;   // an automatic apply has no button
			switch (state)
			{
				case "applied": b.Image.color = Applied; b.Label.text = "K"; break;
				case "busy": b.Image.color = Working; b.Label.text = "..."; break;
				case "error": b.Image.color = Failed; b.Label.text = "!K"; break;
				default: b.Image.color = Idle; b.Label.text = "+K"; break;
			}
		}

		// ------------------------------------------------------------------ the item's plugin manager
		private static DAZDynamic DynamicOf(DAZClothingItem item)
		{
			DAZDynamic dd = item.GetComponent<DAZDynamic>();
			if (dd == null) dd = item.GetComponentInChildren<DAZDynamic>(true);
			if (dd == null) dd = item.GetComponentInParent<DAZDynamic>();
			return dd;
		}

		private static MVRPluginManager ManagerOf(DAZClothingItem item)
		{
			DAZDynamic dd = DynamicOf(item);
			MVRPluginManager mgr = null;
			if (dd != null && dd.binaryStorableBucket != null) mgr = dd.binaryStorableBucket.GetComponent<MVRPluginManager>();
			if (mgr == null) mgr = item.GetComponentInChildren<MVRPluginManager>(true);
			return mgr;
		}

		private static readonly FieldInfo PluginsField = typeof(MVRPluginManager).GetField("plugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

		private static List<MVRPlugin> SlotsOf(MVRPluginManager mgr)
		{
			List<MVRPlugin> r = new List<MVRPlugin>();
			IEnumerable<MVRPlugin> e = (mgr != null && PluginsField != null) ? PluginsField.GetValue(mgr) as IEnumerable<MVRPlugin> : null;
			if (e != null) foreach (MVRPlugin p in e) if (p != null) r.Add(p);
			return r;
		}

		private static List<SlotInfo> InfoOf(MVRPluginManager mgr)
		{
			List<SlotInfo> r = new List<SlotInfo>();
			foreach (MVRPlugin p in SlotsOf(mgr)) r.Add(new SlotInfo(p.uid, p.pluginURLJSON != null ? p.pluginURLJSON.val : ""));
			return r;
		}

		// has the item the kit already (all three parts at the kit's versions)?
		private static bool Inspect(DAZClothingItem item)
		{
			MVRPluginManager mgr = ManagerOf(item);
			if (mgr == null) return false;
			// all three parts in their slots AND the shader loader / EZStocking scripts really running (a slot waiting for a plugin-security confirmation is not "on")
			return Kit.Make(InfoOf(mgr)).Complete && ScriptOf(mgr, Part.ShaderLoader) != null && ScriptOf(mgr, Part.EzStocking) != null;
		}

		private static MVRScript ScriptOf(MVRPluginManager mgr, Part part)
		{
			foreach (MVRPlugin p in SlotsOf(mgr))
			{
				if (Kit.Classify(p.pluginURLJSON != null ? p.pluginURLJSON.val : "") != part || p.scriptControllers == null) continue;
				for (int i = 0; i < p.scriptControllers.Count; i++) if (p.scriptControllers[i] != null && p.scriptControllers[i].script != null) return p.scriptControllers[i].script;
			}
			return null;
		}

		// ------------------------------------------------------------------ click
		private void OnClick(CardButton b)
		{
			if (b.Busy) return;
			try
			{
				SuperController sc = SuperController.singleton;
				if (sc == null || sc.isLoading) { Say("a scene is loading - try again in a moment"); return; }
				if (b.Item == null || IsCreatorItem(b.Item, b.Selector)) return;
				if (!b.Item.active) { Say("put '" + b.Item.displayName + "' on first (tick its checkbox), then press +K"); return; }
				RefreshVersions(true);
				bool has = Inspect(b.Item);
				b.Busy = true;
				SetState(b, "busy");
				StartCoroutine(has ? RemoveKit(b) : ApplyKit(b));
			}
			catch (Exception e) { b.Busy = false; SetState(b, "error"); Say("failed: " + e.Message); Logger.LogWarning("Clothing Kit Button: " + e); }
		}

		private void Say(string msg)
		{
			Logger.LogInfo("Clothing Kit Button: " + msg);
			try { SuperController.LogMessage("Clothing Kit Button: " + msg); } catch { }
		}

		private void Trace(string msg) { if (cfgVerbose.Value) Logger.LogInfo("Clothing Kit Button: " + msg); }

		private IEnumerator RemoveKit(CardButton b)
		{
			string name = b.Item.displayName;
			try
			{
				MVRPluginManager mgr = ManagerOf(b.Item);
				List<string> uids = mgr == null ? new List<string>() : Kit.KitSlots(InfoOf(mgr));
				for (int i = 0; i < uids.Count; i++) mgr.RemovePluginWithUID(uids[i]);
				Forget(b.Item);
				Say("took the kit off '" + name + "' (" + uids.Count + " plugin(s)); the plugin manager stays");
			}
			catch (Exception e) { Say("could not remove the kit: " + e.Message); Logger.LogWarning(e.ToString()); b.Busy = false; SetState(b, "error"); yield break; }
			yield return null;
			b.Busy = false;
			SetState(b, "idle");
		}

		private IEnumerator ApplyKit(CardButton b)
		{
			DAZClothingItem item = b.Item;
			string name = item.displayName;
			Atom atom = b.Selector != null ? b.Selector.containingAtom : null;
			MVRPluginManager mgr = null;
			string fail = null;

			// ---- 1. the four files must be there (else nothing is touched)
			List<string> missing = new List<string>();
			string[] files = Kit.RequiredFiles();
			for (int i = 0; i < files.Length; i++) { bool ok = false; try { ok = FileManager.FileExists(files[i]); } catch { } if (!ok) missing.Add(files[i]); }
			if (missing.Count > 0)
			{
				Say("not applied - missing package file(s): " + string.Join(", ", missing.ToArray()) + ". Enable those packages (VPB: load them) and press +K again.");
				b.Busy = false; SetState(b, "error");
				yield break;
			}
			if (atom == null) { Say("not applied - no Person atom for this clothing tab"); b.Busy = false; SetState(b, "error"); yield break; }

			// ---- 2. the plugin manager (added to the item when it has none)
			try
			{
				mgr = ManagerOf(item);
				if (mgr == null)
				{
					DAZDynamic dd = DynamicOf(item);
					if (dd == null) throw new InvalidOperationException("this item has no DAZDynamic (cannot add a plugin manager)");
					GameObject host = dd.binaryStorableBucket != null ? dd.binaryStorableBucket.gameObject : dd.gameObject;
					mgr = host.AddComponent<MVRPluginManager>();
					mgr.containingAtom = atom;
					if (!string.IsNullOrEmpty(dd.uid) && host.name != dd.uid) mgr.overrideId = dd.uid;
					Say("'" + name + "' had no plugin manager: added one (experimental), id '" + mgr.storeId + "'");
				}
				else if (mgr.containingAtom == null) mgr.containingAtom = atom;
			}
			catch (Exception e) { fail = "could not get a plugin manager: " + e.Message; Logger.LogWarning(e.ToString()); }
			if (fail != null) { Say(fail); b.Busy = false; SetState(b, "error"); yield break; }

			// ---- 3. what is missing, in order; each part gets a few frames to start before the next is added
			// (Stopper re-creates the plugin list once the manager is fully set up; anything added in the same frame would be re-created without its settings)
			KitPlan plan = Kit.Make(InfoOf(mgr));
			// a slot that exists but never started its script (security prompt, failed compile) is taken out and made again
			foreach (Part part in new Part[] { Part.ShaderLoader, Part.EzStocking })
			{
				if (plan.Add.Contains(part) || ScriptOf(mgr, part) != null) continue;
				foreach (SlotInfo si in InfoOf(mgr)) if (Kit.Classify(si.Url) == part && !plan.Remove.Contains(si.Uid)) plan.Remove.Add(si.Uid);
				plan.Add.Add(part);
			}
			plan.Add.Sort();
			Trace("plan for '" + name + "': remove " + plan.Remove.Count + ", add " + plan.Add.Count);
			for (int i = 0; i < plan.Remove.Count; i++) { try { mgr.RemovePluginWithUID(plan.Remove[i]); } catch (Exception e) { Trace("remove " + plan.Remove[i] + ": " + e.Message); } }
			if (plan.Remove.Count > 0) yield return null;

			for (int a = 0; a < plan.Add.Count && fail == null; a++)
			{
				Part part = plan.Add[a];
				try
				{
					MVRPlugin slot = mgr.CreatePlugin();
					if (slot == null || slot.pluginURLJSON == null) throw new InvalidOperationException("VaM could not create a plugin slot");
					slot.pluginURLJSON.val = Kit.UrlOf(part);
					Trace("slot " + slot.uid + " <- " + Kit.UrlOf(part));
				}
				catch (Exception e) { fail = part + ": " + e.Message; Logger.LogWarning(e.ToString()); break; }

				// wait for its script (up to ~6 s)
				MVRScript script = null;
				for (int f = 0; f < 360 && script == null; f++) { yield return null; script = ScriptOf(mgr, part); }
				if (script == null) { fail = part + ": the script did not start (plugin security prompt? see the VaM message log)"; break; }
				if (part == Part.Stopper) { for (int f = 0; f < 12; f++) yield return null; }   // let Stopper finish its own reload
				else yield return null;

				if (part == Part.ShaderLoader)
				{
					try
					{
						script = ScriptOf(mgr, part);
						JSONClass cfg = Kit.ShaderLoaderConfig(script.storeId);
						script.RestoreFromJSON(cfg);
						script.LateRestoreFromJSON(cfg);
						Trace("shader loader configured (" + Kit.ShaderName + " from " + Kit.ShaderBundle + ")");
					}
					catch (Exception e) { fail = "shader loader settings: " + e.Message; Logger.LogWarning(e.ToString()); }
				}
			}

			if (fail != null) { Say("'" + name + "': " + fail); b.Busy = false; SetState(b, "error"); yield break; }
			yield return null;
			Say("'" + name + "': kit on (" + Kit.Make(InfoOf(mgr)).Add.Count + " part(s) still missing)");
			b.Busy = false;
			bool on = Inspect(item);
			if (on) Remember(item);
			SetState(b, on ? "applied" : "idle");
		}
	}
}
