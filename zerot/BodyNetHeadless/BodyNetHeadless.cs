using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace ZeroT.BodyNetHeadless
{
	// Headless driver for TBD's BodyNet (the neural net that rescales a person's body structure to fit a morph / appearance preset).
	// It never copies or re-implements BodyNet: it uses the user's own TBD.BodyNet_PRO / _CREATOR .var exactly as TBD's own session plugin does.
	// For every Person atom it does the three steps, hands-free:
	//   1. ADD    the BodyNet person plugin ("TBD.BodyNet_PRO.<ver>:/Custom/Scripts/TBD/TBD.BodyNet.PRO.dll") when the atom has none
	//   2. ENABLE its "Apply on appearance change" toggle (BodyNet then re-applies itself whenever an appearance / morph preset is loaded on that atom)
	//   3. APPLY  its "Apply" action once after it was added (and on a hotkey for every atom)
	// BodyNet is built around the FEMALE morph bank and female morph presets (its session plugin only auto-adds it to female persons),
	// so males are off by default; the config can include them but BodyNet may log errors on them.
	[BepInPlugin("com.zerot.bodynetheadless", "BodyNet Headless", "1.0.0")]
	public sealed class BodyNetHeadlessPlugin : BaseUnityPlugin
	{
		private const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		private const string TypeSuffix = "TBD.BodyNet.BodyNet";      // storable id of the person plugin: plugin#N_TBD.BodyNet.BodyNet
		private const string ToggleName = "Apply on appearance change";
		private const string ApplyName = "Apply";
		private static readonly FieldInfo PluginsField = typeof(MVRPluginManager).GetField("plugins", AnyInst);
		private static readonly Regex PackRx = new Regex(@"^TBD\.BodyNet_(CREATOR|PRO)\.(\d+)\.var$", RegexOptions.IgnoreCase);

		private ConfigEntry<bool> cfgActive, cfgFemale, cfgMale, cfgAdd, cfgToggle, cfgApplyAdded, cfgApplyExisting;
		private ConfigEntry<float> cfgSettle;
		private ConfigEntry<string> cfgUrl;
		private ConfigEntry<KeyboardShortcut> cfgApplyAll;

		private sealed class AtomState
		{
			public float seen = -1f, addedAt = -1f, applyAt = -1f;
			public bool added, applied, gaveUp, warnedNoPack, logged;
			public int configuredId;       // instance id of the BodyNet storable already set up
		}

		private readonly Dictionary<int, AtomState> states = new Dictionary<int, AtomState>();
		private string packUrl = "";
		private float nextScan, nextPack, loadedAt;
		private bool wasLoading = true;

		private void Awake()
		{
			cfgActive = Config.Bind<bool>("General", "Active", true, "Run the hands-free BodyNet steps.");
			cfgFemale = Config.Bind<bool>("General", "Female", true, "Handle female Person atoms (BodyNet's own target).");
			cfgMale = Config.Bind<bool>("General", "Male", false, "Also handle male Person atoms. BodyNet is built on the female morph bank and female morph presets and its session plugin skips males, so it may only log errors there.");
			cfgAdd = Config.Bind<bool>("Steps", "1 Add plugin", true, "Add the BodyNet person plugin to Person atoms that have none.");
			cfgToggle = Config.Bind<bool>("Steps", "2 Apply on appearance change", true, "Switch BodyNet's 'Apply on appearance change' on once for each BodyNet plugin found (existing ones too).");
			cfgApplyAdded = Config.Bind<bool>("Steps", "3 Apply after adding", true, "Press BodyNet's 'Apply' once after this plugin added it (waits until the morphs have settled).");
			cfgApplyExisting = Config.Bind<bool>("Steps", "3b Apply existing on scene load", false, "Also press 'Apply' once on BodyNet plugins that were already in the scene.");
			cfgSettle = Config.Bind<float>("Steps", "Settle seconds", 4f, "Wait this long after a scene finished loading / an atom appeared before touching it (lets the scene create its own plugins first).");
			cfgUrl = Config.Bind<string>("Plugin", "Url", "", "Empty = find the newest TBD.BodyNet_CREATOR / _PRO .var in AddonPackages. Or give the exact plugin URL, e.g. TBD.BodyNet_PRO.135:/Custom/Scripts/TBD/TBD.BodyNet.PRO.dll");
			cfgApplyAll = Config.Bind<KeyboardShortcut>("Keys", "Apply all now", new KeyboardShortcut(KeyCode.B, KeyCode.LeftControl, KeyCode.LeftShift), "Press 'Apply' on every BodyNet plugin of the handled Person atoms.");
			FindPack();
		}

		// ------------------------------------------------------------------ finding the user's BodyNet var
		private void FindPack()
		{
			nextPack = Time.unscaledTime + 60f;
			packUrl = "";
			if (cfgUrl.Value.Trim().Length > 0) { packUrl = cfgUrl.Value.Trim(); return; }
			try
			{
				string dir = System.IO.Path.Combine(Paths.GameRootPath, "AddonPackages");
				if (!System.IO.Directory.Exists(dir)) return;
				int best = -1, bestVer = -1;
				string bestName = "", bestLic = "";
				foreach (string f in System.IO.Directory.GetFiles(dir, "TBD.BodyNet_*.var", System.IO.SearchOption.AllDirectories))
				{
					string n = System.IO.Path.GetFileName(f);
					Match m = PackRx.Match(n);
					if (!m.Success) continue;
					int ver = int.Parse(m.Groups[2].Value);
					int rank = string.Equals(m.Groups[1].Value, "CREATOR", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
					if (rank > best || (rank == best && ver > bestVer)) { best = rank; bestVer = ver; bestLic = m.Groups[1].Value.ToUpperInvariant(); bestName = "TBD.BodyNet_" + bestLic + "." + ver; }
				}
				if (bestName.Length > 0)
				{
					packUrl = bestName + ":/Custom/Scripts/TBD/TBD.BodyNet." + bestLic + ".dll";
					Logger.LogInfo("BodyNet Headless: using " + packUrl);
				}
			}
			catch (Exception e) { Logger.LogWarning("BodyNet Headless: package scan failed: " + e.Message); }
		}

		// ------------------------------------------------------------------ helpers
		private static List<MVRPlugin> SlotsOf(MVRPluginManager mgr)
		{
			List<MVRPlugin> r = new List<MVRPlugin>();
			IEnumerable<MVRPlugin> e = (mgr != null && PluginsField != null) ? PluginsField.GetValue(mgr) as IEnumerable<MVRPlugin> : null;
			if (e != null) foreach (MVRPlugin p in e) if (p != null) r.Add(p);
			return r;
		}

		private static bool HasSlot(MVRPluginManager mgr)
		{
			foreach (MVRPlugin p in SlotsOf(mgr))
				if (p.pluginURLJSON != null && p.pluginURLJSON.val != null && p.pluginURLJSON.val.IndexOf("TBD.BodyNet", StringComparison.OrdinalIgnoreCase) >= 0) return true;
			return false;
		}

		private static JSONStorable FindBodyNet(Atom a)
		{
			foreach (string id in a.GetStorableIDs())
			{
				if (!id.EndsWith(TypeSuffix, StringComparison.Ordinal)) continue;
				JSONStorable s = a.GetStorableByID(id);
				if (s != null && s.GetBoolJSONParam(ToggleName) != null) return s;
			}
			return null;
		}

		private bool Wanted(Atom a, out DAZCharacterSelector cs)
		{
			cs = null;
			if (a == null || a.type != "Person" || a.destroyed) return false;
			cs = a.GetStorableByID("geometry") as DAZCharacterSelector;
			if (cs == null) return false;
			if (cs.gender == DAZCharacterSelector.Gender.Female) return cfgFemale.Value;
			if (cs.gender == DAZCharacterSelector.Gender.Male) return cfgMale.Value;
			return false;
		}

		private static bool CharacterReady(DAZCharacterSelector cs)
		{
			try { JSONStorableDynamic d = cs.selectedCharacter as JSONStorableDynamic; return cs.selectedCharacter != null && (d == null || d.ready); } catch { return false; }
		}

		// ------------------------------------------------------------------ loop
		private void Update()
		{
			if (!cfgActive.Value) return;
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			float now = Time.unscaledTime;
			if (sc.isLoading) { wasLoading = true; return; }
			if (wasLoading) { wasLoading = false; loadedAt = now; states.Clear(); }
			if (cfgApplyAll.Value.IsDown()) ApplyAll(sc);
			if (now < nextScan) return;
			nextScan = now + 0.6f;
			if (now - loadedAt < cfgSettle.Value) return;
			if (packUrl.Length == 0 && now >= nextPack && cfgAdd.Value) FindPack();
			try { Scan(sc, now); } catch (Exception e) { Logger.LogWarning("BodyNet Headless: " + e); }
		}

		private void Scan(SuperController sc, float now)
		{
			HashSet<int> alive = new HashSet<int>();
			foreach (Atom a in sc.GetAtoms())
			{
				DAZCharacterSelector cs;
				if (!Wanted(a, out cs)) continue;
				int key = a.GetInstanceID(); alive.Add(key);
				AtomState st; if (!states.TryGetValue(key, out st)) { st = new AtomState(); st.seen = now; states[key] = st; }
				if (st.gaveUp || now - st.seen < cfgSettle.Value || !CharacterReady(cs)) continue;

				JSONStorable bn = FindBodyNet(a);
				if (bn == null)
				{
					// 1. ADD
					if (!cfgAdd.Value || st.added) { if (st.added && now - st.addedAt > 40f) { st.gaveUp = true; Logger.LogWarning("BodyNet Headless: the plugin on " + a.uid + " never came up (is the BodyNet var enabled, and 'allow plugins' on?)"); } continue; }
					MVRPluginManager mgr = a.GetStorableByID("PluginManager") as MVRPluginManager;
					if (mgr == null || HasSlot(mgr)) { if (mgr != null && !st.logged) { st.logged = true; Logger.LogInfo("BodyNet Headless: " + a.uid + " already has a BodyNet slot, waiting for it"); } continue; }
					if (packUrl.Length == 0) { if (!st.warnedNoPack) { st.warnedNoPack = true; Logger.LogWarning("BodyNet Headless: no TBD.BodyNet_PRO/_CREATOR .var found in AddonPackages; nothing added"); } continue; }
					try { MVRPlugin slot = mgr.CreatePlugin(); slot.pluginURLJSON.val = packUrl; st.added = true; st.addedAt = now; Logger.LogInfo("BodyNet Headless: added BodyNet to " + a.uid); }
					catch (Exception e) { st.gaveUp = true; Logger.LogWarning("BodyNet Headless: could not add BodyNet to " + a.uid + ": " + e.Message); }
					continue;
				}

				int id = bn.GetInstanceID();
				if (st.configuredId != id)
				{
					// 2. ENABLE apply-on-appearance-change (once per plugin instance, so a user who switches it off later is not fought)
					st.configuredId = id;
					if (cfgToggle.Value)
					{
						JSONStorableBool t = bn.GetBoolJSONParam(ToggleName);
						if (t != null && !t.val) { t.val = true; Logger.LogInfo("BodyNet Headless: '" + ToggleName + "' on for " + a.uid); }
					}
					if ((st.added && cfgApplyAdded.Value) || (!st.added && cfgApplyExisting.Value)) st.applyAt = now + cfgSettle.Value;
				}
				// 3. APPLY
				if (st.applyAt > 0f && !st.applied && now >= st.applyAt)
				{
					st.applied = true;
					try { bn.CallAction(ApplyName); Logger.LogInfo("BodyNet Headless: Apply on " + a.uid); }
					catch (Exception e) { Logger.LogWarning("BodyNet Headless: Apply failed on " + a.uid + ": " + e.Message); }
				}
			}
			List<int> dead = new List<int>();
			foreach (int k in states.Keys) if (!alive.Contains(k)) dead.Add(k);
			foreach (int k in dead) states.Remove(k);
		}

		private void ApplyAll(SuperController sc)
		{
			int n = 0;
			foreach (Atom a in sc.GetAtoms())
			{
				DAZCharacterSelector cs;
				if (!Wanted(a, out cs)) continue;
				JSONStorable bn = FindBodyNet(a);
				if (bn == null) continue;
				try { bn.CallAction(ApplyName); n++; } catch (Exception e) { Logger.LogWarning("BodyNet Headless: Apply failed on " + a.uid + ": " + e.Message); }
			}
			Logger.LogInfo("BodyNet Headless: Apply pressed on " + n + " atom(s)");
			try { SuperController.LogMessage("BodyNet Headless: Apply on " + n + " atom(s)"); } catch { }
		}
	}
}
