using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using SimpleJSON;
using UnityEngine;

namespace ZeroT.ClosetEffects
{
	// Lets the VaM Closet app drive two of Mxx's plugins on a female Person, only for the clothing that is ON her right now:
	//   Mxx.ClothingDissolve  - a "Dissolve" slider for everything worn, or its own value for one worn piece
	//   Mxx.ClothingRipper    - rip a worn piece (or every unlocked, rippable worn piece) and put it back together again
	// The plugins themselves are not changed; this talks to them through their registered storables (and, for the one-piece dissolve, the fields
	// the plugin keeps for its own picker). If a Person does not have the plugin yet it is added to her plugin list first (AutoAdd).
	//
	//   <VaM>\Qvaro_Data\fx_queue\<job>.json   {job, action: dissolve|rip|restore|ensure, atom, item?, items?[], value?, which?}
	//   <VaM>\Qvaro_Data\clothing_fx_state.json  per female Person: dissolve {present, value, items[{name,value}]}, ripper {present, items[], selected}
	//   <VaM>\Qvaro_Data\applyvam_status_<job>.json  the result (same file the other Closet requests use)
	// Safety: nothing here touches a piece that is not worn, a locked piece is never ripped, and a piece without cloth simulation is refused with a reason.
	[BepInPlugin("com.zerot.closeteffects", "Closet Effects", "1.0.0")]
	public sealed class ClosetEffectsPlugin : BaseUnityPlugin
	{
		private const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		private ConfigEntry<bool> cfgActive, cfgAutoAdd;
		private ConfigEntry<string> cfgDissolveUrl, cfgRipperUrl;
		private string qdata;
		private float nextPoll, nextState;
		private string lastSig = "";
		private readonly HashSet<string> busy = new HashSet<string>();

		private void Awake()
		{
			cfgActive = Config.Bind<bool>("General", "Active", true, "Listen for the Closet app's dissolve / rip requests.");
			cfgAutoAdd = Config.Bind<bool>("General", "AutoAddPlugins", true, "When a Person lacks ClothingDissolve / ClothingRipper, add it to her plugin list the first time it is needed.");
			cfgDissolveUrl = Config.Bind<string>("Plugins", "DissolveUrl", "Mxx.ClothingDissolve.1:/Custom/Scripts/ClothingDissolve/ClothingDissolve.cs", "ClothingDissolve script to add.");
			cfgRipperUrl = Config.Bind<string>("Plugins", "RipperUrl", "Mxx.ClothingRipper.16:/Custom/Scripts/ClothingRipper/ClothingRipper.cslist", "ClothingRipper script to add.");
			qdata = System.IO.Path.Combine(Paths.GameRootPath, "Qvaro_Data");
		}

		// ------------------------------------------------------------------ small helpers
		private static bool Female(Atom a, out DAZCharacterSelector cs)
		{
			cs = null;
			if (a == null || a.type != "Person") return false;
			cs = a.GetStorableByID("geometry") as DAZCharacterSelector;
			return cs != null && cs.gender == DAZCharacterSelector.Gender.Female && cs.clothingItems != null;
		}

		private static JSONStorable FindDissolve(Atom a)
		{
			foreach (string id in a.GetStorableIDs())
				if (id.EndsWith("_ClothingDissolve", StringComparison.Ordinal)) { JSONStorable s = a.GetStorableByID(id); if (s != null && s.GetFloatJSONParam("Dissolve") != null) return s; }
			return null;
		}

		private static JSONStorable FindRipper(Atom a)
		{
			foreach (string id in a.GetStorableIDs())
				if (id.EndsWith("_ClothingRipper", StringComparison.Ordinal)) { JSONStorable s = a.GetStorableByID(id); if (s != null && s.GetStringChooserJSONParam("Selected Clothing") != null) return s; }
			return null;
		}

		private static object Field(object o, string name) { try { FieldInfo f = o.GetType().GetField(name, AnyInst); return f == null ? null : f.GetValue(o); } catch { return null; } }

