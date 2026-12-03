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
		private ConfigEntry<bool> cfgActive, cfgVerbose, cfgHotLoad;
		private ConfigEntry<float> cfgPoll, cfgTimeout, cfgMaxAge;
		private ConfigEntry<string> cfgFile, cfgGrid, cfgButton;

		private string vamRoot, queueDir;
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
			cfgHotLoad = Config.Bind<bool>("Requirements", "HotLoad", true, "Before applying, make the packages the file needs (and its own package) available to the running VaM, also those that are switched off (needs VPB for the switched-off ones).");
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
			}
			catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: cannot prepare the request folder: " + e.Message); cfgActive.Value = false; }
			Logger.LogInfo("Qvaro Appearance Bridge: listening in " + queueDir);
		}

		private void Update()
		{
			if (!cfgActive.Value || queueDir == null) return;
			float now = Time.unscaledTime;
			if (now >= nextSelectionCheck) { nextSelectionCheck = now + 0.4f; TrackSelection(); }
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
		private string hotSummary = "";
		private static Type vpbLoader;
		private static bool vpbLooked;

		// VPB (the gallery plugin) knows how to register a package that is switched off (.DISABLED / outside the scan) in the RUNNING VaM
		private static Type VpbLoader()
		{
			if (vpbLooked) return vpbLoader;
			vpbLooked = true;
			try
			{
				foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					Type t = null;
					try { t = asm.GetType("VPB.VamOnDemandLoader", false); } catch { }
					if (t != null) { vpbLoader = t; break; }
				}
			}
			catch { }
			return vpbLoader;
		}

		private static object CallVpb(string method, params object[] args)
		{
			Type t = VpbLoader();
			if (t == null) return null;
			System.Reflection.MethodInfo m = null;
			foreach (System.Reflection.MethodInfo c in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
				if (c.Name == method && c.GetParameters().Length >= args.Length) { m = c; break; }
			if (m == null) return null;
			System.Reflection.ParameterInfo[] ps = m.GetParameters();
			object[] full = new object[ps.Length];
			for (int i = 0; i < ps.Length; i++) full[i] = i < args.Length ? args[i] : (ps[i].DefaultValue is DBNull || ps[i].DefaultValue == null ? (ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null) : ps[i].DefaultValue);
			return m.Invoke(null, full);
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
		private static bool PackageKnown(string uid) { return FileManager.GetPackage(uid) != null; }

		// (a method of its own: the simulator's VaM stand-in has no package-group type, and a type that cannot load must only fail THIS call)
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool GroupHasEnabled(string group)
		{
			VarPackageGroup g = FileManager.GetPackageGroup(group);
			return g != null && g.NewestEnabledPackage != null;
		}

		private IEnumerator HotLoad(string reference)
		{
			List<string> wanted = new List<string>();
			string host = Template.HostUid(reference);
			if (host.Length > 0) wanted.Add(host);
			List<string> hotLoaded = new List<string>(), missing = new List<string>();
			int known = 0;

			// 1. the file's own package first: its text can only be read once VaM has it
			if (host.Length > 0 && !Registered(host))
			{
				try { if (CallVpb("TryRegisterPackageOnDemand", host, false) != null) hotLoaded.Add(host); } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: " + host + ": " + (e.InnerException ?? e).Message); }
				FlushVpb();
				for (int f = 0; f < 20; f++) yield return null;
			}

			// 2. everything the file mentions
			string text = null;
			try { text = FileManagerSecure.FileExists(reference, false) ? FileManagerSecure.ReadAllText(reference) : null; } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: cannot read '" + reference + "': " + e.Message); }
			foreach (string u in Template.RequiredPackages(text, 800)) if (!wanted.Contains(u)) wanted.Add(u);

			bool registeredAny = false;
			foreach (string uid in wanted)
			{
				if (Registered(uid)) { known++; continue; }
				if (hotLoaded.Contains(uid)) continue;
				bool ok = false;
				try { ok = CallVpb("TryRegisterPackageOnDemand", uid, false) != null; } catch (Exception e) { Logger.LogWarning("Qvaro Appearance Bridge: " + uid + ": " + (e.InnerException ?? e).Message); }
				if (ok) { hotLoaded.Add(uid); registeredAny = true; } else missing.Add(uid);
			}
			if (registeredAny) { FlushVpb(); for (int f = 0; f < 30; f++) yield return null; }

			// 3. whatever VaM still does not have (give it a moment: the registration refresh is asynchronous)
			for (int round = 0; round < 6 && missing.Count > 0; round++)
			{
				missing.RemoveAll(u => Registered(u));
				if (missing.Count > 0) for (int f = 0; f < 20; f++) yield return null;
			}
			missing.RemoveAll(u => Registered(u));
			int stillOff = 0; foreach (string u in missing) if (!Registered(u)) stillOff++;
			hotSummary = wanted.Count == 0 ? "" : "requirements: " + wanted.Count + " package(s), " + known + " already available, " + hotLoaded.Count + " hot-loaded"
				+ (missing.Count > 0 ? ", " + missing.Count + " NOT found (" + string.Join(", ", missing.GetRange(0, Math.Min(4, missing.Count)).ToArray()) + (missing.Count > 4 ? ", ..." : "") + (VpbLoader() == null ? "; VPB is not loaded, so switched-off packages cannot be enabled from here" : "") + ")" : "");
			if (hotSummary.Length > 0) Logger.LogInfo("Qvaro Appearance Bridge: " + hotSummary);
		}

		private static void FlushVpb()
		{
			try { CallVpb("FlushPendingRegistrationsNow", 4096); } catch { }
			try { CallVpb("ForceRunPendingCoalescedVamRefresh", "qvaro_send_requirements"); } catch { }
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
				if (fail == null) fail = LoadTemplate();
			}
			catch (Exception e) { fail = e.Message; Logger.LogWarning(e.ToString()); }

			string needs = "";
			if (fail == null && cfgHotLoad.Value)
			{
				hotSummary = "";
				Status(job, "running", "Making the packages '" + title + "' needs available...");
				IEnumerator hot = HotLoad(reference);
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
				if (fail == null && !FileManagerSecure.FileExists(reference, false)) fail = "VaM cannot see '" + reference + "' (is the package enabled? did VaM finish scanning it?)" + (needs.Length > 0 ? " " + needs : "");
				if (fail == null)
				{
					string why;
					atom = PickTarget(req["atom"].Value, out why);
					if (atom == null) fail = why;
				}
				if (fail == null) { mgr = FindManager(atom); if (mgr == null) fail = "'" + atom.uid + "' has no plugin manager"; }
				if (fail == null) ops = Template.Fill(template, kind, reference);
			}
			catch (Exception e) { fail = e.Message; Logger.LogWarning(e.ToString()); }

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

			if (fail != null) Status(job, "error", fail);
			else Status(job, "done", "'" + title + "' sent to " + atom.uid + " (AppearanceLoader is loading it now)" + (needs.Length > 0 ? "; " + needs : ""));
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
