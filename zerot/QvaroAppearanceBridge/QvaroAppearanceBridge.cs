using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using MVR.FileManagement;
using MVR.FileManagementSecure;
using SimpleJSON;
using UnityEngine;

namespace ZeroT.QvaroAppearanceBridge
{
	// Qvaro (the .var browser) has a "send to VaM" button on scene and appearance cards. Pressing it drops a small request file into
	//   <VaM>\Qvaro_Data\applyvam_queue\<job>.json      {"job","kind":"scene|vap|json","ref":"Author.Pkg.1:/Saves/scene/x.json","title"}
	// and this plugin, inside the running VaM, does what ONE button of the user's UIAssist "Zaje" grid does - but for that card's file:
	//   - the steps are read from the grid itself (Saves\PluginData\JayJayWon\UIAssist\default.1.uiap, grid "Zaje", the first plain
	//     appearance button or the one named in Template.Button) so the user keeps editing them in UIAssist, not here
	//   - only the look's file name is swapped (every "Set Appearance Filename", and the load action for a scene / .vap / .json)
	//   - the steps run on the female the user last had selected (or the one named in the request)
	// The result goes to <VaM>\Qvaro_Data\applyvam_status_<job>.json, which Qvaro's button polls to show a toast.
	[BepInPlugin("com.zerot.qvaroappearancebridge", "Qvaro Appearance Bridge", "1.0.0")]
	public sealed class QvaroAppearanceBridgePlugin : BaseUnityPlugin
	{
		private ConfigEntry<bool> cfgActive, cfgVerbose, cfgHotLoad, cfgLoop, cfgClearMorphs;
		private ConfigEntry<float> cfgPoll, cfgTimeout, cfgMaxAge, cfgLoopFinish, cfgResolveWait;
		private ConfigEntry<int> cfgLoopRounds;
		private ConfigEntry<string> cfgFile, cfgGrid, cfgButton;

		private string vamRoot, queueDir, closetDir, wornPath;
		private float nextWorn, lastWornWrite, nextWornWarn;
		private string lastWornSig = "";
		// locked clothing (set from the Closet app): atom uid -> clothing uids. Session only: a scene load clears it.
		private readonly Dictionary<string, HashSet<string>> locks = new Dictionary<string, HashSet<string>>();
		private bool wasBusy, pruneLocks;
		private float nextLockWarn;
		private float nextPoll, nextSelectionCheck;
		private bool busy;
		private string lastFemaleUid = "";
		private DateTime templateStamp = DateTime.MinValue;
		private List<Op> template;
		private string templateName = "";

		private void Awake()
		{
			cfgActive = Config.Bind<bool>("General", "Active", true, "Listen for Qvaro's 'send to VaM' requests.");
			cfgVerbose = Config.Bind<bool>("General", "Verbose", false, "Log every step to the BepInEx log.");
			cfgClearMorphs = Config.Bind<bool>("Requirements", "ClearMorphsFirst", true, "A file that carries a whole person (scene, appearance preset): set every morph of the target person back to its default (and rebuild the mesh) before packages are hot-loaded, so the previous look cannot stack onto the new one.");
			cfgHotLoad = Config.Bind<bool>("Requirements", "HotLoad", true, "Before applying, make the packages the file needs (and its own package) available to the running VaM, also those that are switched off (needs VPB for the switched-off ones).");
			cfgLoop = Config.Bind<bool>("ClosedLoop", "Enabled", true, "After the template has run, read AppearanceLoader's own list of items it could not find, have Qvaro look up the packages for them, load those and load the look again (up to Rounds times).");
			cfgLoopRounds = Config.Bind<int>("ClosedLoop", "Rounds", 3, "How many look-up and reload rounds at most.");
			cfgLoopFinish = Config.Bind<float>("ClosedLoop", "FinishWaitSeconds", 120f, "How long to wait for AppearanceLoader to report 'Finished' before reading its list.");
			cfgResolveWait = Config.Bind<float>("ClosedLoop", "QvaroAnswerSeconds", 20f, "How long to wait for Qvaro's answer (Qvaro must still be open) before going on with what VPB can find alone.");
			cfgPoll = Config.Bind<float>("General", "PollSeconds", 0.4f, "How often the request folder is looked at.");
			cfgTimeout = Config.Bind<float>("General", "StepTimeoutSeconds", 20f, "How long to wait for a plugin to start before giving up.");
			cfgMaxAge = Config.Bind<float>("General", "MaxRequestAgeSeconds", 120f, "A request file older than this (Qvaro sent it while VaM was not running) is dropped instead of applied.");
			cfgFile = Config.Bind<string>("Template", "File", "Saves/PluginData/JayJayWon/UIAssist/default.1.uiap", "The UIAssist file (relative to the VaM folder) whose grid is the template.");
			cfgGrid = Config.Bind<string>("Template", "Grid", "Zaje", "Grid label inside that file.");
			cfgButton = Config.Bind<string>("Template", "Button", "auto", "Which button of the grid is the template: auto (the first plain appearance button), #N (the Nth button, 1-based) or the button's thumbnail / label text (e.g. Goth Mom).");
			try
			{
				vamRoot = Directory.GetParent(Application.dataPath).FullName;
				queueDir = Path.Combine(Path.Combine(vamRoot, "Qvaro_Data"), "applyvam_queue");
				Directory.CreateDirectory(queueDir);
				closetDir = Path.Combine(Path.Combine(vamRoot, "Qvaro_Data"), "closet_queue");
				Directory.CreateDirectory(closetDir);
				wornPath = Path.Combine(Path.Combine(vamRoot, "Qvaro_Data"), "worn_clothing.json");
			}
			catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: cannot prepare the request folder: " + e.Message); cfgActive.Value = false; }
			Logger.LogInfo("Qvaro Appearance Bridge: listening in " + queueDir);
		}

		// The Closet app touches Qvaro_Data\closet_alive.txt while its window is open and visible. Without it (app closed / minimised) this plugin does no Closet work at all.
		private float aliveCheck; private bool aliveCache;
		private static bool AppAliveFile(string dir)
		{
			try { string p = System.IO.Path.Combine(dir, "closet_alive.txt"); return System.IO.File.Exists(p) && (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(p)).TotalSeconds < 8.0; }
			catch { return false; }
		}
		private bool AppAlive(float now, string dir) { if (now >= aliveCheck) { aliveCheck = now + 1f; aliveCache = AppAliveFile(dir); } return aliveCache; }

		private void Update()
		{
			if (!cfgActive.Value || queueDir == null) return;
			float now = Time.unscaledTime;
			if (now >= nextSelectionCheck) { nextSelectionCheck = now + 0.4f; TrackSelection(); }
			if (now >= nextWorn)
			{
				bool app = AppAlive(now, System.IO.Path.GetDirectoryName(wornPath ?? queueDir.TrimEnd('\\', '/')));
				nextWorn = now + (app ? 0.4f : 1.5f);
				try { if (app) PollCloset(); EnforceLocks(); if (app) PublishWorn(now); }
				catch (Exception e) { if (now >= nextWornWarn) { nextWornWarn = now + 30f; Logger.LogWarning("Qvaro Appearance Bridge: worn-clothing sync: " + e.Message); } }
			}
			if (busy || now < nextPoll) return;
			nextPoll = now + Mathf.Max(0.1f, cfgPoll.Value);
			try
			{
				string[] files = Directory.GetFiles(queueDir, "*.json");
				if (files.Length == 0) return;
				Array.Sort(files, StringComparer.Ordinal);
				string file = files[0];
				string text;
				try { text = File.ReadAllText(file); } catch { return; }   // still being written: next poll
				JSONNode req;
				try { req = JSON.Parse(text); } catch { req = null; }
				if (req == null) { if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds > 5) TryDelete(file); return; }
				double age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds;
				TryDelete(file);
				if (age > cfgMaxAge.Value)
				{
					string oldJob = req["job"].Value; foreach (char ch in Path.GetInvalidFileNameChars()) oldJob = oldJob.Replace(ch, '_');
					if (oldJob.Length > 0) Status(oldJob, "error", "the request was older than " + cfgMaxAge.Value + " s (VaM was not running), so it was dropped");
					return;
				}
				busy = true;
				StartCoroutine(Run(req));
			}
			catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: " + e.Message); busy = false; }
		}

		private static void TryDelete(string f) { try { File.Delete(f); } catch { } }

		// ------------------------------------------------------------------ "Closet" app: what every female Person wears right now, and taking pieces off
		// Qvaro_Data\worn_clothing.json is rewritten whenever the worn set of any female Person changes (and every 2 s as a heartbeat, so the app can tell that
		// VaM is alive). Requests to take clothing off arrive in Qvaro_Data\closet_queue\<job>.json, independent of the (slow) send-to-VaM queue.
		private void PublishWorn(float now)
		{
			if (wornPath == null) return;
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			string why;
			Atom cur = null;
			try { cur = PickTarget("", out why); } catch { }
			JSONClass root = new JSONClass();
			root["current"] = cur == null ? "" : cur.uid;
			JSONArray atoms = new JSONArray();
			StringBuilder sig = new StringBuilder(root["current"].Value);
			foreach (Atom a in sc.GetAtoms())
			{
				if (!IsFemale(a)) continue;
				DAZCharacterSelector sel = a.GetStorableByID("geometry") as DAZCharacterSelector;
				if (sel == null || sel.clothingItems == null) continue;
				JSONClass aj = new JSONClass(); aj["uid"] = a.uid;
				JSONArray items = new JSONArray();
				sig.Append('|').Append(a.uid);
				foreach (DAZClothingItem it in sel.clothingItems)
				{
					if (it == null || !it.active) continue;
					JSONClass ij = new JSONClass();
					ij["uid"] = it.uid ?? ""; ij["name"] = it.displayName ?? ""; ij["creator"] = it.creatorName ?? "";
					ij["ref"] = it.dynamicRuntimeLoadPath ?? ""; ij["tags"] = it.tags ?? "";
					bool lk = IsLocked(a.uid, it.uid); ij["locked"].AsBool = lk;
					items.Add(ij);
					sig.Append(';').Append(it.uid).Append(lk ? "*" : "");
				}
				aj.Add("items", items);
				atoms.Add(aj);
			}
			root.Add("atoms", atoms);
			string s = sig.ToString();
			if (s == lastWornSig && now - lastWornWrite < 2f) return;
			lastWornSig = s; lastWornWrite = now;
			root["time"].AsDouble = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
			string tmp = wornPath + ".tmp";
			File.WriteAllText(tmp, root.ToString(), new UTF8Encoding(false));
			File.Copy(tmp, wornPath, true);
			TryDelete(tmp);
		}