		private static void Write(string dir, string name, string text)
		{
			System.IO.Directory.CreateDirectory(dir);
			string path = System.IO.Path.Combine(dir, name);
			System.IO.File.WriteAllText(path + ".tmp", text, new UTF8Encoding(false));
			System.IO.File.Copy(path + ".tmp", path, true);
			System.IO.File.Delete(path + ".tmp");
		}

		private void Status(string job, string state, string message)
		{
			try { JSONClass c = new JSONClass(); c["job"] = job; c["state"] = state; c["message"] = message; Write(qdata, "applyvam_status_" + job + ".json", c.ToString()); } catch { }
			if (state != "running") Logger.LogInfo("Closet Effects [" + job + "] " + state + ": " + message);
		}

		// "Dress (2)" -> the choice that belongs to this worn piece
		private static string MatchName(IList<string> choices, string display)
		{
			if (choices == null || string.IsNullOrEmpty(display)) return null;
			foreach (string c in choices) if (string.Equals(c, display, StringComparison.OrdinalIgnoreCase)) return c;
			string hit = null; int n = 0;
			foreach (string c in choices) if (c != null && c.StartsWith(display + " (", StringComparison.OrdinalIgnoreCase)) { if (hit == null) hit = c; n++; }
			if (n == 1) return hit;
			hit = null; n = 0;
			foreach (string c in choices) if (c != null && c.Length >= 4 && (c.IndexOf(display, StringComparison.OrdinalIgnoreCase) >= 0 || display.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0)) { hit = c; n++; }
			return n == 1 ? hit : null;
		}

		private static string Norm(string s) { StringBuilder b = new StringBuilder(); if (s != null) foreach (char c in s) if (char.IsLetterOrDigit(c)) b.Append(char.ToLowerInvariant(c)); return b.ToString(); }

		// ClothingDissolve names a piece "<creator folder>:<file name>" (e.g. "Isaaccccc:FishnetDress"), not by its display name
		private static string DissolveMatch(IList<string> choices, DAZClothingItem it)
		{
			if (choices == null || it == null) return null;
			string direct = MatchName(choices, it.displayName);
			if (direct != null) return direct;
			string uid = it.uid ?? ""; int i = uid.IndexOf(":/"); string path = i >= 0 ? uid.Substring(i + 2) : uid;
			string[] seg = path.Split('/'); string file = seg.Length > 0 ? System.IO.Path.GetFileNameWithoutExtension(seg[seg.Length - 1]) : "";
			int ci = Array.IndexOf(seg, "Clothing"); string creator = ci >= 0 && ci + 2 < seg.Length - 1 ? seg[ci + 2] : "";
			if (creator.Length > 0 && file.Length > 0) foreach (string c in choices) if (string.Equals(c, creator + ":" + file, StringComparison.OrdinalIgnoreCase)) return c;
			string hit = null; int n = 0, hn = 0; string nf = Norm(file), nd = Norm(it.displayName);
			foreach (string c in choices)
			{
				if (c == null) continue;
				string tail = c.Substring(c.LastIndexOf(':') + 1), nt = Norm(tail);
				if (nt.Length > 0 && (nt == nf || nt == nd)) { hit = c; n++; }
			}
			if (n == 1) return hit;
			hit = null;
			foreach (string c in choices) { string nt = Norm(c.Substring(c.LastIndexOf(':') + 1)); if (nt.Length >= 4 && (nt == nf || nt == nd)) { hit = c; hn++; } }
			return hn == 1 ? hit : null;
		}

		private static List<string> Choices(JSONStorableStringChooser ch) { return ch == null || ch.choices == null ? new List<string>() : new List<string>(ch.choices); }

		// pieces the Closet marks as locked (the bridge writes them into worn_clothing.json)
		private HashSet<string> LockedNames(string atomUid)
		{
			HashSet<string> r = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				string p = System.IO.Path.Combine(qdata, "worn_clothing.json");
				if (!System.IO.File.Exists(p)) return r;
				JSONNode d = JSON.Parse(System.IO.File.ReadAllText(p));
				foreach (JSONNode a in d["atoms"].AsArray)
				{
					if (a["uid"].Value != atomUid) continue;
					foreach (JSONNode it in a["items"].AsArray) if (it["locked"].Value == "true") r.Add(it["name"].Value);
				}
			}
			catch { }
			return r;
		}

		private static List<DAZClothingItem> Worn(DAZCharacterSelector cs)
		{
			List<DAZClothingItem> l = new List<DAZClothingItem>();
			foreach (DAZClothingItem it in cs.clothingItems) if (it != null && it.active && !string.IsNullOrEmpty(it.displayName)) l.Add(it);
			return l;
		}

		// The Closet app touches Qvaro_Data\closet_alive.txt while its window is open and visible. Without it (app closed / minimised) this plugin does no Closet work at all.
		private float aliveCheck; private bool aliveCache;
		private static bool AppAliveFile(string dir)
		{
			try { string p = System.IO.Path.Combine(dir, "closet_alive.txt"); return System.IO.File.Exists(p) && (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(p)).TotalSeconds < 8.0; }
			catch { return false; }
		}
		private bool AppAlive(float now, string dir) { if (now >= aliveCheck) { aliveCheck = now + 1f; aliveCache = AppAliveFile(dir); } return aliveCache; }

		// ------------------------------------------------------------------ queue + state
		private void Update()
		{
			if (!cfgActive.Value || qdata == null) return;
			float now = Time.unscaledTime;
			if (!AppAlive(now, qdata)) { if (now >= nextPoll) nextPoll = now + 1f; return; }
			if (now >= nextPoll)
			{
				nextPoll = now + 0.3f;
				try { Poll(); } catch (Exception e) { Logger.LogWarning("Closet Effects: " + e.Message); }
			}
			if (now >= nextState)
			{
				nextState = now + 2.5f;
				try { Publish(); } catch (Exception e) { Logger.LogWarning("Closet Effects: state: " + e.Message); }
			}
		}

		private void Poll()
		{
			string dir = System.IO.Path.Combine(qdata, "fx_queue");
			if (!System.IO.Directory.Exists(dir)) return;
			string[] files = System.IO.Directory.GetFiles(dir, "*.json");
			Array.Sort(files, StringComparer.Ordinal);
			for (int i = 0; i < files.Length && i < 4; i++)
			{
				string text;
				try { text = System.IO.File.ReadAllText(files[i]); } catch { continue; }
				JSONNode req;
				try { req = JSON.Parse(text); } catch { req = null; }
				double age = (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(files[i])).TotalSeconds;
				if (req == null) { if (age > 5) try { System.IO.File.Delete(files[i]); } catch { } continue; }
				try { System.IO.File.Delete(files[i]); } catch { }
				string job = req["job"].Value; foreach (char ch in System.IO.Path.GetInvalidFileNameChars()) job = job.Replace(ch, '_');
				if (job.Length == 0) job = "fx" + i;
				if (age > 60) { Status(job, "error", "the request was older than 60 s, so it was dropped"); continue; }
				StartCoroutine(Run(job, req));
			}
		}