		private void PollCloset()
		{
			if (closetDir == null) return;
			string[] files = Directory.GetFiles(closetDir, "*.json");
			if (files.Length == 0) return;
			Array.Sort(files, StringComparer.Ordinal);
			int handled = 0;
			foreach (string file in files)
			{
				if (handled++ >= 5) break;
				string text;
				try { text = File.ReadAllText(file); } catch { continue; }
				JSONNode req;
				try { req = JSON.Parse(text); } catch { req = null; }
				double age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds;
				if (req == null) { if (age > 5) TryDelete(file); continue; }
				TryDelete(file);
				string job = req["job"].Value.Length == 0 ? "closet" : req["job"].Value;
				foreach (char ch in Path.GetInvalidFileNameChars()) job = job.Replace(ch, '_');
				if (age > 60) { Status(job, "error", "the request was older than 60 s, so it was dropped"); continue; }
				try
				{
					if (req["kind"].Value == "unequip") Unequip(job, req);
					else if (req["kind"].Value == "lock") SetLock(job, req);
					else Status(job, "error", "unknown closet request '" + req["kind"].Value + "'");
				}
				catch (Exception e) { Status(job, "error", e.Message); }
			}
			lastWornSig = "";
		}

		private bool IsLocked(string atomUid, string itemUid)
		{
			HashSet<string> s;
			return locks.TryGetValue(atomUid, out s) && s.Contains(itemUid);
		}