		private void Publish()
		{
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			JSONClass root = new JSONClass(); JSONArray atoms = new JSONArray(); StringBuilder sig = new StringBuilder();
			foreach (Atom a in sc.GetAtoms())
			{
				DAZCharacterSelector cs;
				if (!Female(a, out cs)) continue;
				JSONClass aj = new JSONClass(); aj["uid"] = a.uid; sig.Append('|').Append(a.uid);
				JSONStorable d = FindDissolve(a);
				JSONClass dj = new JSONClass(); dj["present"].AsBool = d != null;
				if (d != null)
				{
					float v = d.GetFloatJSONParam("Dissolve").val; dj["value"].AsFloat = v; sig.Append("d").Append(v.ToString("0.00"));
					JSONArray items = new JSONArray();
					foreach (string n in Choices(Field(d, "itemSel") as JSONStorableStringChooser))
					{
						JSONStorableFloat f = d.GetFloatJSONParam("Dissolve: " + n);
						JSONClass ij = new JSONClass(); ij["name"] = n; ij["value"].AsFloat = f == null ? 0f : f.val; items.Add(ij);
						sig.Append(';').Append(n).Append('=').Append((f == null ? 0f : f.val).ToString("0.00"));
					}
					dj.Add("items", items);
				}
				aj.Add("dissolve", dj);
				JSONStorable r = FindRipper(a);
				JSONClass rj = new JSONClass(); rj["present"].AsBool = r != null;
				if (r != null)
				{
					JSONStorableStringChooser ch = r.GetStringChooserJSONParam("Selected Clothing");
					JSONArray items = new JSONArray();
					foreach (string n in Choices(ch)) { items.Add(new JSONData(n)); sig.Append('r').Append(n); }
					rj.Add("items", items); rj["selected"] = ch.val ?? "";
				}
				aj.Add("ripper", rj);
				atoms.Add(aj);
			}
			string s = sig.ToString();
			if (s == lastSig) return;
			lastSig = s;
			root.Add("atoms", atoms);
			Write(qdata, "clothing_fx_state.json", root.ToString());
		}

		// ------------------------------------------------------------------ requests
		private IEnumerator Run(string job, JSONNode req)
		{
			SuperController sc = SuperController.singleton;
			if (sc == null || sc.isLoading) { Status(job, "error", "a scene is loading - try again in a moment"); yield break; }
			string uid = req["atom"].Value, action = req["action"].Value;
			Atom atom = uid.Length > 0 ? sc.GetAtomByUid(uid) : null;
			DAZCharacterSelector cs;
			if (!Female(atom, out cs)) { Status(job, "error", "'" + uid + "' is not a female Person in this scene"); yield break; }
			string key = atom.uid + "|" + action + "|" + req["item"].Value;
			if (action != "dissolve" && !busy.Add(atom.uid + "|slow")) { Status(job, "error", "another rip / restore on " + atom.uid + " is still running"); yield break; }
			try
			{
				IEnumerator work = null;
				if (action == "dissolve") work = DoDissolve(job, atom, cs, req);
				else if (action == "rip") work = DoRip(job, atom, cs, req);
				else if (action == "restore") work = DoRestore(job, atom, cs, req);
				else if (action == "ensure") work = DoEnsure(job, atom, req["which"].Value);
				else { Status(job, "error", "unknown action '" + action + "'"); yield break; }
				while (true)
				{
					bool more;
					try { more = work.MoveNext(); } catch (Exception e) { Logger.LogWarning("Closet Effects: " + e); Status(job, "error", e.Message); yield break; }
					if (!more) break;
					yield return work.Current;
				}
			}
			finally { if (action != "dissolve") busy.Remove(atom.uid + "|slow"); }
		}

		private JSONStorable result;   // handed back by Ensure()

		private IEnumerator Ensure(Atom atom, bool dissolve)
		{
			result = dissolve ? FindDissolve(atom) : FindRipper(atom);
			if (result != null) yield break;
			if (!cfgAutoAdd.Value) yield break;
			MVRPluginManager mgr = atom.GetStorableByID("PluginManager") as MVRPluginManager;
			if (mgr == null) yield break;
			string url = dissolve ? cfgDissolveUrl.Value : cfgRipperUrl.Value;
			try { MVRPlugin slot = mgr.CreatePlugin(); slot.pluginURLJSON.val = url; Logger.LogInfo("Closet Effects: added " + url + " to " + atom.uid); }
			catch (Exception e) { Logger.LogWarning("Closet Effects: could not add " + url + ": " + e.Message); yield break; }
			float until = Time.unscaledTime + 12f;
			while (Time.unscaledTime < until)
			{
				yield return null;
				result = dissolve ? FindDissolve(atom) : FindRipper(atom);
				if (result != null) { for (int f = 0; f < 15; f++) yield return null; yield break; }
			}
		}

		private IEnumerator DoEnsure(string job, Atom atom, string which)
		{
			Status(job, "running", "Adding the plugin to " + atom.uid + "...");
			if (which != "ripper") { yield return Ensure(atom, true); if (result == null) { Status(job, "error", "ClothingDissolve could not be added (is Mxx.ClothingDissolve enabled?)"); yield break; } }
			if (which != "dissolve") { yield return Ensure(atom, false); if (result == null) { Status(job, "error", "ClothingRipper could not be added (is Mxx.ClothingRipper enabled?)"); yield break; } }
			Status(job, "done", "ready on " + atom.uid);
		}

		private IEnumerator DoDissolve(string job, Atom atom, DAZCharacterSelector cs, JSONNode req)
		{
			float value = Mathf.Clamp01(req["value"].AsFloat);
			string item = req["item"].Value;
			JSONStorable d = FindDissolve(atom);
			if (d == null)
			{
				if (value <= 0f) { Status(job, "done", "nothing dissolved on " + atom.uid); yield break; }   // do not add a plugin just to set 0
				Status(job, "running", "Adding ClothingDissolve to " + atom.uid + "...");
				yield return Ensure(atom, true);
				d = result;
				if (d == null) { Status(job, "error", "ClothingDissolve is not available (is Mxx.ClothingDissolve enabled?)"); yield break; }
			}
			if (item.Length == 0)
			{
				d.GetFloatJSONParam("Dissolve").val = value;
				Status(job, "done", "dissolve " + Mathf.RoundToInt(value * 100) + "% on everything " + atom.uid + " wears");
				yield break;
			}
			// one worn piece: the plugin's own per-item value
			DAZClothingItem wornItem = null; foreach (DAZClothingItem w in Worn(cs)) if (string.Equals(w.displayName, item, StringComparison.OrdinalIgnoreCase)) { wornItem = w; break; }
			if (wornItem == null) { Status(job, "error", "'" + item + "' is not worn by " + atom.uid); yield break; }
			JSONStorableStringChooser sel = Field(d, "itemSel") as JSONStorableStringChooser;
			JSONStorableBool own = Field(d, "itemOwnUI") as JSONStorableBool;
			if (sel == null || own == null) { Status(job, "error", "this ClothingDissolve version has no per-piece control; use the all-pieces slider"); yield break; }
			string choice = DissolveMatch(Choices(sel), wornItem);
			if (choice == null) { Status(job, "error", "ClothingDissolve (knows: " + string.Join(", ", Choices(sel).ToArray()) + ") has not picked up '" + item + "' yet (wait a moment after putting it on)"); yield break; }
			string previous = sel.val;
			sel.val = choice;
			yield return null;
			if (!own.val) own.val = true;
			yield return null;
			JSONStorableFloat f = d.GetFloatJSONParam("Dissolve: " + choice);
			if (f == null) { if (!string.IsNullOrEmpty(previous)) sel.val = previous; Status(job, "error", "no per-piece value for '" + choice + "'"); yield break; }
			f.val = value;
			yield return null;
			if (!string.IsNullOrEmpty(previous) && previous != choice) sel.val = previous;
			Status(job, "done", "'" + choice + "' dissolved " + Mathf.RoundToInt(value * 100) + "%");
		}

		private IEnumerator WaitForRipperItems(JSONStorable r, int atLeast)
		{
			float until = Time.unscaledTime + 6f;
			while (Time.unscaledTime < until && Choices(r.GetStringChooserJSONParam("Selected Clothing")).Count < atLeast) yield return null;
		}