		private void SetLock(string job, JSONNode req)
		{
			string why;
			Atom atom = PickTarget(req["atom"].Value, out why);
			if (atom == null) { Status(job, "error", why); return; }
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null || sel.clothingItems == null) { Status(job, "error", "'" + atom.uid + "' has no clothing selector"); return; }
			bool on = req["locked"].AsBool;
			HashSet<string> want = new HashSet<string>();
			if (req["all"].AsBool) { foreach (DAZClothingItem it in sel.clothingItems) if (it != null && (it.active || !on)) want.Add(it.uid); }
			else if (req["items"] != null) foreach (JSONNode n in req["items"].AsArray) want.Add(n["uid"].Value);
			HashSet<string> set;
			if (!locks.TryGetValue(atom.uid, out set)) { set = new HashSet<string>(); locks[atom.uid] = set; }
			int changed = 0;
			foreach (string u in want)
			{
				if (on)
				{
					bool worn = false;
					foreach (DAZClothingItem it in sel.clothingItems) if (it != null && it.active && it.uid == u) { worn = true; break; }
					if (worn && set.Add(u)) changed++;
				}
				else if (set.Remove(u)) changed++;
			}
			if (set.Count == 0) locks.Remove(atom.uid);
			Status(job, "done", changed + " piece(s) " + (on ? "locked on " : "unlocked on ") + atom.uid);
			Logger.LogInfo("Qvaro Appearance Bridge: " + (on ? "lock" : "unlock") + " on " + atom.uid + ": " + changed);
		}

		// Put a locked piece back when anything (a scene, a plugin, VaM's own menu) takes it off. Not while a send-to-VaM job runs: a piece the
		// user deliberately swapped in may push a locked one out of the same region; after the job those displaced locks are dropped, not re-fought.
		private void EnforceLocks()
		{
			if (locks.Count == 0) { wasBusy = busy; return; }
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			if (sc.isLoading) { locks.Clear(); return; }
			if (busy) { wasBusy = true; return; }
			if (wasBusy) { pruneLocks = true; wasBusy = false; }
			List<string> gone = new List<string>();
			bool ch = false;
			foreach (KeyValuePair<string, HashSet<string>> kv in locks)
			{
				Atom a = sc.GetAtomByUid(kv.Key);
				DAZCharacterSelector sel = a == null ? null : a.GetStorableByID("geometry") as DAZCharacterSelector;
				if (sel == null || sel.clothingItems == null) { gone.Add(kv.Key); continue; }
				List<string> drop = new List<string>();
				foreach (string u in kv.Value)
				{
					DAZClothingItem hit = null;
					foreach (DAZClothingItem it in sel.clothingItems) if (it != null && it.uid == u) { hit = it; break; }
					if (hit == null) { drop.Add(u); continue; }
					if (hit.active) continue;
					if (pruneLocks) { drop.Add(u); ch = true; continue; }
					try { sel.SetActiveClothingItem(hit, true); ch = true; Logger.LogInfo("Qvaro Appearance Bridge: locked piece '" + hit.displayName + "' put back on " + a.uid); }
					catch (Exception e) { if (Time.unscaledTime >= nextLockWarn) { nextLockWarn = Time.unscaledTime + 30f; Logger.LogWarning("Qvaro Appearance Bridge: cannot re-equip locked piece: " + (e.InnerException ?? e).Message); } }
				}
				foreach (string u in drop) kv.Value.Remove(u);
				if (kv.Value.Count == 0) gone.Add(kv.Key);
			}
			foreach (string g in gone) locks.Remove(g);
			pruneLocks = false;
			if (ch) lastWornSig = "";
		}

		private void Unequip(string job, JSONNode req)
		{
			string why;
			Atom atom = PickTarget(req["atom"].Value, out why);
			if (atom == null) { Status(job, "error", why); return; }
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null || sel.clothingItems == null) { Status(job, "error", "'" + atom.uid + "' has no clothing selector"); return; }
			List<DAZClothingItem> targets = new List<DAZClothingItem>();
			if (req["all"].AsBool) { foreach (DAZClothingItem it in sel.clothingItems) if (it != null && it.active) targets.Add(it); }
			else if (req["items"] != null)
			{
				foreach (JSONNode n in req["items"].AsArray)
				{
					string uid = n["uid"].Value, rf = n["ref"].Value;
					DAZClothingItem hit = null;
					foreach (DAZClothingItem it in sel.clothingItems)
					{
						if (it == null || !it.active) continue;
						if (uid.Length > 0 && it.uid == uid) { hit = it; break; }
						if (hit == null && rf.Length > 0 && SamePath(it.dynamicRuntimeLoadPath, rf)) hit = it;
					}
					if (hit != null && !targets.Contains(hit)) targets.Add(hit);
				}
			}
			int off = 0, skipped = 0; List<string> bad = new List<string>();
			foreach (DAZClothingItem it in targets)
			{
				if (IsLocked(atom.uid, it.uid)) { skipped++; continue; }
				try { sel.SetActiveClothingItem(it, false); } catch (Exception e) { bad.Add(it.displayName + ": " + (e.InnerException ?? e).Message); continue; }
				if (it.active) bad.Add(it.displayName + " is still on"); else off++;
			}
			string lockNote = skipped > 0 ? " (" + skipped + " locked piece(s) kept on; unlock them first)" : "";
			if (targets.Count == 0) Status(job, "error", "nothing to take off: " + atom.uid + " is not wearing that (anymore)");
			else if (off == 0 && bad.Count == 0) Status(job, "error", "locked: " + skipped + " piece(s) stay on " + atom.uid + " until you unlock them");
			else if (bad.Count > 0) Status(job, off > 0 ? "done" : "error", off + " of " + targets.Count + " taken off " + atom.uid + "; failed: " + string.Join("; ", bad.ToArray()));
			else Status(job, "done", off + " piece(s) taken off " + atom.uid + lockNote);
			Logger.LogInfo("Qvaro Appearance Bridge: unequip on " + atom.uid + ": " + off + "/" + targets.Count);
		}

		// ------------------------------------------------------------------ people
		private static bool IsFemale(Atom a)
		{
			try
			{
				if (a == null || a.type != "Person") return false;
				DAZCharacterSelector s = a.GetStorableByID("geometry") as DAZCharacterSelector;
				return s != null && s.gender == DAZCharacterSelector.Gender.Female;
			}
			catch { return false; }
		}

		private void TrackSelection()
		{
			try
			{
				SuperController sc = SuperController.singleton;
				Atom sel = sc == null ? null : sc.GetSelectedAtom();
				if (IsFemale(sel)) lastFemaleUid = sel.uid;
			}
			catch { }
		}

		private Atom PickTarget(string uid, out string why)
		{
			why = null;
			SuperController sc = SuperController.singleton;
			if (!string.IsNullOrEmpty(uid)) { Atom r = sc.GetAtomByUid(uid); if (IsFemale(r)) return r; why = "the requested atom '" + uid + "' is not a female Person in this scene"; return null; }
			Atom sel = sc.GetSelectedAtom();
			if (IsFemale(sel)) return sel;
			if (lastFemaleUid.Length > 0) { Atom r = sc.GetAtomByUid(lastFemaleUid); if (IsFemale(r)) return r; }
			List<Atom> atoms = sc.GetAtoms();
			for (int i = 0; atoms != null && i < atoms.Count; i++) if (IsFemale(atoms[i])) return atoms[i];
			why = "there is no female Person in the scene";
			return null;
		}

		// ------------------------------------------------------------------ plugin slots (same access the other ZeroT plugins use)
		private static readonly System.Reflection.FieldInfo PluginsField = typeof(MVRPluginManager).GetField("plugins", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

		private static MVRPluginManager FindManager(Atom atom)
		{
			if (atom == null || atom.gameObject == null) return null;
			MVRPluginManager m = atom.GetStorableByID("PluginManager") as MVRPluginManager;
			if (m == null) m = atom.GetStorableByID("plugin") as MVRPluginManager;
			if (m != null) return m;
			MVRPluginManager[] all = atom.gameObject.GetComponentsInChildren<MVRPluginManager>(true);
			return all.Length > 0 ? all[0] : null;
		}

		private static List<MVRPlugin> SlotsOf(MVRPluginManager mgr)
		{
			List<MVRPlugin> l = new List<MVRPlugin>();
			try
			{
				IEnumerable<MVRPlugin> e = PluginsField == null || mgr == null ? null : PluginsField.GetValue(mgr) as IEnumerable<MVRPlugin>;
				if (e != null) foreach (MVRPlugin p in e) if (p != null) l.Add(p);
			}
			catch { }
			return l;
		}

		private static string UrlOf(MVRPlugin p) { try { return p.pluginURLJSON == null ? "" : (p.pluginURLJSON.val ?? ""); } catch { return ""; } }

		private const System.Reflection.BindingFlags AnyMember = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
		private static readonly System.Reflection.FieldInfo ControllersField = typeof(MVRPlugin).GetField("scriptControllers", AnyMember);

		// (by reflection: it is there in VaM, the simulator's stand-in for MVRPlugin has no such list)
		private static MVRScript ScriptFromControllers(MVRPlugin p)
		{
			try
			{
				IEnumerable list = ControllersField == null ? null : ControllersField.GetValue(p) as IEnumerable;
				if (list == null) return null;
				foreach (object c in list)
				{
					if (c == null) continue;
					System.Reflection.FieldInfo f = c.GetType().GetField("script", AnyMember);
					MVRScript sc = f != null ? f.GetValue(c) as MVRScript : null;
					if (sc != null) return sc;
				}
			}
			catch { }
			return null;
		}

		// the script a plugin slot runs: VaM lists it in the slot's scriptControllers; failing that it is found among the atom's scripts by its store id ("plugin#3_<type>")
		private static MVRScript ScriptOf(MVRPluginManager mgr, MVRPlugin p)
		{
			if (p == null) return null;
			MVRScript viaList = ScriptFromControllers(p);
			if (viaList != null) return viaList;
			Atom a = mgr == null ? null : mgr.containingAtom;
			if (a == null || a.gameObject == null || p.uid == null) return null;
			MVRScript[] all = a.gameObject.GetComponentsInChildren<MVRScript>(true);
			for (int i = 0; i < all.Length; i++) if (all[i] != null && all[i].storeId != null && all[i].storeId.StartsWith(p.uid + "_", StringComparison.Ordinal)) return all[i];
			return null;
		}

		private static string TypeNameOf(MVRPluginManager mgr, MVRPlugin p)
		{
			MVRScript s = ScriptOf(mgr, p);
			return s == null ? "" : s.GetType().FullName;
		}

		private static bool SlotMatches(MVRPluginManager mgr, MVRPlugin p, string pluginType) { return Template.Matches(pluginType, UrlOf(p), TypeNameOf(mgr, p)); }

		private static string NewestUid(string group)
		{
			try
			{
				VarPackageGroup g = FileManager.GetPackageGroup(group);
				return g != null && g.NewestEnabledPackage != null ? g.NewestEnabledPackage.Uid : null;
			}
			catch { return null; }
		}

		// ------------------------------------------------------------------ template
		private string LoadTemplate()
		{
			string path = Path.Combine(vamRoot, cfgFile.Value.Replace('/', Path.DirectorySeparatorChar));
			if (!File.Exists(path)) return "the UIAssist file '" + cfgFile.Value + "' does not exist";
			DateTime stamp = File.GetLastWriteTimeUtc(path);
			if (template != null && stamp == templateStamp) return null;
			JSONNode root = JSON.Parse(File.ReadAllText(path));
			JSONNode grid = Template.GridOf(root, cfgGrid.Value);
			if (grid == null) return "no grid named '" + cfgGrid.Value + "' in " + cfgFile.Value;
			string name;
			JSONNode button = Template.FindButton(grid, cfgButton.Value, out name);
			if (button == null) return "no template button '" + cfgButton.Value + "' in grid '" + cfgGrid.Value + "'";
			List<Op> ops = Template.ParseButton(button);
			if (!Template.IsAppearanceTemplate(ops)) return "button " + name + " of grid '" + cfgGrid.Value + "' does not load an appearance (no AppearanceLoader load + 'Load Appearance...' action)";
			template = ops; templateStamp = stamp; templateName = name;
			Logger.LogInfo("Qvaro Appearance Bridge: template = grid '" + cfgGrid.Value + "' button " + name + " (" + ops.Count + " steps)");
			return null;
		}

		// ------------------------------------------------------------------ requirements: hot-load the packages the file needs
		// The registering itself is done by the standalone ZeroT.PackageHotLoader plugin (no VPB involved); this only asks it, package by package, with the paths Qvaro sent.
		private string hotSummary = "";
		private int lastHotLoaded;
		private static System.Reflection.MethodInfo ensureMethod;
		private static bool ensureLooked;

		private static System.Reflection.MethodInfo EnsureMethod()
		{
			if (ensureLooked && ensureMethod != null) return ensureMethod;
			ensureLooked = true;
			try
			{
				foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					Type t = null;
					try { t = asm.GetType("ZeroT.PackageHotLoader.PackageHotLoaderPlugin", false); } catch { }
					if (t == null) continue;
					ensureMethod = t.GetMethod("Ensure", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, new Type[] { typeof(string), typeof(string) }, null);
					if (ensureMethod != null) break;
				}
			}
			catch { }
			return ensureMethod;
		}

		// does the running VaM have this package? ("Pkg.12" exactly, "Pkg.latest" / "Pkg.min3" any enabled one)
		private static bool Registered(string uid)
		{
			try
			{
				string group, version;
				if (!Template.SplitUid(uid, out group, out version)) return false;
				int v;
				if (int.TryParse(version, out v)) return PackageKnown(uid);
				return GroupHasEnabled(group);
			}
			catch { return false; }
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool PackageKnown(string uid)
		{
			VarPackage p = FileManager.GetPackage(uid);
			// VPB lists .DISABLED archives as packages whose files are not indexed yet: that is not "available"
			return p != null && p.Enabled && (p.Path == null || !p.Path.EndsWith(".DISABLED", StringComparison.OrdinalIgnoreCase));
		}

		// (a method of its own: the simulator's VaM stand-in has no package-group type, and a type that cannot load must only fail THIS call)
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool GroupHasEnabled(string group)
		{
			VarPackageGroup g = FileManager.GetPackageGroup(group);
			return g != null && g.NewestEnabledPackage != null;
		}

		// Qvaro (running in front of VaM, with its catalog) sends the packages the item needs and VaM lacks: [{"uid":"Author.Pkg.3","path":"AddonPackages/x/Author.Pkg.3.var"}].
		// Nothing is scanned or indexed here: each one is handed to the loader as given.
		private IEnumerator HotLoad(JSONNode packages)
		{
			List<string> hotLoaded = new List<string>(), missing = new List<string>();
			int known = 0, total = packages == null ? 0 : packages.Count;
			System.Reflection.MethodInfo ensure = EnsureMethod();
			for (int i = 0; i < total; i++)
			{
				string uid = packages[i]["uid"].Value, path = packages[i]["path"].Value;
				if (uid.Length == 0) continue;
				if (Registered(uid)) { known++; continue; }
				if (ensure == null) { missing.Add(uid); continue; }
				string r = Ask(ensure, uid, path);
				if (r == "have") known++;
				else if (r.StartsWith("loaded:")) hotLoaded.Add(uid);
				else missing.Add(uid + (r.StartsWith("failed:") ? " [" + r.Substring(7) + "]" : ""));
				if (hotLoaded.Count > 0 && i == 0) for (int f = 0; f < 10; f++) yield return null;   // the file's own package first: let VaM index it
				else if ((i % 6) == 5) yield return null;   // a few per frame
			}
			lastHotLoaded = hotLoaded.Count;
			if (hotLoaded.Count > 0) for (int f = 0; f < 20; f++) yield return null;

			hotSummary = total == 0 ? "" : "requirements (from Qvaro): " + total + " package(s) VaM lacked, " + known + " already available, " + hotLoaded.Count + " hot-loaded"
				+ (missing.Count > 0 ? ", " + missing.Count + " NOT loaded (" + string.Join(", ", missing.GetRange(0, Math.Min(4, missing.Count)).ToArray()) + (missing.Count > 4 ? ", ..." : "") + (ensure == null ? "; ZeroT.PackageHotLoader.dll is not installed" : "") + ")" : "");
			if (hotSummary.Length > 0) Logger.LogInfo("Qvaro Appearance Bridge: " + hotSummary);
		}

		// ------------------------------------------------------------------ after new packages: make the person see them
		// RegisterPackage puts a package's files into VaM, but a Person's clothing / hair lists and the morph banks are built earlier and are NOT
		// told: AppearanceLoader then reports every item of the new package as "Missing Hair/Clothing/Morph". VPB (when installed) has the same
		// repair for its own on-demand packages; this runs it, plus VaM's own list rebuilds, before the template starts.
		private const System.Reflection.BindingFlags AnyStatic = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

		private static object VpbCall(string name, Type[] sig, object[] args)
		{
			try
			{
				Type t = null;
				foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					try { t = asm.GetType("VPB.VamOnDemandLoader", false); } catch { }
					if (t != null) break;
				}
				if (t == null) return null;
				System.Reflection.MethodInfo m = t.GetMethod(name, AnyStatic, null, sig, null);
				return m == null ? null : m.Invoke(null, args);
			}
			catch (Exception e) { return "error:" + (e.InnerException ?? e).Message; }
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static string RebuildPerson(Atom atom)
		{
			string did = "";
			try { DAZClothingItemControl c = atom.GetStorableByID("Clothing") as DAZClothingItemControl; if (c != null) { c.RefreshClothingItems(); did += "clothing-list "; } } catch (Exception e) { did += "clothing-list-failed(" + e.Message + ") "; }
			try { DAZHairGroupControl h = atom.GetStorableByID("Hair") as DAZHairGroupControl; if (h != null) { h.RefreshHairItems(); did += "hair-list "; } } catch (Exception e) { did += "hair-list-failed(" + e.Message + ") "; }
			try
			{
				DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
				if (sel != null) { sel.RefreshDynamicClothes(); sel.RefreshDynamicHair(); did += "dynamic-clothes+hair "; }
			}
			catch (Exception e) { did += "dynamic-failed(" + e.Message + ") "; }
			return did.Trim();
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static void NativeRefresh() { FileManager.Refresh(); }

		private string refreshSummary = "";
		private string morphSummary = "";

		// ---- morphs: the file's own list is the truth. AppearanceLoader looks every morph up by "Package.N:/Custom/Atom/Person/Morphs/...vmi" in the
		// Person's morph bank and logs "Missing:" when it is not there. Check each one, and when it is not, make the bank re-read the packages.
		private static readonly System.Text.RegularExpressions.Regex MorphUidRx = new System.Text.RegularExpressions.Regex("\"([^\"\\\\/:\\r\\n]{1,120}?\\.(?:\\d+|latest|min\\d+):/Custom/Atom/Person/Morphs/[^\"\\r\\n]+?\\.vmi)\"");

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool MorphPresent(Atom atom, string uid)
		{
			try
			{
				DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
				return sel != null && sel.morphsControlUI != null && sel.morphsControlUI.GetMorphByUid(uid) != null;
			}
			catch { return false; }
		}

		// VaM only re-reads a bank when the SET of packages with morphs changed; a package registered a moment too late for the first read leaves
		// that remembered set equal to the new one, so the bank never looks again. When forced, forget it, then ask for the refresh VaM itself runs after a scan.
		// The refresh throws away every package morph object and builds new ones. VaM's own caller (DAZCharacterRun.RefreshPackageMorphs) first waits for the
		// character's worker thread and afterwards rebuilds the mesh from the base shape (SmoothResetMorphs): the old morph objects had already pushed their
		// deltas into the mesh, so without that rebuild the new objects add the same deltas a second time - the person "explodes like a blob".
		private static object RunOf(DAZCharacterSelector sel)
		{
			System.Reflection.FieldInfo f = typeof(DAZCharacterSelector).GetField("_characterRun", AnyMember);
			return f == null ? null : f.GetValue(sel);
		}

		private static void WaitRun(object run)
		{
			if (run == null) return;
			System.Reflection.MethodInfo w = run.GetType().GetMethod("WaitForRunTask", AnyMember, null, Type.EmptyTypes, null);
			if (w != null) w.Invoke(run, null);
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static string ForceMorphReingest(Atom atom, bool force)
		{
			string did = "";
			try
			{
				DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
				if (sel == null) return "no character selector";
				object run = RunOf(sel);
				WaitRun(run);
				int banks = 0;
				foreach (System.Reflection.FieldInfo f in typeof(DAZCharacterSelector).GetFields(AnyMember))
				{
					if (f.FieldType != typeof(DAZMorphBank)) continue;
					DAZMorphBank b = f.GetValue(sel) as DAZMorphBank;
					if (b == null) continue;
					if (force)
					{
						foreach (string n in new string[] { "currentLoadedMorphPackageUids", "currentPreloadMorphPackageUids" })
						{
							System.Reflection.FieldInfo ff = typeof(DAZMorphBank).GetField(n, AnyMember);
							if (ff != null) ff.SetValue(b, null);
						}
					}
					banks++;
				}
				bool changed = sel.RefreshPackageMorphs();
				string mesh = "";
				if (changed && run != null)
				{
					System.Reflection.FieldInfo sk = run.GetType().GetField("skinForThread", AnyMember);
					System.Reflection.MethodInfo smooth = run.GetType().GetMethod("SmoothResetMorphs", AnyMember, null, Type.EmptyTypes, null);
					if (smooth != null && (sk == null || sk.GetValue(run) != null)) { smooth.Invoke(run, null); mesh = ", mesh rebuilt"; }
				}
				did = banks + " bank(s), changed=" + changed + mesh;
			}
			catch (Exception e) { did = "failed(" + (e.InnerException ?? e).Message + ")"; }
			return did;
		}

		// (the call is made from inside a try: a VaM build / the simulator without these members fails at the call, not inside the helper)
		private static string ForceMorph(Atom atom, bool force) { try { return ForceMorphReingest(atom, force); } catch (Exception e) { return "unavailable(" + e.GetType().Name + ")"; } }

		// A look replaces the person's whole shape. Values left over from the previous look must not survive the bank rebuild (VaM saves every non-default
		// package-morph value, then restores it onto the new morph objects) and must not add to the new look. AppearanceLoader only resets the ordinary
		// morphs, never the pose-control ones, so those stay at the old look's values too. Zero everything, reset to defaults, rebuild the mesh.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static string ClearLookMorphs(Atom atom)
		{
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null) return "no character selector";
			object run = RunOf(sel);
			WaitRun(run);
			int n = 0;
			foreach (string uiName in new string[] { "morphsControlUI", "morphsControlUIAlt", "morphsControlUIOtherGender" })
			{
				object ui = Member(sel, uiName);
				if (ui == null) continue;
				System.Reflection.MethodInfo gm = ui.GetType().GetMethod("GetMorphs", AnyMember, null, Type.EmptyTypes, null);
				System.Collections.IEnumerable list = gm == null ? null : gm.Invoke(ui, null) as System.Collections.IEnumerable;
				if (list == null) continue;
				foreach (object m in list)
				{
					if (m == null) continue;
					System.Reflection.PropertyInfo pv = m.GetType().GetProperty("morphValue", AnyMember);
					try { if (pv != null && pv.CanWrite) { pv.SetValue(m, 0f, null); n++; } }
					catch { try { m.GetType().GetMethod("Reset", AnyMember, null, Type.EmptyTypes, null).Invoke(m, null); n++; } catch { } }
				}
			}
			System.Reflection.MethodInfo rd = typeof(DAZCharacterSelector).GetMethod("ResetMorphsToDefault", AnyMember, null, new Type[] { typeof(bool), typeof(bool) }, null);
			if (rd != null) rd.Invoke(sel, new object[] { true, true });
			if (run != null)
			{
				System.Reflection.MethodInfo sm = run.GetType().GetMethod("SmoothResetMorphs", AnyMember, null, Type.EmptyTypes, null);
				if (sm != null) sm.Invoke(run, null);
			}
			return n + " morph value(s) zeroed";
		}

		// ---- mesh guard: whenever the Person's morph objects were replaced (a package registered / re-read while clothing was being put on), the mesh still carries
		// the old objects' deltas and the new ones add them again - the "blob". VaM's own caller rebuilds the mesh afterwards; a refresh made from here (or from VPB)
		// must do the same. The morph objects' identities are fingerprinted before and after; if they changed, wait for the character's thread and rebuild the mesh.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static int MorphPrint(Atom atom)
		{
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null) return 0;
			int h = 17;
			foreach (string uiName in new string[] { "morphsControlUI", "morphsControlUIAlt" })
			{
				object ui = Member(sel, uiName);
				if (ui == null) continue;
				System.Reflection.MethodInfo gm = ui.GetType().GetMethod("GetMorphs", AnyMember, null, Type.EmptyTypes, null);
				System.Collections.IEnumerable list = gm == null ? null : gm.Invoke(ui, null) as System.Collections.IEnumerable;
				if (list == null) continue;
				foreach (object m in list) if (m != null) h = unchecked(h * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m));
			}
			return h;
		}

		private static int SafePrint(Atom atom) { try { return MorphPrint(atom); } catch { return 0; } }

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static string MeshGuardCore(Atom atom, int before)
		{
			if (before == 0) return "";
			int after = MorphPrint(atom);
			if (after == before) return "";
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			object run = sel == null ? null : RunOf(sel);
			WaitRun(run);
			if (run == null) return "morph objects were replaced (no character run to rebuild the mesh with)";
			System.Reflection.FieldInfo sk = run.GetType().GetField("skinForThread", AnyMember);
			System.Reflection.MethodInfo smooth = run.GetType().GetMethod("SmoothResetMorphs", AnyMember, null, Type.EmptyTypes, null);
			if (smooth != null && (sk == null || sk.GetValue(run) != null)) { smooth.Invoke(run, null); return "morph objects were replaced: mesh rebuilt"; }
			return "morph objects were replaced (could not rebuild the mesh)";
		}

		private string MeshGuard(Atom atom, int before, string where)
		{
			try
			{
				string r = MeshGuardCore(atom, before);
				if (r.Length > 0) Logger.LogInfo("Qvaro Appearance Bridge: " + atom.uid + " (" + where + "): " + r);
				return r;
			}
			catch (Exception e) { return "mesh guard unavailable(" + (e.InnerException ?? e).GetType().Name + ")"; }
		}

		private static string ClearLook(Atom atom) { try { return ClearLookMorphs(atom); } catch (Exception e) { return "unavailable(" + (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message + ")"; } }

		private static readonly System.Text.RegularExpressions.Regex GeomMorphsRx = new System.Text.RegularExpressions.Regex("\"id\"\\s*:\\s*\"geometry\"", System.Text.RegularExpressions.RegexOptions.Compiled);

		// does this file carry a person's whole morph set (a scene's person, an appearance preset)? Then it replaces the shape instead of adding to it.
		private static bool CarriesLook(string reference)
		{
			try
			{
				if (!FileManagerSecure.FileExists(reference, false)) return false;
				string t = FileManagerSecure.ReadAllText(reference);
				return !string.IsNullOrEmpty(t) && GeomMorphsRx.IsMatch(t) && t.IndexOf("\"morphs\"", StringComparison.Ordinal) >= 0;
			}
			catch { return false; }
		}
		// the normal refresh first (VaM compares the package set itself); only when it finds nothing new, the forced one
		private static string Reingest(Atom atom)
		{
			string did = ForceMorph(atom, false);
			if (did.IndexOf("changed=True", StringComparison.Ordinal) < 0) did = ForceMorph(atom, true);
			return did;
		}

		private static bool PresentSafe(Atom atom, string uid) { try { return MorphPresent(atom, uid); } catch { return false; } }

		// VaM's JSON writer may store non-ASCII file names as \uXXXX (Chinese, Japanese, accents...): read them as the real characters before looking anything up.
		// (ASCII escapes such as \u0022 are left alone: they would change the JSON structure.)
		public static string UnescapeUnicode(string text)
		{
			if (string.IsNullOrEmpty(text) || text.IndexOf("\\u", StringComparison.Ordinal) < 0) return text;
			return System.Text.RegularExpressions.Regex.Replace(text, "\\\\u([0-9a-fA-F]{4})", delegate(System.Text.RegularExpressions.Match m)
			{
				int code = Convert.ToInt32(m.Groups[1].Value, 16);
				return code < 128 ? m.Value : ((char)code).ToString();
			});
		}

		private IEnumerator EnsureMorphs(Atom atom, string reference, JSONNode sent)
		{
			morphSummary = "";
			string text = null;
			try { text = FileManagerSecure.FileExists(reference, false) ? FileManagerSecure.ReadAllText(reference) : null; } catch { }
			if (string.IsNullOrEmpty(text)) yield break;
			text = UnescapeUnicode(text);

			// packages the file names that Qvaro's list did not cover (its catalog can be stale): ask the loader, which can only use VPB's own index for these
			System.Reflection.MethodInfo ensure = EnsureMethod();
			int extra = 0;
			if (ensure != null)
			{
				HashSet<string> already = new HashSet<string>();
				for (int i = 0; sent != null && i < sent.Count; i++) already.Add(sent[i]["uid"].Value);
				int n = 0;
				foreach (string uid in Template.RequiredPackages(text, 800))
				{
					if (already.Contains(uid) || Registered(uid)) continue;
					string r = Ask(ensure, uid, "");
					if (r.StartsWith("loaded:")) extra++;
					if ((++n % 6) == 0) yield return null;
				}
				if (extra > 0)
				{
					for (int f = 0; f < 15; f++) yield return null;
					IEnumerator rc2 = RefreshCatalogs(atom, true);
					while (true) { bool more2; try { more2 = rc2.MoveNext(); } catch { break; } if (!more2) break; yield return rc2.Current; }
				}
			}

			List<string> wanted = new List<string>();
			foreach (System.Text.RegularExpressions.Match m in MorphUidRx.Matches(text)) if (!wanted.Contains(m.Groups[1].Value)) wanted.Add(m.Groups[1].Value);
			if (wanted.Count == 0) { if (extra > 0) morphSummary = extra + " more package(s) loaded from the file's own list"; yield break; }

			List<string> missing = new List<string>();
			string forced = "";
			for (int round = 0; round < 4; round++)
			{
				missing.Clear();
				foreach (string u in wanted) if (!PresentSafe(atom, u)) missing.Add(u);
				if (missing.Count == 0) break;
				// the packages those morphs live in must be readable first
				foreach (string u in missing)
				{
					string g = u.Substring(0, u.IndexOf(":/", StringComparison.Ordinal));
					if (ensure != null && !Registered(g)) Ask(ensure, g, "");
				}
				VpbCall("FlushPendingRegistrationsNow", new Type[] { typeof(int) }, new object[] { 4096 });
				yield return null; yield return null;
				forced = Reingest(atom);
				for (int f = 0; f < 20 + round * 20; f++) yield return null;
			}
			missing.Clear();
			foreach (string u in wanted) if (!PresentSafe(atom, u)) missing.Add(u);
			morphSummary = "morphs: " + (wanted.Count - missing.Count) + "/" + wanted.Count + " in the bank" + (forced.Length > 0 ? " (re-read: " + forced + ")" : "")
				+ (missing.Count > 0 ? ", NOT found: " + string.Join(", ", missing.GetRange(0, Math.Min(3, missing.Count)).ToArray()) + (missing.Count > 3 ? ", ..." : "") : "");
			Logger.LogInfo("Qvaro Appearance Bridge: " + morphSummary);
		}

		private IEnumerator RefreshCatalogs(Atom atom, bool newPackages)
		{
			string note = "";
			int fp0 = SafePrint(atom);
			try
			{
				bool vpb = VpbCall("FlushPendingRegistrationsNow", new Type[] { typeof(int) }, new object[] { 4096 }) != null;
				if (vpb)
				{
					// the refresh VPB itself queues after an on-demand registration ("ondemand_register_catalog"): run it now instead of a few seconds later
					object ran = VpbCall("ForceRunPendingCoalescedVamRefresh", new Type[] { typeof(string) }, new object[] { "qvaro_send" });
					note += "VPB refresh=" + (ran == null ? "n/a" : ran.ToString()) + " ";
				}
				else if (newPackages)
				{
					try { NativeRefresh(); note += "FileManager.Refresh "; } catch (Exception e) { note += "FileManager.Refresh-failed(" + e.Message + ") "; }
				}
			}
			catch (Exception e) { note += "refresh-failed(" + e.Message + ") "; }
			yield return null; yield return null;
			try { note += RebuildPerson(atom) + " "; } catch (Exception e) { note += "person-failed(" + e.Message + ") "; }
			yield return null; yield return null;
			try
			{
				object r = VpbCall("EnsurePackageMorphsIngested", new Type[] { typeof(Atom), typeof(string) }, new object[] { atom, "qvaro_send" });
				if (r != null) note += "morphs=" + r + " ";
			}
			catch { }
			for (int f = 0; f < 30; f++) yield return null;
			string guard = MeshGuard(atom, fp0, "catalog rebuild");
			if (guard.Length > 0) note += guard + " ";
			refreshSummary = note.Trim();
			if (refreshSummary.Length > 0) Logger.LogInfo("Qvaro Appearance Bridge: catalogs rebuilt for " + atom.uid + ": " + refreshSummary);
		}

		private string Ask(System.Reflection.MethodInfo ensure, string uid, string path)
		{
			try { return (string)ensure.Invoke(null, new object[] { uid, path }) ?? "missing"; }
			catch (Exception e) { return "failed:" + (e.InnerException ?? e).Message; }
		}

		// ------------------------------------------------------------------ closed loop: read what AppearanceLoader could not find, fix it, load again
		// AppearanceLoader keeps its own list of "Missing:", "Missing Hair:" and "Missing Clothing:" lines (a private text field) and writes "Finished" into
		// its message field when it is done. Whatever the up-front package list missed shows up there, so this does not depend on how the file names things.
		private string loopSummary = "";

		private static JSONStorableString LoaderText(MVRScript s, string name)
		{
			try { System.Reflection.FieldInfo f = s.GetType().GetField(name, AnyMember); return f == null ? null : f.GetValue(s) as JSONStorableString; }
			catch { return null; }
		}

		private static MVRScript FindLoader(MVRPluginManager mgr)
		{
			foreach (MVRPlugin p in SlotsOf(mgr))
			{
				MVRScript sc = ScriptOf(mgr, p);
				if (sc != null && LoaderText(sc, "missingItem") != null && LoaderText(sc, "message") != null) return sc;
			}
			return null;
		}

		// "Missing:X", "Missing Hair:X", "Missing Clothing:X" -> X (X may itself contain ':' as in Pkg.1:/Custom/...)
		public static List<string> MissingItems(string text)
		{
			List<string> l = new List<string>();
			if (string.IsNullOrEmpty(text)) return l;
			foreach (string raw in text.Split('\n'))
			{
				string line = raw.Trim();
				int c = line.IndexOf(':');
				if (c <= 0) continue;
				string head = line.Substring(0, c);
				if (head != "Missing" && head != "Missing Hair" && head != "Missing Clothing") continue;
				string item = line.Substring(c + 1).Trim();
				if (item.Length > 0 && !l.Contains(item)) l.Add(item);
			}
			return l;
		}

		private static bool SameSet(List<string> a, List<string> b)
		{
			if (a == null || b == null || a.Count != b.Count) return false;
			foreach (string x in a) if (!b.Contains(x)) return false;
			return true;
		}

		private string ResolveFile(string kind, string job) { return Path.Combine(Path.Combine(vamRoot, "Qvaro_Data"), "applyvam_" + kind + "_" + job + ".json"); }

		private void WriteResolveRequest(string job, int round, List<string> items)
		{
			try
			{
				JSONClass c = new JSONClass();
				c["job"] = job; c["round"].AsInt = round;
				JSONArray a = new JSONArray();
				foreach (string i in items) a.Add(i);
				c["items"] = a;
				string fin = ResolveFile("resolve", job), tmp = fin + ".tmp";
				File.WriteAllText(tmp, c.ToString(), new UTF8Encoding(false));
				if (File.Exists(fin)) File.Delete(fin);
				File.Move(tmp, fin);
			}
			catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: resolve request: " + e.Message); }
		}

		private JSONNode ReadResolved(string job, int round)
		{
			try
			{
				string f = ResolveFile("resolved", job);
				if (!File.Exists(f)) return null;
				JSONNode n = JSON.Parse(File.ReadAllText(f));
				if (n == null || n["round"].AsInt != round) return null;
				return n["packages"];
			}
			catch { return null; }
		}

		private IEnumerator Drain(IEnumerator it)
		{
			while (true)
			{
				bool more;
				try { more = it.MoveNext(); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: " + e); yield break; }
				if (!more) yield break;
				yield return it.Current;
			}
		}

		private IEnumerator ClosedLoop(string job, Atom atom, MVRPluginManager mgr, List<Op> ops, string reference, string title)
		{
			loopSummary = "";
			MVRScript loader = FindLoader(mgr);
			if (loader == null) yield break;   // not an AppearanceLoader-shaped template: nothing to read
			JSONStorableString msg = LoaderText(loader, "message"), miss = LoaderText(loader, "missingItem");
			System.Reflection.MethodInfo ensure = EnsureMethod();
			List<string> missing = new List<string>(), previous = null;
			int rounds = 0; bool finished = false;
			string stopped = "";
			for (int round = 0; ; round++)
			{
				// the load that was just started says "Processing" at once; wait for its "Finished"
				float guard = Time.unscaledTime + 3f;
				while (Time.unscaledTime < guard && (msg.val ?? "").Contains("Finished")) yield return null;
				float until = Time.unscaledTime + cfgLoopFinish.Value;
				while (Time.unscaledTime < until && !(msg.val ?? "").Contains("Finished")) yield return null;
				finished = (msg.val ?? "").Contains("Finished");
				for (int f = 0; f < 10; f++) yield return null;
				missing = MissingItems(miss.val);
				if (!finished) { stopped = "AppearanceLoader did not report Finished in " + (int)cfgLoopFinish.Value + " s"; break; }
				if (missing.Count == 0) break;
				if (round >= cfgLoopRounds.Value) { stopped = "gave up after " + round + " retry round(s)"; break; }
				if (previous != null && SameSet(previous, missing)) { stopped = "the retry changed nothing"; break; }
				previous = missing;
				rounds++;
				Status(job, "running", "'" + title + "': " + missing.Count + " item(s) missing, round " + rounds + ": looking them up...");

				// 1. packages the lines name outright: VPB can often find them alone
				int direct = 0; bool morphs = false;
				foreach (string it in missing)
				{
					if (it.EndsWith(".vmi", StringComparison.OrdinalIgnoreCase)) morphs = true;
					int c = it.IndexOf(":/", StringComparison.Ordinal);
					if (c > 0 && ensure != null)
					{
						string g = it.Substring(0, c);
						if (!Registered(g) && Ask(ensure, g, "").StartsWith("loaded:")) direct++;
					}
				}

				// 2. Qvaro looks the rest up in its catalog (the answer names a package and its file)
				WriteResolveRequest(job, rounds, missing);
				JSONNode packages = null;
				float wait = Time.unscaledTime + cfgResolveWait.Value; int tick = 0;
				while (Time.unscaledTime < wait) { if ((tick++ % 8) == 0) { packages = ReadResolved(job, rounds); if (packages != null) break; } yield return null; }
				TryDelete(ResolveFile("resolve", job)); TryDelete(ResolveFile("resolved", job));

				// 3. load them, tell the Person, load the look again
				int viaQvaro = 0;
				if (packages != null && packages.Count > 0)
				{
					hotSummary = ""; lastHotLoaded = 0;
					IEnumerator hl = Drain(HotLoad(packages));
					while (hl.MoveNext()) yield return hl.Current;
					viaQvaro = lastHotLoaded;
				}
				if (direct + viaQvaro == 0 && !morphs) { stopped = packages == null ? "Qvaro did not answer and VPB knows none of them" : "nothing more could be loaded"; break; }
				IEnumerator rc = Drain(RefreshCatalogs(atom, true));
				while (rc.MoveNext()) yield return rc.Current;
				if (morphs)
				{
					string did = Reingest(atom);
					for (int f = 0; f < 40; f++) yield return null;
					if (cfgVerbose.Value) Logger.LogInfo("Qvaro Appearance Bridge: morph bank re-read: " + did);
				}
				Logger.LogInfo("Qvaro Appearance Bridge: round " + rounds + ": " + missing.Count + " missing, " + direct + " package(s) found directly, " + viaQvaro + " through Qvaro; loading the look again");
				for (int i = 0; i < ops.Count; i++)
				{
					if (ops[i].Kind != OpKind.Action) continue;
					IEnumerator again = RunOp(atom, mgr, ops[i]);
					while (true)
					{
						bool more;
						try { more = again.MoveNext(); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: reload: " + e.Message); break; }
						if (!more) break;
						if (again.Current is string) continue;
						yield return again.Current;
					}
				}
			}
			string rest = missing.Count == 0 ? "" : missing.Count + " still missing (" + string.Join(", ", missing.GetRange(0, Math.Min(3, missing.Count)).ToArray()) + (missing.Count > 3 ? ", ..." : "") + ")";
			if (missing.Count == 0 && finished) loopSummary = rounds == 0 ? "AppearanceLoader reports nothing missing" : "everything found after " + rounds + " retry round(s)";
			else loopSummary = rest + (stopped.Length > 0 ? "; " + stopped : "");
			Logger.LogInfo("Qvaro Appearance Bridge: closed loop: " + loopSummary);
		}

		// ------------------------------------------------------------------ clothing tab: put ONE clothing item (or clothing preset) on a female Person, changing nothing else
		// Everything is done through reflection on VaM's own clothing members so a missing member shows up as a clear message, never a crash.
		private string clothSummary = "", clothFail;

		private static object Member(object o, string name)
		{
			if (o == null) return null;
			try
			{
				System.Reflection.FieldInfo f = o.GetType().GetField(name, AnyMember | System.Reflection.BindingFlags.FlattenHierarchy);
				if (f != null) return f.GetValue(o);
				System.Reflection.PropertyInfo pr = o.GetType().GetProperty(name, AnyMember);
				if (pr != null) return pr.GetValue(o, null);
			}
			catch { }
			return null;
		}

		private static string Str(object o, string name) { object v = Member(o, name); return v == null ? "" : v.ToString(); }

		// "Pkg.3:/Custom/Clothing/x.vam" vs what VaM keeps for a loaded item. The package version may differ; the package name and the file must not.
		public static bool SamePath(string a, string b)
		{
			if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
			a = a.Replace('\\', '/'); b = b.Replace('\\', '/');
			if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
			int ia = a.IndexOf(":/", StringComparison.Ordinal), ib = b.IndexOf(":/", StringComparison.Ordinal);
			if (ia < 0 || ib < 0) return false;
			if (!string.Equals(a.Substring(ia + 2), b.Substring(ib + 2), StringComparison.OrdinalIgnoreCase)) return false;
			return string.Equals(PackageName(a.Substring(0, ia)), PackageName(b.Substring(0, ib)), StringComparison.OrdinalIgnoreCase);
		}

		private static string PackageName(string uid)
		{
			int d = uid.LastIndexOf('.');
			if (d <= 0) return uid;
			string v = uid.Substring(d + 1);
			int n; bool ver = v == "latest" || int.TryParse(v, out n);
			return ver ? uid.Substring(0, d) : uid;
		}

		private static System.Collections.IEnumerable ClothingOf(DAZCharacterSelector sel) { return Member(sel, "clothingItems") as System.Collections.IEnumerable; }

		private static object FindClothing(DAZCharacterSelector sel, string reference, string uidHint)
		{
			System.Collections.IEnumerable all = ClothingOf(sel);
			if (all == null) return null;
			object byUid = null;
			foreach (object it in all)
			{
				if (it == null) continue;
				if (SamePath(Str(it, "dynamicRuntimeLoadPath"), reference)) return it;
				if (byUid == null && uidHint.Length > 0 && (Str(it, "uid") == uidHint || Str(it, "uid").EndsWith(uidHint, StringComparison.OrdinalIgnoreCase))) byUid = it;
			}
			return byUid;
		}

		private static List<string> ActiveClothing(DAZCharacterSelector sel)
		{
			List<string> l = new List<string>();
			System.Collections.IEnumerable all = ClothingOf(sel);
			if (all != null) foreach (object it in all) if (it != null && Str(it, "active") == "True") l.Add(Str(it, "uid"));
			return l;
		}

		private static bool CallSetActive(DAZCharacterSelector sel, object item, bool on)
		{
			foreach (System.Reflection.MethodInfo m in sel.GetType().GetMethods())
			{
				if (m.Name != "SetActiveClothingItem") continue;
				System.Reflection.ParameterInfo[] ps = m.GetParameters();
				if (ps.Length < 2 || ps[0].ParameterType == typeof(string) || !ps[0].ParameterType.IsInstanceOfType(item)) continue;
				object[] args = new object[ps.Length];
				args[0] = item; args[1] = on;
				for (int i = 2; i < ps.Length; i++) args[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
				m.Invoke(sel, args);
				return true;
			}
			return false;
		}

		// a clothing preset (.vap) reduced to "put these items on": only the clothing list of the geometry storable (items marked enabled), plus the settings
		// belonging to those items. Nothing that turns something off, no skin / morphs / hair / physics entries.
		private static JSONClass ClothingOnly(JSONClass src, out List<string> ids)
		{
			ids = new List<string>();
			JSONClass res = new JSONClass();
			JSONArray store = new JSONArray();
			JSONArray keep = new JSONArray();
			JSONNode storables = src["storables"];
			if (storables == null) return res;
			foreach (JSONNode st in storables.AsArray)
			{
				if (st["id"].Value != "geometry" || st["clothing"] == null) continue;
				foreach (JSONNode c in st["clothing"].AsArray)
				{
					if (!c["enabled"].AsBool) continue;
					keep.Add(c);
					string id = c["id"].Value.Length > 0 ? c["id"].Value : c["name"].Value;
					if (id.Length > 0) ids.Add(id);
				}
			}
			if (keep.Count == 0) return res;
			JSONClass geo = new JSONClass(); geo["id"] = "geometry"; geo["clothing"] = keep;
			store.Add(geo);
			foreach (JSONNode st in storables.AsArray)
			{
				string sid = st["id"].Value;
				if (sid == "geometry") continue;
				foreach (string id in ids) if (sid.StartsWith(id, StringComparison.Ordinal)) { store.Add(st); break; }
			}
			res["id"] = src["id"].Value.Length > 0 ? src["id"].Value : "Person";
			res["storables"] = store;
			return res;
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static string NormId(string id) { try { return FileManager.NormalizeID(id); } catch { return id; } }

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static object GetItem(DAZCharacterSelector sel, string id) { try { return sel.GetClothingItem(NormId(id)); } catch { return null; } }

		// merge-apply a reduced clothing preset: mergeRestore stops VaM from clearing all other clothing first
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static void MergeApply(Atom atom, DAZCharacterSelector sel, JSONClass only)
		{
			bool had = sel.mergeRestore;
			try
			{
				sel.mergeRestore = true;
				atom.Restore(only, true, true, false, null, false, false, false, false);
				atom.LateRestore(only, true, true, false, false, false, false);
			}
			finally { sel.mergeRestore = had; }
		}

		private IEnumerator ApplyClothing(Atom atom, string reference, string uidHint, JSONNode packages)
		{
			clothSummary = ""; clothFail = null;
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null) { clothFail = "'" + atom.uid + "' has no clothing selector"; yield break; }
			bool preset = reference.EndsWith(".vap", StringComparison.OrdinalIgnoreCase);
			List<string> before = ActiveClothing(sel);
			object item = null;
			List<string> ids = new List<string>();

			if (!preset)
			{
				// the item shows up in the Person's list only after VaM has re-read the package: ask again a few times
				for (int attempt = 0; attempt < 6 && item == null; attempt++)
				{
					item = FindClothing(sel, reference, uidHint);
					if (item != null) break;
					if (attempt == 1 || attempt == 3) { try { RebuildPerson(atom); } catch { } }
					for (int f = 0; f < 20; f++) yield return null;
				}
				if (item == null) { clothFail = "VaM does not list this clothing item for '" + atom.uid + "' (" + reference + "). Is the package intact and is it a clothing item for women?"; yield break; }
				string g = Str(item, "gender");
				if (g.Length > 0 && !g.Equals("Female", StringComparison.OrdinalIgnoreCase)) { clothFail = "that item is " + g.ToLowerInvariant() + " clothing; nothing was changed"; yield break; }
				if (Str(item, "active") == "True") { clothSummary = "already worn by " + atom.uid + "; nothing changed"; yield break; }
				bool ok = false;
				try { ok = CallSetActive(sel, item, true); } catch (Exception e) { clothFail = "VaM refused to put it on: " + (e.InnerException != null ? e.InnerException.Message : e.Message); }
				if (clothFail != null) yield break;
				if (!ok) { clothFail = "this VaM has no SetActiveClothingItem to call"; yield break; }
			}
			else
			{
				JSONClass only = null;
				try
				{
					JSONNode n = SuperController.singleton.LoadJSON(reference);
					if (n == null) throw new Exception("could not read it");
					only = ClothingOnly(n.AsObject, out ids);
				}
				catch (Exception e) { clothFail = "clothing preset '" + reference + "': " + e.Message; }
				if (clothFail != null) yield break;
				if (ids.Count == 0) { clothFail = "that preset does not switch any clothing on; nothing was changed"; yield break; }
				// every item the preset names must be known to the Person first; wait for the stragglers, never apply half a preset
				List<string> unknown = new List<string>();
				for (int attempt = 0; attempt < 6; attempt++)
				{
					unknown.Clear();
					foreach (string id in ids) { object it = null; try { it = GetItem(sel, id); } catch { } if (it == null) unknown.Add(id); }
					if (unknown.Count == 0) break;
					if (attempt == 1 || attempt == 3) { try { RebuildPerson(atom); } catch { } }
					for (int f = 0; f < 20; f++) yield return null;
				}
				if (unknown.Count > 0) { clothFail = unknown.Count + " item(s) of the preset are not known to VaM yet (" + string.Join(", ", unknown.GetRange(0, Math.Min(3, unknown.Count)).ToArray()) + "); nothing was changed"; yield break; }
				try { MergeApply(atom, sel, only); }
				catch (Exception e) { clothFail = "VaM could not apply the preset: " + (e.InnerException != null ? e.InnerException.Message : e.Message); }
				if (clothFail != null) yield break;
			}

			for (int f = 0; f < 15; f++) yield return null;
			List<string> after = ActiveClothing(sel);
			List<string> added = new List<string>(), removed = new List<string>();
			foreach (string a in after) if (!before.Contains(a)) added.Add(a);
			foreach (string b in before) if (!after.Contains(b)) removed.Add(b);
			bool worn = false;
			if (!preset) worn = Str(item, "active") == "True"; else foreach (string id in ids) { object it = null; try { it = GetItem(sel, id); } catch { } if (it != null && Str(it, "active") == "True") { worn = true; break; } }
			if (!worn) { clothFail = "VaM accepted the request but the clothing is not switched on afterwards"; yield break; }
			clothSummary = "put on " + atom.uid + ": " + added.Count + " piece(s) added" + (removed.Count > 0 ? ", " + removed.Count + " swapped out of the same region (" + string.Join(", ", removed.GetRange(0, Math.Min(3, removed.Count)).ToArray()) + ")" : "") + "; the rest of the outfit is untouched";
			Logger.LogInfo("Qvaro Appearance Bridge: clothing " + reference + " -> " + clothSummary);
		}

		// ------------------------------------------------------------------ one request
		private void Status(string job, string state, string message)
		{
			try
			{
				JSONClass c = new JSONClass();
				c["job"] = job; c["state"] = state; c["message"] = message;
				File.WriteAllText(Path.Combine(Path.Combine(vamRoot, "Qvaro_Data"), "applyvam_status_" + job + ".json"), c.ToString(), new UTF8Encoding(false));
			}
			catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: status file: " + e.Message); }
			if (cfgVerbose.Value || state != "running") Logger.LogInfo("Qvaro Appearance Bridge [" + job + "] " + state + ": " + message);
		}

		private IEnumerator Run(JSONNode req)
		{
			string job = req["job"] == null || req["job"].Value.Length == 0 ? "job" : req["job"].Value;
			foreach (char ch in Path.GetInvalidFileNameChars()) job = job.Replace(ch, '_');
			string fail = null, reference = req["ref"].Value, title = req["title"].Value.Length > 0 ? req["title"].Value : req["ref"].Value;
			string kind = null;
			Atom atom = null; MVRPluginManager mgr = null; List<Op> ops = null;
			try
			{
				Status(job, "running", "Sending '" + title + "' to VaM...");
				if (!Template.SaneReference(reference)) fail = "not a VaM file reference: '" + reference + "'";
				if (fail == null) { kind = Template.KindOf(reference, req["kind"].Value); if (kind.Length == 0) fail = "unknown kind of file: '" + reference + "'"; }
				if (fail == null && kind != "clothing") fail = LoadTemplate();
			}
			catch (Exception e) { fail = e.Message; Logger.LogWarning(e.ToString()); }

			string needs = "";
			if (fail == null && cfgHotLoad.Value)
			{
				hotSummary = "";
				Status(job, "running", "Making the packages '" + title + "' needs available...");
				IEnumerator hot = HotLoad(req["packages"]);
				while (true)
				{
					bool more;
					try { more = hot.MoveNext(); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: requirements: " + e); break; }
					if (!more) break;
					yield return hot.Current;
				}
				needs = hotSummary;
			}

			try
			{
				if (fail == null && kind != "clothing" && !FileManagerSecure.FileExists(reference, false)) fail = "VaM cannot see '" + reference + "' (is the package enabled? did VaM finish scanning it?)" + (needs.Length > 0 ? " " + needs : "");
				if (fail == null)
				{
					string why;
					atom = PickTarget(req["atom"].Value, out why);
					if (atom == null) fail = why;
				}
				if (fail == null && kind != "clothing") { mgr = FindManager(atom); if (mgr == null) fail = "'" + atom.uid + "' has no plugin manager"; }
				if (fail == null && kind != "clothing") ops = Template.Fill(template, kind, reference);
			}
			catch (Exception e) { fail = e.Message; Logger.LogWarning(e.ToString()); }

			if (fail == null && kind != "clothing" && cfgClearMorphs.Value && CarriesLook(reference))
			{
				Status(job, "running", "Clearing the previous look's morphs on " + atom.uid + "...");
				string cleared = ClearLook(atom);
				Logger.LogInfo("Qvaro Appearance Bridge: previous look cleared on " + atom.uid + ": " + cleared);
				for (int f = 0; f < 10; f++) yield return null;
			}

			if (fail == null && req["packages"] != null && req["packages"].Count > 0)
			{
				Status(job, "running", "Telling " + atom.uid + " about the new packages...");
				IEnumerator rc = RefreshCatalogs(atom, true);
				while (true)
				{
					bool more;
					try { more = rc.MoveNext(); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: catalogs: " + e); break; }
					if (!more) break;
					yield return rc.Current;
				}
			}

			if (fail == null && kind == "clothing")
			{
				// one item, or several selected in Qvaro's clothing tab ("items": [{ref, uid}]): each is handled on its own, one failing never undoes the others
				List<string[]> list = new List<string[]>();
				if (req["items"] != null && req["items"].Count > 0) { foreach (JSONNode n in req["items"].AsArray) if (n["ref"].Value.Length > 0 && Template.SaneReference(n["ref"].Value)) list.Add(new string[] { n["ref"].Value, n["uid"].Value }); }
				if (list.Count == 0) list.Add(new string[] { reference, req["uid"].Value });
				List<string> okNotes = new List<string>(), bad = new List<string>();
				int worn = 0;
				for (int k = 0; k < list.Count; k++)
				{
					string one = list[k][0];
					string shortName = one.Substring(one.LastIndexOf('/') + 1);
					Status(job, "running", "Putting " + (list.Count > 1 ? (k + 1) + "/" + list.Count + " " : "") + "'" + (list.Count > 1 ? shortName : title) + "' on " + atom.uid + "...");
					clothFail = null; clothSummary = "";
					if (!FileManagerSecure.FileExists(one, false)) clothFail = "VaM cannot see it (is the package enabled?)";
					else
					{
						int fpCloth = SafePrint(atom);
						IEnumerator cw = ApplyClothing(atom, one, list[k][1], req["packages"]);
						while (true)
					{
						bool more;
						try { more = cw.MoveNext(); } catch (Exception e) { clothFail = e.Message; Logger.LogWarning(e.ToString()); break; }
						if (!more) break;
						yield return cw.Current;
					}
						MeshGuard(atom, fpCloth, "clothing");
					}
					if (clothFail != null) bad.Add(shortName + ": " + clothFail); else { worn++; okNotes.Add(clothSummary); }
				}
				string tail = needs.Length > 0 ? "; " + needs : "";
				if (list.Count == 1)
				{
					if (bad.Count > 0) Status(job, "error", "'" + title + "': " + bad[0].Substring(bad[0].IndexOf(": ") + 2) + (needs.Length > 0 ? " (" + needs + ")" : ""));
					else Status(job, "done", "'" + title + "' " + okNotes[0] + tail);
				}
				else if (worn == 0) Status(job, "error", "none of the " + list.Count + " items could be put on: " + string.Join("; ", bad.ToArray()) + tail);
				else Status(job, "done", worn + " of " + list.Count + " items put on " + atom.uid + (bad.Count > 0 ? "; NOT put on: " + string.Join("; ", bad.ToArray()) : "") + "; the rest of the outfit is untouched" + tail);
				busy = false;
				yield break;
			}

			string morphNote = "";
			if (fail == null && cfgHotLoad.Value && kind != "clothing")
			{
				IEnumerator mm = EnsureMorphs(atom, reference, req["packages"]);
				while (true)
				{
					bool more;
					try { more = mm.MoveNext(); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: morphs: " + e); break; }
					if (!more) break;
					yield return mm.Current;
				}
				morphNote = morphSummary;
			}

			if (fail == null)
			{
				Logger.LogInfo("Qvaro Appearance Bridge: '" + title + "' (" + kind + ") -> " + atom.uid + " with template " + templateName);
				for (int i = 0; i < ops.Count && fail == null; i++)
				{
					Op op = ops[i];
					Status(job, "running", "Step " + (i + 1) + "/" + ops.Count + ": " + op);
					string warn = null;
					IEnumerator step = RunOp(atom, mgr, op);
					while (true)
					{
						bool more;
						try { more = step.MoveNext(); }
						catch (Exception e) { fail = op + ": " + e.Message; Logger.LogWarning(e.ToString()); break; }
						if (!more) break;
						if (step.Current is string) { string s = (string)step.Current; if (s.StartsWith("!")) { fail = op + ": " + s.Substring(1); break; } warn = s; continue; }
						yield return step.Current;
					}
					if (warn != null && cfgVerbose.Value) Logger.LogInfo("Qvaro Appearance Bridge: " + op + ": " + warn);
					for (int f = 0; f < 2 && fail == null; f++) yield return null;
				}
			}

			string loopNote = "";
			if (fail == null && cfgLoop.Value)
			{
				IEnumerator cl = Drain(ClosedLoop(job, atom, mgr, ops, reference, title));
				while (cl.MoveNext()) yield return cl.Current;
				loopNote = loopSummary;
			}

			if (fail != null) Status(job, "error", fail);
			else Status(job, "done", "'" + title + "' sent to " + atom.uid + " (AppearanceLoader is loading it now)" + (needs.Length > 0 ? "; " + needs : "") + (morphNote.Length > 0 ? "; " + morphNote : "") + (loopNote.Length > 0 ? "; " + loopNote : ""));
			busy = false;
		}

		// the five kinds of UIAssist step the template can contain. A string yielded starting with "!" fails the request; another string is a warning.
		private IEnumerator RunOp(Atom atom, MVRPluginManager mgr, Op op)
		{
			switch (op.Kind)
			{
				case OpKind.Unload:
				{
					List<string> uids = new List<string>();
					foreach (MVRPlugin p in SlotsOf(mgr)) if (SlotMatches(mgr, p, op.PluginType)) uids.Add(p.uid);
					for (int i = 0; i < uids.Count; i++) mgr.RemovePluginWithUID(uids[i]);
					if (uids.Count > 0) for (int f = 0; f < 4; f++) yield return null;
					yield break;
				}
				case OpKind.Load:
				{
					foreach (PluginLoad pl in op.Loads)
					{
						string url = pl.UseLatest ? Template.LatestFile(pl.FilePath, NewestUid) : pl.FilePath;
						string group = Template.GroupOf(url);
						if (pl.SingleInstance && group.Length > 0)
						{
							bool have = false;
							foreach (MVRPlugin p in SlotsOf(mgr)) if (Template.GroupOf(UrlOf(p)) == group && ScriptOf(mgr, p) != null) have = true;
							if (have) { yield return "already loaded: " + group; continue; }
						}
						MVRPlugin slot = mgr.CreatePlugin();
						if (slot == null || slot.pluginURLJSON == null) { yield return "!VaM could not create a plugin slot"; yield break; }
						slot.pluginURLJSON.val = url;
						float until = Time.unscaledTime + cfgTimeout.Value;
						while (ScriptOf(mgr, slot) == null && Time.unscaledTime < until) yield return null;
						if (ScriptOf(mgr, slot) == null) { yield return "!" + url + " did not start (plugin security prompt? see VaM's message log)"; yield break; }
						for (int f = 0; f < 12; f++) yield return null;   // let its Init finish
					}
					yield break;
				}
				default:
				{
					if (op.Kind == OpKind.Unknown) { yield return "unsupported step type"; yield break; }
					List<MVRScript> scripts = new List<MVRScript>();
					foreach (MVRPlugin p in SlotsOf(mgr)) if (SlotMatches(mgr, p, op.PluginType) && ScriptOf(mgr, p) != null) scripts.Add(ScriptOf(mgr, p));
					if (scripts.Count == 0) { yield return "!plugin '" + op.PluginType + "' is not loaded on " + atom.uid; yield break; }
					foreach (MVRScript s in scripts)
					{
						foreach (PluginVar v in op.Vars)
						{
							string w = SetVar(s, v);
							if (w != null) yield return w;
						}
						string param = op.Param;
						if (param.Length == 0 || param == "No Actions available") continue;
						if (op.Kind == OpKind.SetBoolTrue)
						{
							JSONStorableBool b = s.GetBoolJSONParam(param);
							if (b == null) yield return "!the plugin has no switch '" + param + "'";
							else b.val = true;
						}
						else if (op.Kind == OpKind.Action)
						{
							JSONStorableAction a = s.GetAction(param);
							if (a == null || a.actionCallback == null) { yield return "!the plugin has no action '" + param + "'"; yield break; }
							a.actionCallback();
						}
					}
					yield break;
				}
			}
		}

		private static string SetVar(MVRScript s, PluginVar v)
		{
			switch (v.Type)
			{
				case "BOOL":
				{
					JSONStorableBool b = s.GetBoolJSONParam(v.Name);
					if (b == null) return "no switch '" + v.Name + "'";
					b.val = string.Equals(v.Value, "true", StringComparison.OrdinalIgnoreCase); return null;
				}
				case "FLOAT":
				{
					JSONStorableFloat f = s.GetFloatJSONParam(v.Name);
					float x;
					if (f == null) return "no number '" + v.Name + "'";
					if (float.TryParse(v.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) f.val = x; return null;
				}
				case "STRINGCHOOSER":
				{
					JSONStorableStringChooser c = s.GetStringChooserJSONParam(v.Name);
					if (c == null) return "no list '" + v.Name + "'";
					c.val = v.Value; return null;
				}
				case "URL":
				{
					JSONStorableUrl u = s.GetUrlJSONParam(v.Name);
					if (u != null) { u.val = v.Value; return null; }
					JSONStorableString us = s.GetStringJSONParam(v.Name);
					if (us == null) return "no url '" + v.Name + "'";
					us.val = v.Value; return null;
				}
				default:
				{
					JSONStorableString t = s.GetStringJSONParam(v.Name);
					if (t == null) { JSONStorableUrl u2 = s.GetUrlJSONParam(v.Name); if (u2 != null) { u2.val = v.Value; return null; } return "no text '" + v.Name + "'"; }
					t.val = v.Value; return null;
				}
			}
		}
	}
}