		private IEnumerator DoRip(string job, Atom atom, DAZCharacterSelector cs, JSONNode req)
		{
			List<string> want = new List<string>();
			if (req["items"] != null) foreach (JSONNode n in req["items"].AsArray) if (n.Value.Length > 0) want.Add(n.Value);
			if (req["item"].Value.Length > 0) want.Add(req["item"].Value);
			if (want.Count == 0) { Status(job, "error", "no piece named"); yield break; }
			JSONStorable r = FindRipper(atom);
			if (r == null)
			{
				Status(job, "running", "Adding ClothingRipper to " + atom.uid + "...");
				yield return Ensure(atom, false);
				r = result;
				if (r == null) { Status(job, "error", "ClothingRipper is not available (is Mxx.ClothingRipper enabled?)"); yield break; }
				yield return WaitForRipperItems(r, 1);   // it finds the cloth by itself a moment after it starts
			}
			JSONStorableStringChooser ch = r.GetStringChooserJSONParam("Selected Clothing");
			JSONStorableAction rip = r.GetAction("RipSelected");
			if (rip == null || rip.actionCallback == null) { Status(job, "error", "this ClothingRipper version has no RipSelected action"); yield break; }
			HashSet<string> locked = LockedNames(atom.uid);
			List<DAZClothingItem> worn = Worn(cs);
			int ripped = 0; List<string> notes = new List<string>(); string previous = ch.val;
			foreach (string name in want)
			{
				bool isWorn = false; foreach (DAZClothingItem w in worn) if (string.Equals(w.displayName, name, StringComparison.OrdinalIgnoreCase)) { isWorn = true; break; }
				if (!isWorn) { notes.Add(name + ": not worn"); continue; }
				if (locked.Contains(name)) { notes.Add(name + ": locked"); continue; }
				string choice = MatchName(Choices(ch), name);
				if (choice == null) { DAZClothingItem wi = null; foreach (DAZClothingItem w in worn) if (string.Equals(w.displayName, name, StringComparison.OrdinalIgnoreCase)) { wi = w; break; } choice = DissolveMatch(Choices(ch), wi); }
				if (choice == null) { notes.Add(name + ": no cloth simulation, nothing to rip"); continue; }
				Status(job, "running", "Ripping '" + choice + "'...");
				ch.val = choice;
				yield return null; yield return null;
				try { rip.actionCallback(); ripped++; Logger.LogInfo("Closet Effects: ripped '" + choice + "' on " + atom.uid); }
				catch (Exception e) { notes.Add(choice + ": " + e.Message); }
				float until = Time.unscaledTime + 1.5f; while (Time.unscaledTime < until) yield return null;
			}
			if (!string.IsNullOrEmpty(previous) && ch.val != previous && Choices(ch).Contains(previous)) ch.val = previous;
			string msg = (ripped > 0 ? ripped + " piece(s) ripped on " + atom.uid : "") + (notes.Count > 0 ? (ripped > 0 ? "; skipped: " : "nothing ripped: ") + string.Join("; ", notes.ToArray()) : "");
			Status(job, ripped > 0 ? "done" : "error", msg);
		}

		private IEnumerator DoRestore(string job, Atom atom, DAZCharacterSelector cs, JSONNode req)
		{
			JSONStorable r = FindRipper(atom);
			if (r == null) { Status(job, "error", "ClothingRipper is not on " + atom.uid + ", nothing to restore"); yield break; }
			string item = req["item"].Value;
			if (item.Length == 0)
			{
				JSONStorableAction all = r.GetAction("RestoreAll");
				if (all == null || all.actionCallback == null) { Status(job, "error", "this ClothingRipper version has no RestoreAll action"); yield break; }
				all.actionCallback();
				yield return null;
				Status(job, "done", "everything restored on " + atom.uid);
				yield break;
			}
			JSONStorableStringChooser ch = r.GetStringChooserJSONParam("Selected Clothing");
			JSONStorableAction one = r.GetAction("RestoreSelected");
			string choice = MatchName(Choices(ch), item);
			if (choice == null || one == null || one.actionCallback == null) { Status(job, "error", "'" + item + "' is not known to ClothingRipper"); yield break; }
			string previous = ch.val;
			ch.val = choice;
			yield return null; yield return null;
			one.actionCallback();
			yield return null;
			if (!string.IsNullOrEmpty(previous) && previous != choice && Choices(ch).Contains(previous)) ch.val = previous;
			Status(job, "done", "'" + choice + "' restored");
		}
	}
}
