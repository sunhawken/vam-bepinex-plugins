using SimpleJSON;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using MVR.FileManagement;
using UnityEngine;

namespace ZeroT.OrgasmSuite
{
	// One BepInEx plugin that carries the original VaM scripts (SexyFluids, BodyLanguage + BodyLanguage Lite with their HUDs, FluidBridge,
	// AutoTremble, ZajeShuffle) as embedded files, puts them under Custom/Scripts/ZeroT/OrgasmSuite and attaches them to every Person
	// through VaM's own plugin manager. The window switches each Person between BodyLanguage Lite and BodyLanguage and turns the parts on/off.
	[BepInPlugin(PluginGuid, "Orgasm Suite", PluginVersion)]
	public sealed class OrgasmSuitePlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.zerot.orgasmsuite";
		// Orgasm Suite family version (see OrgasmSuite/VERSIONS.md); the scripts below are the source packages this build was made from
		public const string PluginVersion = "1.8.1";
		public const string ScriptVersions = "BodyLanguage Lite 38, BodyLanguage 73, SexyFluids 20, FluidBridge 28 (patched .27), AutoTremble 2, ZajeShuffle 7, StimulationHUD 2";
		public const string Root = "Custom/Scripts/ZeroT/OrgasmSuite/";
		private const int SoftFlag = 0x40000000;

		// ------------------------------------------------------------------ the scripts the suite carries
		public sealed class Comp
		{
			public readonly string Key, Label, Url, TypeName;
			public readonly string[] Ext;   // file names a scene's own .var plugin for the same script goes by
			public Comp(string key, string label, string url, string typeName, params string[] ext)
			{
				Key = key; Label = label; Url = url; TypeName = typeName; Ext = ext;
			}
		}

		// precompiled assemblies (built from the original scripts, see prepare_scripts.py): VaM loads them like any plugin DLL and its own
		// script compiler / compile cache is not involved
		public static readonly Comp Lite = new Comp("lite", "BodyLanguage Lite", Root + "BodyLanguage_Lite/ZeroT.OrgasmSuite.BodyLanguageLite.dll", "BodyLanguage_Lite", "BodyLanguage_Lite.cslist");
		public static readonly Comp LiteHud = new Comp("litehud", "Arousal HUD", Root + "BodyLanguage_Lite/ZeroT.OrgasmSuite.ArousalHUD.dll", "ArousalHUD", "ArousalHUD.cslist");
		public static readonly Comp Full = new Comp("bl", "BodyLanguage", Root + "BodyLanguage/ZeroT.OrgasmSuite.BodyLanguage.dll", "ReadMyLips", "BodyLanguage.cslist");
		public static readonly Comp FullHud = new Comp("blhud", "Stimulation HUD", Root + "StimulationHUD/ZeroT.OrgasmSuite.StimulationHUD.dll", "StimulationHUD", "StimulationHUD.cslist");
		public static readonly Comp Sexy = new Comp("sexy", "SexyFluids", Root + "SexyFluids/ZeroT.OrgasmSuite.SexyFluids.dll", "SexyFluids", "SexyFluids.cslist");
		public static readonly Comp Bridge = new Comp("bridge", "FluidBridge", Root + "FluidBridge/ZeroT.OrgasmSuite.FluidBridge.dll", "FluidBridge", "FluidBridge.cslist");
		public static readonly Comp Tremble = new Comp("tremble", "AutoTremble", Root + "AutoTremble/ZeroT.OrgasmSuite.AutoTremble.dll", "AutoTremble", "AutoTremble.cs");
		public static readonly Comp Zaje = new Comp("zaje", "ZajeShuffle", Root + "ZajeShuffle/ZeroT.OrgasmSuite.ZajeShuffle.dll", "ZajeShuffle", "ZajeShuffle.cslist");
		public static readonly Comp[] All = { Lite, LiteHud, Full, FullHud, Sexy, Bridge, Tremble, Zaje };

		// ------------------------------------------------------------------ per Person settings
		public sealed class PersonCfg
		{
			public bool On = true;       // the Suite switch: off parks this Person, on brings back exactly what was set
			public bool ModeOn = true;   // the engine (Lite / BodyLanguage) switch of the Mode row
			public bool Held;            // runtime only: "auto-add on scene load" is off, so this Person is left alone until the user adds it
			public static bool GlobalOn = true;   // Suite.Active: off removes the suite from every Person (their choices are kept), on brings it back
			public bool Active { get { return GlobalOn && On && ModeOn && !Held; } }
			public string Engine = "Lite";   // Lite | BodyLanguage
			// what happens during an orgasm on this Person (each one is a part of the suite that can be switched off) + the HUD
			public bool Fluids = true, Tremble = true, Shuffle = false, Wet = true, Wardrobe = true, Hud = true;
			public int Collision = 1;   // where touch arousal may come from: 0 none, 1 other Persons / CUA, 2 self, 3 both
			public float ShuffleDelay = 0f;   // seconds after the orgasm before ZajeShuffle runs
			public float ShuffleCooldown = 1f;   // minutes (1..10) after a shuffle ran before another one may
			public bool RandomLook;   // press the VPB Random Look button for this Person after an orgasm (female Persons only; off by default)
			public float RandomLookDelay = 0f;   // seconds after the orgasm before it is pressed
			public float RandomLookCooldown = 3f;   // minutes (1..10) after a press before another orgasm (on any Person) may press it again
		}

		private readonly Dictionary<string, PersonCfg> _cfg = new Dictionary<string, PersonCfg>(StringComparer.Ordinal);

		// ------------------------------------------------------------------ config
		private ConfigEntry<bool> _active, _females, _males, _autoAttach, _autoAddOnLoad;
		private ConfigEntry<float> _settle, _quiet;
		private ConfigEntry<bool> _showWindow, _collapsed, _dpiAware;
		private ConfigEntry<float> _previewFill;
		private ConfigEntry<float> _scale, _winX, _winY, _winW, _winH;
		private ConfigEntry<string> _lastUid;

		private Rect _win = new Rect(60f, 140f, 380f, 690f);
		private bool _dragging, _resizing;
		private Vector2 _dragStartMouse, _dragStartPos, _resizeStartMouse, _resizeStartSize;
		private const float MinW = 320f, MaxW = 640f, MinH = 260f, MaxH = 900f;

		// ------------------------------------------------------------------ runtime
		private bool _installed;
		private string _installNote = "";
		private string _message = "";
		private double _messageUntil;
		private string _uid = "";
		private int _page;
		private float _nextScan, _loadedAt = -99f;
		private bool _wasLoading = true;
		private readonly List<Atom> _people = new List<Atom>();
		private readonly Dictionary<string, float> _attachedAt = new Dictionary<string, float>();
		private readonly Dictionary<string, string> _pushed = new Dictionary<string, string>();
		private readonly Dictionary<string, string> _status = new Dictionary<string, string>();
		private Vector2 _statusScroll;

		// the plugin manager's own list of slots (protected field)
		private static readonly FieldInfo PluginsField = typeof(MVRPluginManager).GetField("plugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

		private string PeoplePath { get { return Path.Combine(Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "Saves"), "PluginData"), "ZeroT"), Path.Combine("OrgasmSuite", "people.tsv")); } }

		private void Awake()
		{
			Logger.LogInfo("Orgasm Suite " + PluginVersion + " (scripts: " + ScriptVersions + ")");
			_replaceVar = Config.Bind("Suite", "ReplaceVarVersions", true, "When a Person already carries the .var version of a script the suite also carries (BodyLanguage, BodyLanguage Lite, SexyFluids, FluidBridge, AutoTremble, ZajeShuffle, the HUDs), take the .var plugin off and put the suite's own version on, with the .var instance's settings carried over. Off: the .var version is left alone and used as it is.");
			_perfLog = Config.Bind("Suite", "PerfLog", false, "Log the average milliseconds per frame the suite itself spends (Update / OnGUI) every 10 seconds. For finding what costs FPS.");
			_active = Config.Bind("Suite", "Active", true, "Master switch (the HUD Dock's ON / OFF button): off removes every suite script from the Persons and from CoreControl and attaches nothing; each Person's choices are kept and come back when it is switched on again.");
			_active.SettingChanged += delegate { PersonCfg.GlobalOn = _active.Value; _nextScan = 0f; _pushed.Clear(); _collisionPushed.Clear(); };
			PersonCfg.GlobalOn = _active.Value;
			_females = Config.Bind("Suite", "Females", true, "Manage female Person atoms.");
			_males = Config.Bind("Suite", "Males", true, "Manage male Person atoms.");
			_autoAttach = Config.Bind("Suite", "AutoAttach", true, "Attach / detach the scripts by itself. Off: the suite never touches a Person (use it only to switch the choices on and off in the window).");
			_autoAddOnLoad = Config.Bind("Suite", "AutoAddOnLoad", false, "Add the suite to the Persons of a scene by itself when it loads (and to Persons added later). Off: nothing is attached until you press 'Add to this Person' in the window.");
			_settle = Config.Bind("Suite", "SettleSeconds", 15f, "After a scene load finishes, wait at least this long before attaching anything: VaM keeps restoring the scene's own plugins for a while after it says loading is done, and a script added in the middle of that crashed VaM.");
			_quiet = Config.Bind("Suite", "QuietSeconds", 6f, "...and until nothing about the atoms or their plugin slots has changed for this long (changes the suite itself makes do not count).");
			_disWatchMe = Config.Bind("Suite", "DisableWatchMe", true, "When the suite attaches BodyLanguage to a Person, its Watch Me module is switched off once (its own Enabled checkbox in the plugin's UI turns it back on; the suite does not fight that).");
			_disPoseMe = Config.Bind("Suite", "DisablePoseMe", true, "When the suite attaches BodyLanguage to a Person, its Pose Me module is switched off once (its own Enabled checkbox in the plugin's UI turns it back on; the suite does not fight that).");
			_showWindow = Config.Bind("Window", "Show", true, "Show the in-game Orgasm Suite window.");
			_collapsed = Config.Bind("Window", "Collapsed", false, "Collapse the window to its title bar.");
			_scale = Config.Bind("Window", "Scale", 1.0f, "Extra scale multiplier applied on top of DPI (S- / S+).");
			_winX = Config.Bind("Window", "X", 60f, "Saved horizontal position.");
			_winY = Config.Bind("Window", "Y", 140f, "Saved vertical position.");
			_winW = Config.Bind("Window", "Width", 380f, "Saved width.");
			_winH = Config.Bind("Window", "Height", 690f, "Saved height.");
			_dpiAware = Config.Bind("Window", "DpiAware", true, "Scale with the monitor's DPI.");
			_previewPeople = Config.Bind("Window", "PreviewPeople", "", "For screenshots: fake rows for the collapsed bar, 'Name:level:L,Name:level:B' (level 0..1, L = Lite, B = BodyLanguage). Empty = live.");
			_previewFill = Config.Bind("Window", "PreviewFill", -1f, "Show this level (0..1) in the liquid bar instead of the live value (for screenshots). -1 = live.");
			_lastUid = Config.Bind("State", "LastPerson", "", "Person remembered across sessions.");
			_win = new Rect(_winX.Value, _winY.Value, Mathf.Clamp(_winW.Value, MinW, MaxW), Mathf.Clamp(_winH.Value, MinH, MaxH));
			_uid = _lastUid.Value ?? "";
			LoadPeople();
			try
			{
				int n = InstallEmbeddedFiles();
				_installed = true;
				_installNote = n + " file(s) written";
				Logger.LogInfo("Orgasm Suite: scripts ready (" + _installNote + ").");
			}
			catch (Exception e)
			{
				_installed = false;
				_installNote = "extract failed: " + e.Message;
				Logger.LogError("Orgasm Suite: could not extract the embedded scripts: " + e);
			}
			_nextScan = Time.realtimeSinceStartup + 3f;
		}

		// ------------------------------------------------------------------ embedded files
		private int InstallEmbeddedFiles()
		{
			Stream rs = Assembly.GetExecutingAssembly().GetManifestResourceStream("OrgasmSuite.scripts");
			if (rs == null) throw new InvalidDataException("the embedded script pack is missing");
			int written = 0;
			string root = Path.GetFullPath(Paths.GameRootPath);
			HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			using (rs)
			using (DeflateStream ds = new DeflateStream(rs, CompressionMode.Decompress))
			using (BinaryReader br = new BinaryReader(ds))
			{
				int count = br.ReadInt32();
				if (count < 1 || count > 5000) throw new InvalidDataException("bad file count " + count);
				for (int i = 0; i < count; i++)
				{
					string rel = br.ReadString().Replace('\\', '/');
					int lenField = br.ReadInt32();
					bool soft = (lenField & SoftFlag) != 0;
					int len = lenField & ~SoftFlag;
					if (len < 0 || len > 40000000) throw new InvalidDataException("bad size for " + rel);
					byte[] data = br.ReadBytes(len);
					if (data.Length != len) throw new EndOfStreamException(rel);
					bool allowed = rel.StartsWith(Root, StringComparison.Ordinal)
						|| rel.StartsWith("Saves/PluginData/Foost/SexyFluids/", StringComparison.Ordinal)
						|| rel.StartsWith("Saves/PluginPresets/AutoTremble/", StringComparison.Ordinal);
					if (!allowed || rel.Contains("..")) throw new InvalidDataException("path outside the suite folders: " + rel);
					keep.Add(rel);
					string full = Path.GetFullPath(Path.Combine(root, rel));
					if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("path escapes the VaM folder: " + rel);
					if (File.Exists(full))
					{
						if (soft) continue;                       // the user's own presets / data are never overwritten
						if (SameBytes(File.ReadAllBytes(full), data)) continue;
					}
					Directory.CreateDirectory(Path.GetDirectoryName(full));
					string tmp = full + ".suite.tmp";
					File.WriteAllBytes(tmp, data);
					if (File.Exists(full)) File.Delete(full);
					File.Move(tmp, full);
					written++;
				}
			}
			RemoveStaleFiles(root, keep);
			return written;
		}

		// the earlier build extracted loose source; only files the current pack knows stay in the suite's own folder
		private void RemoveStaleFiles(string root, HashSet<string> keep)
		{
			try
			{
				string dir = Path.Combine(root, Root.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar));
				if (!Directory.Exists(dir)) return;
				string[] all = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
				for (int i = 0; i < all.Length; i++)
				{
					string rel = all[i].Substring(root.Length).TrimStart(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
					if (!keep.Contains(rel)) { try { File.Delete(all[i]); } catch { } }
				}
			}
			catch (Exception e) { Logger.LogWarning("Orgasm Suite: could not tidy the old files: " + e.Message); }
		}

		private static bool SameBytes(byte[] a, byte[] b)
		{
			if (a.Length != b.Length) return false;
			for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
			return true;
		}

		// ------------------------------------------------------------------ saved per-person settings
		private void LoadPeople()
		{
			try
			{
				string p = PeoplePath;
				if (!File.Exists(p)) return;
				foreach (string raw in File.ReadAllText(p).Split('\n'))
				{
					string line = raw.Trim('\r', ' ', '\t');
					if (line.Length == 0 || line[0] == '#') continue;
					string[] f = line.Split('\t');
					if (f.Length < 6) continue;
					PersonCfg c = new PersonCfg();
					c.On = f[1] == "1";
					c.Engine = f[2] == "BodyLanguage" ? "BodyLanguage" : "Lite";
					c.Fluids = f[3] == "1";
					c.Tremble = f[4] == "1";
					c.Hud = f[5] == "1";
					if (f.Length >= 9) { c.Shuffle = f[6] == "1"; c.Wet = f[7] == "1"; c.Wardrobe = f[8] == "1"; }
					float sd;
					if (f.Length >= 10 && float.TryParse(f[9], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sd)) c.ShuffleDelay = Mathf.Clamp(sd, 0f, 60f);
					int cm;
					if (f.Length >= 11 && int.TryParse(f[10], out cm)) c.Collision = Mathf.Clamp(cm, 0, 3);   // older files stop at the HUD column
					if (f.Length >= 12) c.ModeOn = f[11] == "1";
					float cd;
					if (f.Length >= 13 && float.TryParse(f[12], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out cd)) c.ShuffleCooldown = Mathf.Clamp(cd, 1f, 10f);
					if (f.Length >= 14) c.RandomLook = f[13] == "1";
					float rd, rc;
					if (f.Length >= 15 && float.TryParse(f[14], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out rd)) c.RandomLookDelay = Mathf.Clamp(rd, 0f, 60f);
					if (f.Length >= 16 && float.TryParse(f[15], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out rc)) c.RandomLookCooldown = Mathf.Clamp(rc, 1f, 10f);
					_cfg[f[0]] = c;
				}
			}
			catch (Exception e)
			{
				Logger.LogWarning("Orgasm Suite: could not read " + PeoplePath + ": " + e.Message);
			}
		}

		private void SavePeople()
		{
			try
			{
				string p = PeoplePath;
				Directory.CreateDirectory(Path.GetDirectoryName(p));
				StringBuilder sb = new StringBuilder();
				sb.Append("# Orgasm Suite per Person: uid<TAB>on<TAB>engine<TAB>fluids<TAB>tremble<TAB>hud\n");
				foreach (KeyValuePair<string, PersonCfg> kv in _cfg)
				{
					PersonCfg c = kv.Value;
					sb.Append(kv.Key).Append('\t').Append(c.On ? "1" : "0").Append('\t').Append(c.Engine).Append('\t')
						.Append(c.Fluids ? "1" : "0").Append('\t').Append(c.Tremble ? "1" : "0").Append('\t').Append(c.Hud ? "1" : "0")
							.Append('\t').Append(c.Shuffle ? "1" : "0").Append('\t').Append(c.Wet ? "1" : "0").Append('\t').Append(c.Wardrobe ? "1" : "0")
							.Append('\t').Append(c.ShuffleDelay.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
						.Append('\t').Append(c.Collision).Append('\t').Append(c.ModeOn ? "1" : "0").Append('\t').Append(c.ShuffleCooldown.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
						.Append('\t').Append(c.RandomLook ? "1" : "0").Append('\t').Append(c.RandomLookDelay.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
						.Append('\t').Append(c.RandomLookCooldown.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
				}
				File.WriteAllText(p, sb.ToString());
			}
			catch (Exception e)
			{
				Logger.LogWarning("Orgasm Suite: could not save " + PeoplePath + ": " + e.Message);
			}
		}

		public PersonCfg CfgFor(string uid)
		{
			PersonCfg c;
			if (!_cfg.TryGetValue(uid, out c))
			{
				c = new PersonCfg();
				// every HUD pins itself to the same spot on the desktop: only the first Person starts with one
				foreach (PersonCfg o in _cfg.Values) if (o.Active && o.Hud) { c.Hud = false; break; }
				c.Held = _autoAddOnLoad != null && !_autoAddOnLoad.Value;
				_cfg[uid] = c;
			}
			return c;
		}

		// ------------------------------------------------------------------ people / managers
		private static DAZCharacterSelector Selector(Atom a)
		{
			try { return a.GetStorableByID("geometry") as DAZCharacterSelector; }
			catch { return null; }
		}

		private readonly Dictionary<string, bool> _female = new Dictionary<string, bool>();

		public static bool IsFemale(Atom a)
		{
			DAZCharacterSelector s = Selector(a);
			return s != null && s.gender == DAZCharacterSelector.Gender.Female;
		}

		private bool Managed(Atom a)
		{
			if (a == null || a.type != "Person") return false;
			DAZCharacterSelector s = Selector(a);
			if (s == null) return false;
			return (s.gender == DAZCharacterSelector.Gender.Female && _females.Value) || (s.gender == DAZCharacterSelector.Gender.Male && _males.Value);
		}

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

		private static string UrlOf(MVRPlugin p)
		{
			try { return p.pluginURLJSON == null ? "" : (p.pluginURLJSON.val ?? ""); }
			catch { return ""; }
		}

		private static bool UrlIs(string url, Comp c)
		{
			return url.Replace('\\', '/').EndsWith(c.Url, StringComparison.OrdinalIgnoreCase);
		}

		// our slot for a component on this manager
		private static MVRPlugin OurSlot(MVRPluginManager mgr, Comp c)
		{
			List<MVRPlugin> l = SlotsOf(mgr);
			for (int i = 0; i < l.Count; i++) if (UrlIs(UrlOf(l[i]), c)) return l[i];
			return null;
		}

		// a slot from somebody else (a scene's own .var plugin) for the same script file: it may still be compiling, so the type is not there yet
		private static bool ExternalSlot(MVRPluginManager mgr, Comp c)
		{
			foreach (MVRPlugin p in SlotsOf(mgr))
			{
				string u = UrlOf(p).Replace('\\', '/');
				if (UrlIs(u, c)) continue;
				for (int e = 0; e < c.Ext.Length; e++)
					if (u.EndsWith("/" + c.Ext[e], StringComparison.OrdinalIgnoreCase)) return true;
			}
			return false;
		}

		// the plugin scripts on an Atom, from its storable ids ("plugin#N_Type"): far cheaper than walking the whole hierarchy of a Person.
		// Looked up once per atom per scan.
		private ConfigEntry<bool> _disWatchMe, _disPoseMe, _replaceVar;
		private readonly HashSet<string> _blDefaulted = new HashSet<string>();

		// BodyLanguage's Watch Me / Pose Me start off (once per attach, a while after the scripts have come up so their Init is done)
		private void ApplyBlDefaults(Atom a, MVRPluginManager mgr, bool lite, bool on)
		{
			if (lite || !on) { _blDefaulted.Remove(a.uid); return; }
			if (_blDefaulted.Contains(a.uid) || (!_disWatchMe.Value && !_disPoseMe.Value)) return;
			if (OurSlot(mgr, Full) == null || Instance(a, Full) == null) return;
			float t;
			if (!_attachedAt.TryGetValue(a.uid + "|" + Full.Key, out t) || Time.realtimeSinceStartup - t < 10f) return;
			List<MVRScript> all = ScriptsOf(a);
			for (int i = 0; i < all.Count; i++)
			{
				MVRScript m = all[i];
				if (m == null) continue;
				string n = m.GetType().Name;
				bool off = (n == "WatchMe" && _disWatchMe.Value) || (n == "PoseMe" && _disPoseMe.Value);
				if (!off) continue;
				try
				{
					if (m.enabledJSON != null) m.enabledJSON.val = false; else m.enabled = false;
					Logger.LogInfo("Orgasm Suite: " + n + " switched off on " + a.uid + " (BodyLanguage default)");
				}
				catch (Exception e) { Logger.LogWarning("Orgasm Suite: could not switch " + n + " off on " + a.uid + ": " + e.Message); }
			}
			_blDefaulted.Add(a.uid);
		}

		private readonly Dictionary<Atom, List<MVRScript>> _scripts = new Dictionary<Atom, List<MVRScript>>();

		private List<MVRScript> ScriptsOf(Atom atom)
		{
			List<MVRScript> l;
			if (_scripts.TryGetValue(atom, out l)) return l;
			l = new List<MVRScript>();
			try
			{
				List<string> ids = atom.GetStorableIDs();
				for (int i = 0; ids != null && i < ids.Count; i++)
				{
					if (!ids[i].StartsWith("plugin#", StringComparison.Ordinal)) continue;
					MVRScript m = atom.GetStorableByID(ids[i]) as MVRScript;
					if (m != null) l.Add(m);
				}
			}
			catch { }
			_scripts[atom] = l;
			return l;
		}

		// a running script of that type on the atom, from any source
		private MVRScript Instance(Atom atom, Comp c)
		{
			if (atom == null) return null;
			List<MVRScript> all = ScriptsOf(atom);
			for (int i = 0; i < all.Count; i++)
			{
				if (all[i] != null && all[i].GetType().Name == c.TypeName) return all[i];
			}
			return null;
		}

		// the same type loaded from somebody else's slot (a .var the scene brought along): the suite leaves that one alone

		// ------------------------------------------------------------------ the reconcile loop
		// ---- cost meter (Suite.PerfLog): average milliseconds per frame the suite's own Update and OnGUI take, logged every 10 s
		private ConfigEntry<bool> _perfLog;
		private readonly System.Diagnostics.Stopwatch _swU = new System.Diagnostics.Stopwatch(), _swG = new System.Diagnostics.Stopwatch();
		private int _perfFrames, _perfGui; private float _perfAt;
		private void PerfTick()
		{
			float now = Time.realtimeSinceStartup;
			if (_perfAt <= 0f) { _perfAt = now + 10f; return; }
			if (now < _perfAt) return;
			_perfAt = now + 10f;
			double u = _perfFrames > 0 ? _swU.Elapsed.TotalMilliseconds / _perfFrames : 0, g = _perfGui > 0 ? _swG.Elapsed.TotalMilliseconds / _perfGui : 0;
			Logger.LogInfo("Orgasm Suite cost: Update " + u.ToString("0.000") + " ms/frame, OnGUI " + g.ToString("0.000") + " ms/repaint (" + _perfFrames + " frames, " + _people.Count + " people)");
			_swU.Reset(); _swG.Reset(); _perfFrames = 0; _perfGui = 0;
		}

		private void Update()
		{
			if (_perfLog != null && _perfLog.Value) { _swU.Start(); try { UpdateCore(); } finally { _swU.Stop(); _perfFrames++; PerfTick(); } }
			else UpdateCore();
		}

		private void UpdateCore()
		{
			if (_saveAt > 0f && Time.realtimeSinceStartup >= _saveAt) { _saveAt = 0f; SavePeople(); }
			if (_active == null) return;
			PersonCfg.GlobalOn = _active.Value;
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			if (sc.isLoading) { _wasLoading = true; return; }
			if (_removing) { ProcessRemove(); return; }
			TrackBodyLanguageOrgasm();
			TrackRandomLook();
			if (_wasLoading)
			{
				_wasLoading = false; _loadedAt = Time.realtimeSinceStartup; _attachedAt.Clear(); _pushed.Clear();
				if (!_autoAddOnLoad.Value) foreach (PersonCfg hc in _cfg.Values) hc.Held = true;   // a new scene: every Person waits until it is added by hand
			}
			if (!_autoAttach.Value) { _waitNote = "Auto attach is off."; return; }
			float now = Time.realtimeSinceStartup;
			if (now < _loadedAt + _settle.Value) { _waitNote = "Waiting for the scene to settle (" + Mathf.CeilToInt(_loadedAt + _settle.Value - now) + " s)..."; return; }
			if (now < _nextScan) return;
			_nextScan = now + 3f;   // nothing changes between scans once the scene is quiet: a UI change or an attach asks for the next one itself
			try
			{
				// the scene is still restoring while atoms or their plugin slots keep changing: touching a Person then crashed VaM
				int sig = SceneSignature(sc);
				if (sig != _sig) { _sig = sig; _sigAt = now; }
				if (now - _sigAt < _quiet.Value) { _waitNote = "Waiting for the scene to settle (atoms / plugins still changing)..."; return; }
				_waitNote = _active.Value ? "" : "The suite is switched off (Suite.Active / HUD Dock): its scripts are removed, your choices are kept.";
				Reconcile(sc);
				_sig = SceneSignature(sc);   // what the suite itself just did is not a change by the scene
			}
			catch (Exception e) { Logger.LogWarning("Orgasm Suite: " + e.Message); }
		}

		private float _saveAt;
		private int _sig;
		private float _sigAt;
		private string _waitNote = "";

		// atoms, their plugin slots and their registered storables: all of it moves while a scene is being restored
		private int SceneSignature(SuperController sc)
		{
			int h = 17;
			List<Atom> atoms = sc.GetAtoms();
			for (int i = 0; atoms != null && i < atoms.Count; i++)
			{
				Atom a = atoms[i];
				if (a == null) continue;
				h = h * 31 + (a.uid == null ? 0 : a.uid.GetHashCode());
				MVRPluginManager m = FindManager(a);
				if (m != null)
				{
					List<MVRPlugin> sl = SlotsOf(m);
					h = h * 31 + sl.Count;
					for (int k = 0; k < sl.Count; k++) h = h * 31 + UrlOf(sl[k]).Length;
				}
				try { List<string> ids = a.GetStorableIDs(); h = h * 31 + (ids == null ? 0 : ids.Count); } catch { }
			}
			return h;
		}

		private void Reconcile(SuperController sc)
		{
			_scripts.Clear();
			_people.Clear();
			List<Atom> atoms = sc.GetAtoms();
			for (int i = 0; atoms != null && i < atoms.Count; i++) if (Managed(atoms[i])) { _people.Add(atoms[i]); _female[atoms[i].uid] = IsFemale(atoms[i]); }
			if (!_people.Exists(delegate (Atom a) { return a.uid == _uid; })) _uid = _people.Count > 0 ? _people[0].uid : "";

			bool attachedOne = false;

			// the session-wide ZajeShuffle on CoreControl
			Atom core = sc.GetAtomByUid("CoreControl");
			if (core != null)
			{
				MVRPluginManager cm = FindManager(core);
				string zs = "CoreControl's plugin manager is not ready";
				if (cm != null) attachedOne = Apply(core, cm, Zaje, AnyWantsShuffle(), ref attachedOne, out zs);
				_status["Zaje"] = zs;
			}

			for (int i = 0; i < _people.Count; i++)
			{
				Atom a = _people[i];
				PersonCfg cfg = CfgFor(a.uid);
				if (cfg.Engine == "BodyLanguage" && !IsFemale(a)) { cfg.Engine = "Lite"; Logger.LogInfo("Orgasm Suite: " + a.uid + " is a man: BodyLanguage works on women only, switched to Lite."); SavePeople(); }
				if (cfg.Held) { _status[a.uid] = "Not added (auto-add on scene load is off, or the suite was removed / reset here). Press 'Add to this Person' to add it."; continue; }
				MVRPluginManager mgr = FindManager(a);
				if (mgr == null) { _status[a.uid] = "VaM's plugin manager is not ready on " + a.uid; continue; }
				bool lite = cfg.Engine != "BodyLanguage";
				bool on = cfg.Active && _installed;
				bool needBridge = on && (cfg.Fluids || cfg.Tremble || cfg.Shuffle || cfg.Wet || cfg.Wardrobe || cfg.RandomLook);
				StringBuilder st = new StringBuilder();
				string s;
				// engine first (everything else listens to it), then the hub, then the outputs
				string why = "";
				bool wantFull = on && !lite && BodyLanguageFree(a, out why);
				attachedOne = Apply(a, mgr, lite ? Lite : Full, on && (lite || wantFull), ref attachedOne, out s); st.AppendLine((lite ? Lite : Full).Label + ": " + s);
				if (!lite && on && !wantFull) st.AppendLine("  " + why);
				ApplyBlDefaults(a, mgr, lite, wantFull);
				attachedOne = Apply(a, mgr, lite ? Full : Lite, false, ref attachedOne, out s);
				attachedOne = Apply(a, mgr, Sexy, on && cfg.Fluids, ref attachedOne, out s); st.AppendLine(Sexy.Label + ": " + s);
				attachedOne = Apply(a, mgr, Bridge, needBridge, ref attachedOne, out s); st.AppendLine(Bridge.Label + ": " + s);
				attachedOne = Apply(a, mgr, Tremble, on && cfg.Tremble, ref attachedOne, out s); st.AppendLine(Tremble.Label + ": " + s);
				Comp hud = lite ? LiteHud : FullHud;
				attachedOne = Apply(a, mgr, hud, on && cfg.Hud, ref attachedOne, out s); st.AppendLine(hud.Label + ": " + s);
				attachedOne = Apply(a, mgr, lite ? FullHud : LiteHud, false, ref attachedOne, out s);
				_status[a.uid] = st.ToString();
				_liquid[a.uid] = FindLiquid(a, lite);
				PushCollisionMode(a, cfg, lite);
				PushBridgeSettings(a, cfg);
			}
			if (attachedOne) _nextScan = Time.realtimeSinceStartup + 0.8f;
		}

		// BodyLanguage (full): AutoTremble follows its orgasm directly - starts when the orgasm starts, stops when it is over.
		// (BodyLanguage keeps its orgasm state in statics of ReadMyLips; FluidBridge only sees it by scanning, which proved unreliable.)
		private sealed class BlTrack
		{
			public int ScriptId;
			public FieldInfo Pleasure, Orgasming, Count;
			public bool Was, Started;
			public float Last = -1f, EndedAt = -1f;
		}

		private readonly Dictionary<string, BlTrack> _blTrack = new Dictionary<string, BlTrack>();
		private float _nextBlPoll;

		private static bool ReadBool(FieldInfo f)
		{
			try { object o = f == null ? null : f.GetValue(null); return o is bool && (bool)o; } catch { return false; }
		}

		private void TrackBodyLanguageOrgasm()
		{
			float now = Time.realtimeSinceStartup;
			if (now < _nextBlPoll) return;
			_nextBlPoll = now + 0.1f;
			for (int i = 0; i < _people.Count; i++)
			{
				Atom a = _people[i];
				try
				{
					PersonCfg cfg = CfgFor(a.uid);
					BlTrack t;
					if (!_blTrack.TryGetValue(a.uid, out t)) { t = new BlTrack(); _blTrack[a.uid] = t; }
					bool wanted = _installed && cfg.Active && cfg.Tremble && cfg.Engine == "BodyLanguage";
					MVRScript bl = wanted ? Instance(a, Full) : null;
					if (bl == null)
					{
						if (t.Started) StopTremble(a, t);
						t.Was = false; t.Last = -1f; t.ScriptId = 0;
						continue;
					}
					if (t.ScriptId != bl.GetInstanceID())
					{
						Type ty = bl.GetType().Assembly.GetType("CheesyFX.ReadMyLips");
						if (ty == null) continue;
						BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
						t.Pleasure = ty.GetField("isOrgasmPleasure", bf);
						t.Orgasming = ty.GetField("isOrgasming", bf);
						t.Count = ty.GetField("orgasmCount", bf);
						t.ScriptId = bl.GetInstanceID();
						t.Last = -1f; t.Was = false;
					}
					bool org = ReadBool(t.Pleasure) || ReadBool(t.Orgasming);
					float cnt = -1f;
					try { JSONStorableFloat cf = t.Count == null ? null : t.Count.GetValue(null) as JSONStorableFloat; if (cf != null) cnt = cf.val; } catch { }
					bool advanced = t.Last >= 0f && cnt > t.Last + 0.1f;
					if (cnt >= 0f) t.Last = cnt;
					if ((org && !t.Was) || advanced) StartTremble(a, t);
					if (org) t.EndedAt = -1f;
					else if (t.Was && t.EndedAt < 0f) t.EndedAt = now;
					if (!org && t.Started && t.EndedAt >= 0f && now - t.EndedAt > 0.4f) StopTremble(a, t);
					t.Was = org;
				}
				catch (Exception e) { Logger.LogWarning("Orgasm Suite: orgasm tracking on " + a.uid + ": " + e.Message); }
			}
		}

		// ------------------------------------------------------------------ Random look on orgasm
		// FluidBridge counts the orgasms it sees ("Orgasm seq": Lite and BodyLanguage alike, also the window's Orgasm now). When the count goes up on a
		// female Person that has Random look on, the VPB Random Look plugin's button is pressed for that Person after the delay, unless the
		// session-wide cooldown is still running (a look change is heavy, so it is rare by design).
		private sealed class RlState { public float Seq = -1f, FireAt = -1f; }
		private readonly Dictionary<string, RlState> _rl = new Dictionary<string, RlState>();
		private float _nextRlPoll;
		private float _lastLookAt = -1e9f;
		private const string RandomLookGuid = "com.zerot.vpbrandomlook";

		private void TrackRandomLook()
		{
			float now = Time.realtimeSinceStartup;
			if (now < _nextRlPoll) return;
			_nextRlPoll = now + 0.25f;
			for (int i = 0; i < _people.Count; i++)
			{
				Atom a = _people[i];
				try
				{
					PersonCfg cfg = CfgFor(a.uid);
					RlState st;
					if (!_rl.TryGetValue(a.uid, out st)) { st = new RlState(); _rl[a.uid] = st; }
					MVRScript fb = (_installed && cfg.Active && cfg.RandomLook && IsFemale(a)) ? Instance(a, Bridge) : null;
					if (fb == null) { st.Seq = -1f; st.FireAt = -1f; continue; }
					JSONStorableFloat seq = fb.GetFloatJSONParam("Orgasm seq");
					if (seq == null) continue;
					if (st.Seq < 0f) { st.Seq = seq.val; continue; }   // first look at this FluidBridge: only orgasms from now on count
					if (seq.val > st.Seq + 0.5f)
					{
						st.Seq = seq.val;
						float left = cfg.RandomLookCooldown * 60f - (now - _lastLookAt);
						if (st.FireAt >= 0f) SetStatus(a.uid + "|look", "random look: one is already waiting");
						else if (left > 0f) SetStatus(a.uid + "|look", "random look: cooldown, " + Mathf.CeilToInt(left) + " s left");
						else
						{
							st.FireAt = now + cfg.RandomLookDelay;
							SetStatus(a.uid + "|look", cfg.RandomLookDelay > 0.01f ? "random look in " + cfg.RandomLookDelay.ToString("0.#") + " s" : "random look: pressing");
						}
					}
					if (st.FireAt >= 0f && now >= st.FireAt)
					{
						st.FireAt = -1f;
						SetStatus(a.uid + "|look", PressRandomLook(a, cfg, now));
					}
				}
				catch (Exception e) { Logger.LogWarning("Orgasm Suite: random look on " + a.uid + ": " + e.Message); }
			}
		}

		// ---- live counter under the status box: when the next ZajeShuffle / Random look can fire for the selected Person, from the settings above
		// Shuffle: a delayed shuffle that is waiting (FluidBridge's "Shuffle pending at"), else the session-wide cooldown (FluidBridge's static lastShuffleAt).
		// Look: the pending press (FireAt), else the session-wide cooldown (_lastLookAt). Rebuilt ten times a second, not every frame.
		private string _cdText = "";
		private string _cdFor = "";
		private float _cdAt = -1f;
		private bool _cdPending;
		private FieldInfo _lastShuffleField;

		private static string Secs(float s)
		{
			if (s >= 60f) { int t = Mathf.CeilToInt(s); return (t / 60) + ":" + (t % 60).ToString("00"); }
			if (s >= 10f) return Mathf.CeilToInt(s) + " s";
			return Mathf.Max(0f, s).ToString("0.0") + " s";
		}

		private string CountdownText(PersonCfg cfg)
		{
			float now = Time.realtimeSinceStartup;
			string key = _uid + "|" + (cfg != null && cfg.Active ? (cfg.Shuffle ? "S" : "") + (cfg.RandomLook ? "L" : "") : "-");
			if (now - _cdAt < 0.1f && key == _cdFor) return _cdText;
			_cdAt = now; _cdFor = key; _cdPending = false;
			string text = "";
			try
			{
				if (cfg != null && cfg.Active && !string.IsNullOrEmpty(_uid))
				{
					Atom a = SuperController.singleton == null ? null : SuperController.singleton.GetAtomByUid(_uid);
					if (cfg.Shuffle && a != null)
					{
						MVRScript fb = Instance(a, Bridge);
						if (fb == null) text = "Shuffle: waiting for FluidBridge";
						else
						{
							JSONStorableFloat pend = fb.GetFloatJSONParam("Shuffle pending at");
							if (_lastShuffleField == null || _lastShuffleField.DeclaringType != fb.GetType()) _lastShuffleField = fb.GetType().GetField("lastShuffleAt", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							float last = -1e9f;
							try { if (_lastShuffleField != null) last = (float)_lastShuffleField.GetValue(null); } catch { }
							float cool = cfg.ShuffleCooldown * 60f - (now - last);
							if (pend != null && pend.val > now) { text = "Shuffle in " + Secs(pend.val - now); _cdPending = true; }
							else if (cool > 0f) text = "Shuffle ready in " + Secs(cool);
							else text = "Shuffle: ready";
						}
					}
					if (cfg.RandomLook && IsFemale(a))
					{
						RlState st;
						string look;
						float cool = cfg.RandomLookCooldown * 60f - (now - _lastLookAt);
						if (_rl.TryGetValue(_uid, out st) && st.FireAt > now) { look = "Look in " + Secs(st.FireAt - now); _cdPending = true; }
						else if (cool > 0f) look = "Look ready in " + Secs(cool);
						else look = "Look: ready";
						text = text.Length > 0 ? text + "   " + look : look;
					}
				}
			}
			catch { text = ""; }
			_cdText = text;
			return text;
		}

		// the Random Look plugin's own button for this Person (its saved creator + ticked types); returns the status line
		private string PressRandomLook(Atom a, PersonCfg cfg, float now)
		{
			if (!cfg.Active || !cfg.RandomLook) return "random look: switched off meanwhile";
			PluginInfo info;
			if (!Chainloader.PluginInfos.TryGetValue(RandomLookGuid, out info) || info == null || info.Instance == null) return "random look: the VPB Random Look plugin is not loaded";
			MethodInfo m = info.Instance.GetType().GetMethod("RandomLookFor", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(string) }, null);
			if (m == null) return "random look: this VPB Random Look build has no RandomLookFor";
			string error = m.Invoke(info.Instance, new object[] { a.uid }) as string;
			if (error != null) { Logger.LogWarning("Orgasm Suite: random look on " + a.uid + " not started: " + error); return "random look not started: " + error; }
			_lastLookAt = now;
			Logger.LogInfo("Orgasm Suite: orgasm on " + a.uid + " -> Random Look pressed");
			return "random look pressed";
		}

		private void StartTremble(Atom a, BlTrack t)
		{
			MVRScript tr = Instance(a, Tremble);
			if (tr == null) { SetStatus(a.uid + "|tremble", "tremble: AutoTremble is not on " + a.uid + " yet"); return; }
			JSONStorableBool act = tr.GetBoolJSONParam("Active");
			if (act == null || !act.val)
			{
				JSONStorableAction s = tr.GetAction("Start");
				if (s != null && s.actionCallback != null) s.actionCallback.Invoke();
			}
			t.Started = true; t.EndedAt = -1f;
			Logger.LogInfo("Orgasm Suite: BodyLanguage orgasm on " + a.uid + " -> AutoTremble started");
		}

		private void StopTremble(Atom a, BlTrack t)
		{
			t.Started = false; t.EndedAt = -1f;
			MVRScript tr = Instance(a, Tremble);
			if (tr == null) return;
			JSONStorableAction s = tr.GetAction("Stop");
			if (s != null && s.actionCallback != null) s.actionCallback.Invoke();
			Logger.LogInfo("Orgasm Suite: BodyLanguage orgasm over on " + a.uid + " -> AutoTremble stopped");
		}

		private void SetStatus(string key, string text) { _status[key] = text; }

		// the user adds the suite to a held Person (or touches one of its switches): from now on it is managed like any other
		// ------------------------------------------------------------------ remove / emergency reset
		// Takes the suite's OWN scripts off one Person (or everything, CoreControl included), one script every 0.3 s - dependants first, engines last - and
		// never while a scene is loading. Nothing is attached meanwhile; afterwards the Persons wait ("Add to this person") instead of being added again at once.
		// A script that somebody else loaded (a .var's own plugin) is never touched. BodyLanguage's own statics can only be cleared by restarting VaM.
		private readonly List<KeyValuePair<string, Comp>> _removeQueue = new List<KeyValuePair<string, Comp>>();
		private bool _removing;
		private float _nextRemoveStep, _resetArmedUntil;
		private int _removedCount;
		private string _removeLabel = "";
		private static readonly Comp[] RemoveOrder = { FullHud, LiteHud, Tremble, Sexy, Bridge, Lite, Full, Zaje };

		private void StartRemove(Atom only, bool all)
		{
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			if (sc.isLoading) { SetMessage("A scene is loading - try again in a moment."); return; }
			try
			{
				_removeQueue.Clear(); _removedCount = 0;
				foreach (KeyValuePair<string, BlTrack> kv in _blTrack)
				{
					if (!kv.Value.Started) continue;
					try { Atom ta = sc.GetAtomByUid(kv.Key); if (ta != null) StopTremble(ta, kv.Value); } catch { }
				}
				List<Atom> atoms = sc.GetAtoms();
				for (int c = 0; c < RemoveOrder.Length; c++)
				{
					Comp comp = RemoveOrder[c];
					for (int i = 0; atoms != null && i < atoms.Count; i++)
					{
						Atom a = atoms[i];
						if (a == null) continue;
						if (comp == Zaje) { if (!all || a.type != "CoreControl") continue; }
						else if (a.type != "Person" || (!all && a != only)) continue;
						MVRPluginManager mgr = FindManager(a);
						if (mgr != null && OurSlot(mgr, comp) != null) _removeQueue.Add(new KeyValuePair<string, Comp>(a.uid, comp));
					}
				}
				for (int i = 0; atoms != null && i < atoms.Count; i++)
					if (atoms[i] != null && atoms[i].type == "Person" && (all || atoms[i] == only)) CfgFor(atoms[i].uid).Held = true;   // not added again until asked
				_removeLabel = all ? "Emergency reset" : "Remove";
				_removing = true; _nextRemoveStep = 0f;
				Logger.LogInfo("Orgasm Suite: " + _removeLabel + ": " + _removeQueue.Count + " script(s) to take off" + (all ? " (everything)" : " (" + only.uid + ")"));
				SetMessage(_removeLabel + ": taking " + _removeQueue.Count + " script(s) off...");
			}
			catch (Exception e) { _removing = false; Logger.LogWarning("Orgasm Suite: " + _removeLabel + " failed to start: " + e.Message); SetMessage("Could not start: " + e.Message); }
		}

		private void ProcessRemove()
		{
			float now = Time.realtimeSinceStartup;
			if (now < _nextRemoveStep) return;
			_nextRemoveStep = now + 0.3f;
			SuperController sc = SuperController.singleton;
			if (_removeQueue.Count == 0)
			{
				_removing = false;
				_scripts.Clear(); _pushed.Clear(); _collisionPushed.Clear(); _attachedAt.Clear(); _blTrack.Clear(); _rl.Clear(); _blDefaulted.Clear();
				_nextScan = now + 1f;
				SavePeople();
				Logger.LogInfo("Orgasm Suite: " + _removeLabel + " done: " + _removedCount + " script(s) taken off.");
				SetMessage(_removeLabel + " done: " + _removedCount + " script(s) taken off. 'Add to this person' brings the suite back.");
				return;
			}
			KeyValuePair<string, Comp> job = _removeQueue[0];
			_removeQueue.RemoveAt(0);
			try
			{
				Atom a = sc == null ? null : sc.GetAtomByUid(job.Key);
				MVRPluginManager mgr = a == null ? null : FindManager(a);
				MVRPlugin slot = mgr == null ? null : OurSlot(mgr, job.Value);
				if (slot != null)
				{
					Logger.LogInfo("Orgasm Suite: " + _removeLabel + ": removing " + job.Value.Label + " from " + job.Key);
					mgr.RemovePluginWithUID(slot.uid);
					_removedCount++;
				}
			}
			catch (Exception e) { Logger.LogWarning("Orgasm Suite: " + _removeLabel + ": could not remove " + job.Value.Label + " from " + job.Key + ": " + e.Message); }
		}

		private void Release(string uid, bool turnOn)
		{
			PersonCfg c = CfgFor(uid);
			c.Held = false;
			if (turnOn) { c.On = true; c.ModeOn = true; }
			SavePeople();
			_nextScan = 0f; _pushed.Clear(); _collisionPushed.Clear();
		}

		private void SetAutoAddOnLoad(bool v)
		{
			_autoAddOnLoad.Value = v;
			if (v) foreach (PersonCfg c in _cfg.Values) c.Held = false;   // switching it on brings every waiting Person in
			_nextScan = 0f; _pushed.Clear(); _collisionPushed.Clear();
			Config.Save();
		}

		// where touch arousal may come from: Lite gets its two switches, BodyLanguage a filter in its touch code
		private readonly Dictionary<string, string> _collisionPushed = new Dictionary<string, string>();

		private void PushCollisionMode(Atom a, PersonCfg cfg, bool lite)
		{
			try
			{
				if (!cfg.Active) return;
				MVRScript m = Instance(a, lite ? Lite : Full);
				if (m == null) return;
				string sig = cfg.Collision + "|" + m.GetInstanceID();
				string old;
				if (_collisionPushed.TryGetValue(a.uid, out old) && old == sig) return;
				if (lite)
				{
					JSONStorableBool self = m.GetBoolJSONParam("Allow Self Stimulation");
					JSONStorableBool other = m.GetBoolJSONParam("Allow Other Stimulation");
					if (self == null || other == null) return;
					self.val = cfg.Collision == 2 || cfg.Collision == 3;
					other.val = cfg.Collision == 1 || cfg.Collision == 3;
				}
				else
				{
					Type t = m.GetType().Assembly.GetType("OrgasmSuiteFilter");
					FieldInfo f = t == null ? null : t.GetField("Mode", BindingFlags.Public | BindingFlags.Static);
					if (f == null) return;
					f.SetValue(null, cfg.Collision);
				}
				_collisionPushed[a.uid] = sig;
			}
			catch { }
		}

		// what the arousal / stimulation HUD shows: BodyLanguage Lite's "Arousal", BodyLanguage's "Stimulation"
		private sealed class LiquidSrc { public MVRScript Script; public JSONStorableFloat Param; }
		private readonly Dictionary<string, LiquidSrc> _liquid = new Dictionary<string, LiquidSrc>();

		private LiquidSrc FindLiquid(Atom a, bool lite)
		{
			MVRScript m = Instance(a, lite ? Lite : Full);
			if (m == null) return null;
			JSONStorableFloat f = m.GetFloatJSONParam(lite ? "Arousal" : "Stimulation");
			if (f == null) return null;
			LiquidSrc l = new LiquidSrc();
			l.Script = m; l.Param = f;
			return l;
		}

		// 0..1, or -1 when the engine is not running on that Person
		public float LiquidValue(string uid)
		{
			LiquidSrc l;
			if (string.IsNullOrEmpty(uid) || !_liquid.TryGetValue(uid, out l) || l == null || l.Script == null || l.Param == null) return -1f;
			float span = l.Param.max - l.Param.min;
			return span > 0.0001f ? Mathf.Clamp01((l.Param.val - l.Param.min) / span) : Mathf.Clamp01(l.Param.val);
		}

		// ZajeShuffle is one script for the whole session: it stays while any managed Person still wants a shuffle on orgasm
		private bool AnyWantsShuffle()
		{
			if (!_installed) return false;
			for (int i = 0; i < _people.Count; i++)
			{
				PersonCfg c = CfgFor(_people[i].uid);
				if (c.Active && c.Shuffle) return true;
			}
			return false;
		}

		// BodyLanguage keeps a static singleton: one Person at a time. Whoever already has it keeps it; only when nobody does the
		// Person that sorts first among those asking gets it
		private bool BodyLanguageFree(Atom forAtom, out string why)
		{
			why = "";
			// BodyLanguage removes itself from a man ("Please put BodyLanguage on a female atom"): a man can neither run it nor block it
			if (!IsFemale(forAtom)) { why = "BodyLanguage works on a female Person only: men use Lite."; return false; }
			if (Instance(forAtom, Full) != null) return true;
			for (int i = 0; i < _people.Count; i++)
			{
				Atom o = _people[i];
				if (o == forAtom || !IsFemale(o)) continue;
				if (Instance(o, Full) != null) { why = "BodyLanguage runs on one Person at a time: " + o.uid + " has it. Switch it off there first (Mode > BodyLanguage off, or 'Remove from this person')."; return false; }
			}
			for (int i = 0; i < _people.Count; i++)
			{
				Atom o = _people[i];
				if (o == forAtom || !IsFemale(o)) continue;
				PersonCfg c = CfgFor(o.uid);
				if (c.Active && c.Engine == "BodyLanguage" && string.CompareOrdinal(o.uid, forAtom.uid) < 0) { why = "BodyLanguage is waiting: " + o.uid + " asked for it first."; return false; }
			}
			return true;
		}

		// attach / detach one component so it matches `want`; returns true when it changed something (one change per scan keeps load spikes apart)
		private bool Apply(Atom atom, MVRPluginManager mgr, Comp c, bool want, ref bool alreadyDidOne, out string status)
		{
			status = "";
			MVRPlugin slot = OurSlot(mgr, c);
			MVRScript inst = Instance(atom, c);
			bool ext = ExternalSlot(mgr, c);
			string key = atom.uid + "|" + c.Key;
			if (!want)
			{
				if (slot != null)
				{
					if (alreadyDidOne) { status = "waiting to detach"; return alreadyDidOne; }
					try
					{
						mgr.RemovePluginWithUID(slot.uid);
						_attachedAt.Remove(key);
						status = "detached";
						return true;
					}
					catch (Exception e) { status = "could not detach: " + e.Message; Logger.LogWarning("Orgasm Suite: detach " + c.Label + " on " + atom.uid + ": " + e.Message); }
				}
				else status = inst != null || ext ? "running (not ours, left alone)" : "off";
				return alreadyDidOne;
			}
			if (slot == null)
			{
				if ((inst != null || ext) && _replaceVar != null && _replaceVar.Value)
				{
					if (alreadyDidOne) { status = "the .var version will be replaced next"; return alreadyDidOne; }
					string rs;
					if (ReplaceForeign(atom, mgr, c, out rs)) { status = rs; return true; }
					status = rs; return alreadyDidOne;
				}
				if (inst != null || ext) { status = "using the one already on " + atom.uid + " (not ours)"; return alreadyDidOne; }
				if (alreadyDidOne) { status = "queued"; return alreadyDidOne; }
				try
				{
					// logged BEFORE the call: if VaM dies inside it, this is the last line in the log
					Logger.LogInfo("Orgasm Suite: attaching " + c.Label + " to " + atom.uid + "...");
					MVRPlugin np = mgr.CreatePlugin();
					if (np == null || np.pluginURLJSON == null) throw new InvalidOperationException("VaM could not make a plugin slot");
					np.pluginURLJSON.val = c.Url;
					_attachedAt[key] = Time.realtimeSinceStartup;
					status = "attached, loading...";
					Logger.LogInfo("Orgasm Suite: attached " + c.Label + " to " + atom.uid);
					return true;
				}
				catch (Exception e)
				{
					status = "could not attach: " + e.Message;
					Logger.LogWarning("Orgasm Suite: attach " + c.Label + " on " + atom.uid + ": " + e.Message);
					return alreadyDidOne;
				}
			}
			if (inst == null)
			{
				float t;
				bool known = _attachedAt.TryGetValue(key, out t);
				if (!known) { _attachedAt[key] = Time.realtimeSinceStartup; t = Time.realtimeSinceStartup; }
				status = Time.realtimeSinceStartup - t > 25f ? "slot present but no script came up (compile error? see the VaM log)" : "loading...";
				return alreadyDidOne;
			}
			if (!inst.enabled) { try { inst.enabled = true; } catch { } }
			status = "running";
			RestoreCarried(atom, c, inst, key);
			return alreadyDidOne;
		}

		// ------------------------------------------------------------------ replacing a scene's own .var version of a script
		// The .var plugin's settings are read first (its own JSON), the slot is removed, the suite's version is attached on the next scan and the
		// settings are put back once its Init is done. The two never run side by side (that is what used to double the cost and the physics).
		private readonly Dictionary<string, JSONClass> _carry = new Dictionary<string, JSONClass>();

		private bool ReplaceForeign(Atom atom, MVRPluginManager mgr, Comp c, out string status)
		{
			status = "using the one already on " + atom.uid + " (could not find its slot to replace)";
			MVRPlugin victim = null;
			foreach (MVRPlugin p in SlotsOf(mgr))
			{
				string u = UrlOf(p).Replace('\\', '/');
				if (UrlIs(u, c)) continue;
				for (int e = 0; e < c.Ext.Length && victim == null; e++)
					if (u.EndsWith("/" + c.Ext[e], StringComparison.OrdinalIgnoreCase)) victim = p;
				if (victim != null) break;
			}
			if (victim == null) return false;
			try
			{
				string key = atom.uid + "|" + c.Key;
				MVRScript old = Instance(atom, c);
				if (old != null)
				{
					JSONClass j = old.GetJSON(true, true, false);
					if (j != null) { try { TrimCarried(j); } catch (MissingMethodException) { } _carry[key] = j; }
				}
				Logger.LogInfo("Orgasm Suite: replacing the .var " + c.Label + " on " + atom.uid + " (" + UrlOf(victim) + ") with the suite's own version");
				mgr.RemovePluginWithUID(victim.uid);
				_scripts.Remove(atom);
				status = "replacing the .var version...";
				return true;
			}
			catch (Exception e)
			{
				status = "could not replace the .var version: " + e.Message;
				Logger.LogWarning("Orgasm Suite: replace " + c.Label + " on " + atom.uid + ": " + e.Message);
				return false;
			}
		}

		// the keys that belong to the slot / the old script, not to its settings (kept out of the carried copy)
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static void TrimCarried(JSONClass j)
		{
			try { foreach (string k in new string[] { "id", "enabled", "pluginLabel" }) if (j.HasKey(k)) j.Remove(k); }
			catch (Exception) { }
		}

		private void RestoreCarried(Atom atom, Comp c, MVRScript inst, string key)
		{
			JSONClass j;
			if (!_carry.TryGetValue(key, out j)) return;
			float t;
			if (!_attachedAt.TryGetValue(key, out t) || Time.realtimeSinceStartup - t < 5f) return;   // let its own Init finish first
			_carry.Remove(key);
			try
			{
				inst.RestoreFromJSON(j, true, true, null, false);
				inst.LateRestoreFromJSON(j, true, true, false);
				Logger.LogInfo("Orgasm Suite: " + c.Label + " on " + atom.uid + ": the settings of the replaced .var version were carried over");
			}
			catch (Exception e) { Logger.LogWarning("Orgasm Suite: carrying the settings of " + c.Label + " on " + atom.uid + " over: " + e.Message); }
		}

		// the window's choices become FluidBridge's own switches (pushed once per change, so the plugin's own UI still works in between)
		private void PushBridgeSettings(Atom a, PersonCfg cfg)
		{
			try
			{
				MVRScript fb = Instance(a, Bridge);
				if (fb == null) return;
				bool blOwnsTremble = cfg.Engine == "BodyLanguage";   // the suite follows BodyLanguage's orgasm itself (TrackBodyLanguageOrgasm)
				string sig = (blOwnsTremble ? "B" : "L") + (cfg.Fluids ? "1" : "0") + (cfg.Tremble ? "1" : "0") + (cfg.Shuffle ? "1" : "0") + (cfg.Wet ? "1" : "0") + (cfg.Wardrobe ? "1" : "0") + cfg.ShuffleDelay.ToString("0.##") + "c" + cfg.ShuffleCooldown.ToString("0.#") + fb.GetInstanceID();
				// the shuffle switch is checked on EVERY scan, not only when a setting changed: a scene's own restore, a preset or FluidBridge's own default can flip it back on
				JSONStorableBool zs = fb.GetBoolJSONParam("ZajeShuffle on orgasm"); if (zs != null && zs.val != cfg.Shuffle) zs.val = cfg.Shuffle;
				string old;
				if (_pushed.TryGetValue(a.uid, out old) && old == sig) return;
				JSONStorableBool b = fb.GetBoolJSONParam("Use SexyFluids"); if (b != null) b.val = cfg.Fluids;
				b = fb.GetBoolJSONParam("AutoTremble on orgasm"); if (b != null) b.val = cfg.Tremble && !blOwnsTremble;
				b = fb.GetBoolJSONParam("ZajeShuffle on orgasm"); if (b != null) b.val = cfg.Shuffle;
				b = fb.GetBoolJSONParam("Apply Wet Clothes preset on orgasm"); if (b != null) b.val = cfg.Wet;
				b = fb.GetBoolJSONParam("Random clothing on orgasm"); if (b != null) b.val = cfg.Wardrobe;
				JSONStorableFloat df = fb.GetFloatJSONParam("ZajeShuffle delay (sec)"); if (df != null) df.val = cfg.ShuffleDelay;
				JSONStorableFloat cdf = fb.GetFloatJSONParam("ZajeShuffle cooldown (min)"); if (cdf != null) cdf.val = cfg.ShuffleCooldown;
				_pushed[a.uid] = sig;
			}
			catch { }
		}

		// ------------------------------------------------------------------ window
		private void SetMessage(string s) { _message = s; _messageUntil = Time.realtimeSinceStartup + 6.0; }

		private void SetScale(float v)
		{
			_scale.Value = Mathf.Clamp((float)Math.Round(v, 1), 0.5f, 2.5f);
			Config.Save();
		}

		[DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
		[DllImport("Shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
		[StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

		private float _cachedDpi = -1f;
		private double _nextDpiProbe;

		private float DpiScale()
		{
			if (_dpiAware != null && !_dpiAware.Value) return 1f;
			double now = Time.realtimeSinceStartup;
			if (_cachedDpi > 0f && now < _nextDpiProbe) return _cachedDpi;
			_nextDpiProbe = now + 5.0;
			float r = 1f;
			bool got = false;
			try
			{
				POINT pt; pt.X = (int)_win.x; pt.Y = (int)_win.y;
				IntPtr mon = MonitorFromPoint(pt, 2);
				uint dx, dy;
				if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx > 0) { r = dx / 96f; got = true; }
			}
			catch { got = false; }
			if (!got)
			{
				try { float d = Screen.dpi; if (d > 0f) { r = d / 96f; got = true; } } catch { }
			}
			_cachedDpi = Mathf.Clamp(got ? r : 1f, 1f, 2.5f);
			return _cachedDpi;
		}

		private ZeroT.UiKit.RlImguiExternal _ext;
		private readonly ZeroT.UiKit.RlChrome.WindowHome _home = new ZeroT.UiKit.RlChrome.WindowHome();

		private void DrawExternal(float w, float h)
		{
			Rect panel = new Rect(0f, 0f, w, h);
			float es = Mathf.Clamp(_scale.Value, 0.3f, 2.5f);
			Fx.Window(panel, es, false);
			DrawWindow(panel, es, false);
		}

		private void OnGUI()
		{
			if (_perfLog != null && _perfLog.Value && Event.current.type == EventType.Repaint) { _swG.Start(); try { OnGuiCore(); } finally { _swG.Stop(); _perfGui++; } }
			else OnGuiCore();
		}

		private void OnGuiCore()
		{
			if (_showWindow == null || !_showWindow.Value) return;
			// the window uses explicit rectangles only (no IMGUI layout), so the Layout pass and key / move events have nothing to draw or answer
			EventType et = Event.current.type;
			if (et != EventType.Repaint && et != EventType.MouseDown && et != EventType.MouseUp && et != EventType.MouseDrag) return;
			if (_ext == null) _ext = new ZeroT.UiKit.RlImguiExternal(this, "Window", "Orgasm Suite");
			if (_ext.Run(DrawExternal)) return;
			float scale = DpiScale() * Mathf.Clamp(_scale.Value, 0.3f, 2.5f);
			bool collapsed = _collapsed.Value;
			float w = _win.width * scale;
			float h = (collapsed ? CollapsedHeight() : _win.height) * scale;
			_home.Begin(ref _win);
			_win.x = Mathf.Clamp(_win.x, -(w - 60f), Mathf.Max(0f, Screen.width - 60f));
			_win.y = Mathf.Clamp(_win.y, 0f, Mathf.Max(0f, Screen.height - 24f));
			_home.End(ref _win);
			Rect panel = new Rect(_win.x, _win.y, w, h);
			Fx.Window(panel, scale, collapsed);
			DrawWindow(panel, scale, collapsed);
		}

		private static readonly string[] PctText = BuildPct();
		private static string[] BuildPct() { string[] a = new string[101]; for (int i = 0; i <= 100; i++) a[i] = i + " %"; return a; }
		private static string Pct(float v) { return PctText[Mathf.Clamp(Mathf.RoundToInt(v * 100f), 0, 100)]; }
		private float _cooldownShownLast = -1f;
		private string _cooldownShownText = "1.0 MIN";
		private string CooldownText(float v)
		{
			if (v != _cooldownShownLast) { _cooldownShownLast = v; _cooldownShownText = v.ToString("0.0") + " MIN"; }
			return _cooldownShownText;
		}
		private float _delayShownLast = -1f;
		private string _delayShownText = "0.0 S";
		private string DelayText(float v)
		{
			if (v != _delayShownLast) { _delayShownLast = v; _delayShownText = v.ToString("0.0") + " S"; }
			return _delayShownText;
		}

		private static string Fit(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "~"; }

		private void DrawWindow(Rect panel, float s, bool collapsed)
		{
			float pad = 14f * s, lh = 22f * s;
			int ts = Mathf.Max(9, Mathf.RoundToInt(13f * s));
			Fx.Text(new Rect(panel.x + pad, panel.y + 6f * s, panel.width - 150f * s, 22f * s), Fx.Spaced("Orgasm Suite"), ts, TextAnchor.MiddleLeft, Fx.Ink, true);
			float bw = 24f * s, bh = 18f * s, gap = 4f * s, by = panel.y + 8f * s;
			float bx = panel.xMax - pad - (4f * bw + 3f * gap);
			if (Fx.Mini(new Rect(bx, by, bw, bh), "S-", s)) SetScale(_scale.Value - 0.1f);
			if (Fx.Mini(new Rect(bx + (bw + gap), by, bw, bh), "S+", s)) SetScale(_scale.Value + 0.1f);
			if (Fx.Mini(new Rect(bx + 2f * (bw + gap), by, bw, bh), collapsed ? "+" : "-", s)) { _collapsed.Value = !collapsed; Config.Save(); }
			if (Fx.Mini(new Rect(bx + 3f * (bw + gap), by, bw, bh), "x", s)) { _showWindow.Value = false; Config.Save(); }
			HandleDragResize(panel, s, collapsed);
			if (collapsed)
			{
				// the collapsed bar keeps every active Person's arousal / stimulation level in view: the same liquid bar and value as the full window
				List<Row> rows = CollapsedRows();
				float ry = panel.y + 36f * s, rh = 20f * s, nameW = 70f * s, cpw = 46f * s;
				if (rows.Count == 0)
					Fx.Text(new Rect(panel.x + pad, ry, panel.width - 2f * pad, rh), Fx.Spaced("No person active"), Mathf.Max(8, Mathf.RoundToInt(10f * s)), TextAnchor.MiddleLeft, Fx.Dim, false);
				for (int ri = 0; ri < rows.Count; ri++)
				{
					Row r = rows[ri];
					float cv = r.Fake >= 0f ? r.Fake : (_previewFill.Value >= 0f ? _previewFill.Value : LiquidValue(r.Uid));
					Color sc = r.Lite ? Fx.Lite : Fx.Full;
					Fx.Text(new Rect(panel.x + pad, ry, nameW, rh), Fit(r.Name, 9).ToUpperInvariant(), Mathf.Max(8, Mathf.RoundToInt(10f * s)), TextAnchor.MiddleLeft, sc, false);
					Fx.Liquid(new Rect(panel.x + pad + nameW, ry, panel.width - 2f * pad - nameW - cpw - gap, rh), Mathf.Max(0f, cv), sc, s, 7200 + ri);
					Fx.Text(new Rect(panel.xMax - pad - cpw, ry, cpw, rh), cv < 0f ? "-- %" : Pct(cv), Mathf.Max(8, Mathf.RoundToInt(10f * s)), TextAnchor.MiddleRight, Fx.Ink, false);
					ry += 24f * s;
				}
				return;
			}
			// the rule under the title: hairline, node dots at both ends, a brighter stretch in the middle
			float ty = panel.y + 34f * s;
			Fx.TitleRule(panel.x + pad, ty, panel.width - 2f * pad, s);

			float x = panel.x + pad, w = panel.width - 2f * pad, y = panel.y + 44f * s;
			int small = Mathf.Max(8, Mathf.RoundToInt(10f * s));

			if (!_installed)
			{
				Fx.Text(new Rect(x, y, w, 60f * s), "THE EMBEDDED SCRIPTS COULD NOT BE WRITTEN\n" + _installNote, small, TextAnchor.UpperLeft, Fx.Amber, false);
				return;
			}

			// ---- person picker
			if (_people.Count == 0)
			{
				Fx.Text(new Rect(x, y, w, lh), Fx.Spaced("No person atom yet"), small, TextAnchor.MiddleLeft, Fx.Dim, false);
				y += lh + 6f * s;
			}
			else
			{
				int per = 3;
				int pages = (_people.Count + per - 1) / per;
				_page = Mathf.Clamp(_page, 0, Mathf.Max(0, pages - 1));
				float arrow = 22f * s;
				float tw = (w - (pages > 1 ? 2f * (arrow + gap) : 0f)) / per;
				float tx = x;
				if (pages > 1)
				{
					if (Fx.Mini(new Rect(tx, y, arrow, lh), "<", s)) _page = (_page + pages - 1) % pages;
					tx += arrow + gap;
				}
				for (int i = 0; i < per; i++)
				{
					int idx = _page * per + i;
					if (idx >= _people.Count) break;
					Atom a2 = _people[idx];
					bool sel = a2.uid == _uid;
					bool fem;
					string g = _female.TryGetValue(a2.uid, out fem) && !fem ? "M " : "F ";
					if (Fx.Button(new Rect(tx + i * tw, y, tw - gap, lh), g + Fit(a2.uid, 9), Fx.Amber, sel, s, false)) { _uid = a2.uid; _lastUid.Value = _uid; Config.Save(); }
				}
				if (pages > 1 && Fx.Mini(new Rect(x + w - arrow, y, arrow, lh), ">", s)) _page = (_page + 1) % pages;
				y += lh + 8f * s;
			}

			PersonCfg cfg = string.IsNullOrEmpty(_uid) ? null : CfgFor(_uid);
			bool enabled = GUI.enabled;
			GUI.enabled = enabled && cfg != null;
			bool changed = false;
			bool isLite = cfg == null || cfg.Engine != "BodyLanguage";
			Color side = isLite ? Fx.Lite : Fx.Full;

			// ---- master: parks / restores everything on this Person; every other choice below is kept while it is off
			if (!PersonCfg.GlobalOn)
			{
				if (Fx.Button(new Rect(x, y, w, lh), "Switched off: turn on", Fx.Amber, false, s)) { _active.Value = true; Config.Save(); }
			}
			else if (cfg != null && cfg.Held)
			{
				if (Fx.Button(new Rect(x, y, w, lh), "Add to this person", Fx.Amber, false, s)) Release(_uid, true);
			}
			else if (Fx.Button(new Rect(x, y, w, lh), cfg != null && cfg.On ? "Suite on" : "Suite off", Fx.Amber, cfg != null && cfg.On, s) && cfg != null) { cfg.On = !cfg.On; changed = true; }
			y += lh;
			// ---- auto-add on scene load: off = nothing is attached to a Person until it is added here
			if (Fx.Toggle(new Rect(x, y, w, lh), "Auto-add on scene load", _autoAddOnLoad.Value, Fx.Amber, s, false)) SetAutoAddOnLoad(!_autoAddOnLoad.Value);
			y += lh;
			// ---- take it off: this Person only / everything (two clicks)
			{
				float hw0 = (w - gap) / 2f;
				bool armed = Time.realtimeSinceStartup < _resetArmedUntil;
				if (Fx.Button(new Rect(x, y, hw0, lh), _removing ? "Removing..." : "Remove this person", Fx.Lite, false, s, false) && !_removing)
				{
					Atom selAtom = SuperController.singleton == null || string.IsNullOrEmpty(_uid) ? null : SuperController.singleton.GetAtomByUid(_uid);
					if (selAtom != null) StartRemove(selAtom, false); else SetMessage("No Person selected.");
				}
				if (Fx.Button(new Rect(x + hw0 + gap, y, hw0, lh), armed ? "Click again: RESET ALL" : "Emergency reset", Fx.Amber, armed, s, false) && !_removing)
				{
					if (armed) { _resetArmedUntil = 0f; StartRemove(null, true); }
					else { _resetArmedUntil = Time.realtimeSinceStartup + 4f; SetMessage("Emergency reset removes EVERY suite script from every Person and CoreControl. Click again within 4 s to do it."); }
				}
			}
			y += lh + 8f * s;

			// ---- mode: each engine is its own switch for this Person (click the lit one to turn it off, the other one to change over)
			Fx.Section(new Rect(x, y, w, 16f * s), "Mode", s);
			y += 20f * s;
			float ew = (w - gap) / 2f;
			bool liteOn = cfg != null && cfg.ModeOn && isLite, fullOn = cfg != null && cfg.ModeOn && !isLite;
			if (Fx.Button(new Rect(x, y, ew, lh), liteOn ? "Lite on" : "Lite off", Fx.Lite, liteOn, s, false) && cfg != null)
			{
				if (liteOn) cfg.ModeOn = false; else { cfg.Engine = "Lite"; cfg.ModeOn = true; }
				changed = true;
			}
			bool selFemale = true; { bool fv; if (!string.IsNullOrEmpty(_uid) && _female.TryGetValue(_uid, out fv)) selFemale = fv; }
			if (Fx.Button(new Rect(x + ew + gap, y, ew, lh), fullOn ? "BodyLanguage on" : (selFemale ? "BodyLanguage off" : "BL: women only"), Fx.Full, fullOn, s, false) && cfg != null)
			{
				if (!selFemale && !fullOn) SetMessage("BodyLanguage works on a female Person only - men use Lite.");
				else
				{
					if (fullOn) cfg.ModeOn = false; else { cfg.Engine = "BodyLanguage"; cfg.ModeOn = true; }
					changed = true;
				}
			}
			y += lh + 10f * s;

			// ---- the level: a bar that fills with liquid, driven by the same value as the arousal / stimulation HUD
			Fx.Section(new Rect(x, y, w, 16f * s), isLite ? "Arousal" : "Stimulation", s);
			y += 20f * s;
			float lv = _previewFill.Value >= 0f ? _previewFill.Value : LiquidValue(_uid);
			float pw = 54f * s;
			Fx.Liquid(new Rect(x, y, w - pw - gap, 26f * s), Mathf.Max(0f, lv), side, s, 7100);
			Fx.Text(new Rect(x + w - pw, y, pw, 26f * s), lv < 0f ? "-- %" : Pct(lv), small, TextAnchor.MiddleRight, Fx.Ink, false);
			y += 26f * s + 10f * s;

			// ---- where touch arousal may come from
			Fx.Section(new Rect(x, y, w, 16f * s), "Collision arousal", s);
			y += 20f * s;
			float cw = (w - 3f * gap) / 4f;
			string[] cnames = { "None", "Self", "Person/CUA", "Both" };
			int[] cvals = { 0, 2, 1, 3 };
			for (int ci = 0; ci < 4; ci++)
				if (Fx.Button(new Rect(x + ci * (cw + gap), y, cw, lh), cnames[ci], side, cfg != null && cfg.Collision == cvals[ci], s, false) && cfg != null && cfg.Collision != cvals[ci]) { cfg.Collision = cvals[ci]; changed = true; }
			y += lh + 10f * s;

			// ---- what happens during an orgasm: one switch per module, in the colour of the side
			float hw = (w - gap) / 2f;
			Fx.Section(new Rect(x, y, w, 16f * s), "During orgasm", s);
			y += 20f * s;
			if (Fx.Toggle(new Rect(x, y, hw, lh), "AutoTremble", cfg != null && cfg.Tremble, side, s) && cfg != null) { cfg.Tremble = !cfg.Tremble; changed = true; }
			if (Fx.Toggle(new Rect(x + hw + gap, y, hw, lh), "ZajeShuffle", cfg != null && cfg.Shuffle, side, s) && cfg != null) { cfg.Shuffle = !cfg.Shuffle; changed = true; }
			y += lh;
			if (Fx.Toggle(new Rect(x, y, hw, lh), "SexyFluids", cfg != null && cfg.Fluids, side, s) && cfg != null) { cfg.Fluids = !cfg.Fluids; changed = true; }
			if (Fx.Toggle(new Rect(x + hw + gap, y, hw, lh), "Wet clothes", cfg != null && cfg.Wet, side, s) && cfg != null) { cfg.Wet = !cfg.Wet; changed = true; }
			y += lh;
			if (Fx.Toggle(new Rect(x, y, hw, lh), "Wardrobe", cfg != null && cfg.Wardrobe, side, s) && cfg != null) { cfg.Wardrobe = !cfg.Wardrobe; changed = true; }
			if (Fx.Toggle(new Rect(x + hw + gap, y, hw, lh), isLite ? "Arousal HUD" : "Stimulation HUD", cfg != null && cfg.Hud, side, s) && cfg != null) { cfg.Hud = !cfg.Hud; changed = true; }
			y += lh;
			if (Fx.Toggle(new Rect(x, y, hw, lh), "Random look", cfg != null && cfg.RandomLook, side, s) && cfg != null) { cfg.RandomLook = !cfg.RandomLook; changed = true; }
			y += lh + 10f * s;

			// ---- how long after the orgasm ZajeShuffle runs: the segmented loading bar
			Fx.Section(new Rect(x, y, w, 16f * s), "Shuffle delay", s);
			y += 20f * s;
			float delayShown = cfg != null ? cfg.ShuffleDelay : 0f;
			float vw = 54f * s;
			float nv = Fx.Bar(new Rect(x, y, w - vw - gap, 18f * s), delayShown / 30f, side, s, 7001);
			Fx.Text(new Rect(x + w - vw, y, vw, 18f * s), DelayText(delayShown), small, TextAnchor.MiddleRight, Fx.Ink, false);
			if (cfg != null && nv >= 0f && Mathf.Abs(nv * 30f - delayShown) > 0.04f)
			{
				cfg.ShuffleDelay = Mathf.Round(nv * 300f) / 10f;
				_saveAt = Time.realtimeSinceStartup + 0.6f;   // saved when the bar has stopped moving
				_pushed.Clear();
			}
			y += 18f * s + 12f * s;

			// ---- how long after a shuffle ran before another orgasm may shuffle again (1..10 minutes, one press of the bar = half a minute)
			Fx.Section(new Rect(x, y, w, 16f * s), "Shuffle cooldown", s);
			y += 20f * s;
			float cooldownShown = cfg != null ? cfg.ShuffleCooldown : 1f;
			float cv2 = Fx.Bar(new Rect(x, y, w - vw - gap, 18f * s), (cooldownShown - 1f) / 9f, side, s, 7002);
			Fx.Text(new Rect(x + w - vw, y, vw, 18f * s), CooldownText(cooldownShown), small, TextAnchor.MiddleRight, Fx.Ink, false);
			if (cfg != null && cv2 >= 0f)
			{
				float nc = Mathf.Clamp(Mathf.Round((1f + cv2 * 9f) * 2f) / 2f, 1f, 10f);
				if (Mathf.Abs(nc - cooldownShown) > 0.01f)
				{
					cfg.ShuffleCooldown = nc;
					_saveAt = Time.realtimeSinceStartup + 0.6f;
					_pushed.Clear();
				}
			}
			y += 18f * s + 12f * s;

			// ---- Random look: how long after the orgasm the VPB Random Look button is pressed, and how long before another orgasm may press it again
			if (cfg != null && cfg.RandomLook)
			{
				Fx.Section(new Rect(x, y, w, 16f * s), "Random look delay", s);
				y += 20f * s;
				float lookDelayShown = cfg.RandomLookDelay;
				float lw = 54f * s;
				float ld = Fx.Bar(new Rect(x, y, w - lw - gap, 18f * s), lookDelayShown / 30f, side, s, 7003);
				Fx.Text(new Rect(x + w - lw, y, lw, 18f * s), DelayText(lookDelayShown), small, TextAnchor.MiddleRight, Fx.Ink, false);
				if (ld >= 0f && Mathf.Abs(ld * 30f - lookDelayShown) > 0.04f)
				{
					cfg.RandomLookDelay = Mathf.Round(ld * 300f) / 10f;
					_saveAt = Time.realtimeSinceStartup + 0.6f;
				}
				y += 18f * s + 12f * s;
				Fx.Section(new Rect(x, y, w, 16f * s), "Random look cooldown", s);
				y += 20f * s;
				float lookCdShown = cfg.RandomLookCooldown;
				float lcv = Fx.Bar(new Rect(x, y, w - lw - gap, 18f * s), (lookCdShown - 1f) / 9f, side, s, 7004);
				Fx.Text(new Rect(x + w - lw, y, lw, 18f * s), CooldownText(lookCdShown), small, TextAnchor.MiddleRight, Fx.Ink, false);
				if (lcv >= 0f)
				{
					float lnc = Mathf.Clamp(Mathf.Round((1f + lcv * 9f) * 2f) / 2f, 1f, 10f);
					if (Mathf.Abs(lnc - lookCdShown) > 0.01f) { cfg.RandomLookCooldown = lnc; _saveAt = Time.realtimeSinceStartup + 0.6f; }
				}
				y += 18f * s + 12f * s;
			}

			// ---- test buttons (act on the selected Person)
			GUI.enabled = enabled && cfg != null && cfg.Active;
			if (Fx.Bracket(new Rect(x, y, hw, 24f * s), "Orgasm now", s))
			{
				// the engine's own orgasm (arousal reset, its triggers), then the bridge chain: a forced orgasm at low arousal is not a threshold crossing FluidBridge could see
				TriggerAction(isLite ? Lite : Full, isLite ? "Force Orgasm" : "Orgasm Now", "Orgasm");
				TriggerAction(Bridge, "Test Orgasm Fluids", "Orgasm");
			}
			if (Fx.Bracket(new Rect(x + hw + gap, y, hw, 24f * s), "Test fluids", s)) TriggerAction(Bridge, "Test Orgasm Fluids", "Test fluids");
			GUI.enabled = enabled;
			y += 24f * s + 10f * s;

			if (changed && cfg != null && cfg.Held) cfg.Held = false;   // touching a switch of a waiting Person adds it
			if (changed) { SavePeople(); _nextScan = 0f; _pushed.Clear(); _collisionPushed.Clear(); }

			// ---- status
			string countdown = CountdownText(cfg);
			float footer = (countdown.Length > 0 ? 52f : 34f) * s;
			float sh = Mathf.Max(40f * s, panel.yMax - y - footer - 8f * s);
			// switching on Random look adds two bars: when that leaves the status box too small, the window grows by what is missing (up to MaxH) instead of cutting the status off
			float statusWant = 110f * s;
			if (sh < statusWant && _win.height < MaxH && !_resizing)
			{
				_win.height = Mathf.Min(MaxH, _win.height + (statusWant - (panel.yMax - y - footer - 8f * s)) / s);
				SaveLayout();
				sh = Mathf.Max(40f * s, statusWant);
			}
			string text = StatusText(cfg, isLite);
			Rect view = new Rect(x, y, w, sh);
			Fx.Frame(view, s);
			Fx.Text(new Rect(view.x + 8f * s, view.y + 4f * s, view.width - 16f * s, 14f * s), Fx.Spaced("Status"), Mathf.Max(8, Mathf.RoundToInt(9f * s)), TextAnchor.UpperLeft, Fx.Dim, false);
			Fx.Text(new Rect(view.x + 8f * s, view.y + 18f * s, view.width - 16f * s, view.height - 22f * s), text.Length == 0 ? "Waiting for a Person atom..." : text.TrimEnd(), small, TextAnchor.UpperLeft, new Color(0.72f, 0.77f, 0.85f, 1f), false);
			y += sh + 6f * s;

			if (countdown.Length > 0)
			{
				Fx.Text(new Rect(x, y, w - 14f * s, 18f * s), countdown, small, TextAnchor.UpperLeft, _cdPending ? Fx.Amber : side, false);
				y += 18f * s;
			}
			string msg = Time.realtimeSinceStartup < _messageUntil ? _message : "";
			Fx.Text(new Rect(x, y, w - 14f * s, 20f * s), msg.Length > 0 ? msg : (_waitNote.Length > 0 ? _waitNote : "Scripts: " + _installNote), small, TextAnchor.UpperLeft, msg.Length > 0 ? Fx.Amber : Fx.Dim, false);
		}

		private string _statusText = "";
		private string _statusFor = "";
		private float _statusAt = -100f;

		private string StatusText(PersonCfg cfg, bool isLite)
		{
			float now = Time.realtimeSinceStartup;
			string key = _uid + "|" + isLite + "|" + (cfg == null);
			if (now - _statusAt < 0.5f && key == _statusFor) return _statusText;
			_statusAt = now; _statusFor = key;
			string text = "";
			if (!string.IsNullOrEmpty(_uid))
			{
				string st;
				if (_status.TryGetValue(_uid, out st)) text = st;
			}
			string zs;
			if (_status.TryGetValue("Zaje", out zs)) text += "ZajeShuffle (CoreControl): " + zs + "\n";
			if (cfg != null && cfg.RandomLook)
			{
				string ls; bool fm;
				if (!string.IsNullOrEmpty(_uid) && _status.TryGetValue(_uid + "|look", out ls)) text += ls + "\n";
				else text += "random look: waiting for an orgasm" + (!string.IsNullOrEmpty(_uid) && _female.TryGetValue(_uid, out fm) && !fm ? " (female Persons only)" : "") + "\n";
			}
			if (!isLite && cfg != null && !BodyLanguageResourcesPresent()) text += "BodyLanguage needs the CheesyFX.BodyLanguage_Resources package.\n";
			_statusText = text;
			return text;
		}

		// press a script's own action on the selected Person (the engine's orgasm, FluidBridge's test)
		private void TriggerAction(Comp c, string action, string what)
		{
			try
			{
				Atom a = SuperController.singleton == null ? null : SuperController.singleton.GetAtomByUid(_uid);
				MVRScript m = a == null ? null : Instance(a, c);
				if (m == null) { SetMessage(what + ": " + c.Label + " is not running on " + _uid + " yet."); return; }
				JSONStorableAction act = m.GetAction(action);
				if (act == null || act.actionCallback == null) { SetMessage(what + ": " + c.Label + " has no '" + action + "' action."); return; }
				act.actionCallback.Invoke();
				SetMessage(what + " fired on " + _uid + ".");
			}
			catch (Exception e) { SetMessage(what + " failed: " + e.Message); Logger.LogWarning("Orgasm Suite: " + what + ": " + e.Message); }
		}

		private static string Box(bool on) { return on ? "[x] " : "[ ] "; }

		private ConfigEntry<string> _previewPeople;

		// the collapsed bar: one liquid bar per Person the suite is switched on for
		private sealed class Row { public string Uid, Name; public bool Lite; public float Fake = -1f; }
		private readonly List<Row> _rows = new List<Row>();
		private float _rowsAt = -100f;

		private List<Row> CollapsedRows()
		{
			float now = Time.realtimeSinceStartup;
			if (now - _rowsAt < 0.25f && _rows.Count > 0) return _rows;
			_rowsAt = now;
			_rows.Clear();
			string fake = _previewPeople == null ? "" : _previewPeople.Value;
			if (!string.IsNullOrEmpty(fake))
			{
				string[] parts = fake.Split(',');
				for (int i = 0; i < parts.Length; i++)
				{
					string[] f = parts[i].Split(':');
					if (f.Length < 2) continue;
					Row r = new Row();
					r.Uid = r.Name = f[0].Trim();
					float v; r.Fake = float.TryParse(f[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0f;
					r.Lite = !(f.Length > 2 && f[2].Trim().ToUpperInvariant() == "B");
					_rows.Add(r);
				}
				return _rows;
			}
			for (int i = 0; i < _people.Count; i++)
			{
				PersonCfg c = CfgFor(_people[i].uid);
				if (!c.Active) continue;
				Row r = new Row();
				r.Uid = r.Name = _people[i].uid; r.Lite = c.Engine != "BodyLanguage";
				_rows.Add(r);
			}
			return _rows;
		}

		private float CollapsedHeight()
		{
			int n = Mathf.Max(1, CollapsedRows().Count);
			return 36f + n * 24f + 4f;
		}

		private float _resChecked = -100f;
		private bool _resPresent;

		// FileManager.GetPackageUids() builds a list of every installed package: not something to run on every IMGUI event
		private bool BodyLanguageResourcesPresent()
		{
			float now = Time.realtimeSinceStartup;
			if (now - _resChecked < 10f) return _resPresent;
			_resChecked = now;
			_resPresent = ScanResources();
			return _resPresent;
		}

		private bool ScanResources()
		{
			try
			{
				List<string> all = FileManager.GetPackageUids();
				for (int i = 0; all != null && i < all.Count; i++) if (all[i] != null && all[i].StartsWith("CheesyFX.BodyLanguage_Resources.")) return true;
			}
			catch { }
			return false;
		}

		private void HandleDragResize(Rect panel, float s, bool collapsed)
		{
			Rect title = new Rect(panel.x, panel.y, panel.width - 130f * s, 30f * s);
			Event e = Event.current;
			if (!collapsed)
			{
				Rect grip = new Rect(panel.xMax - 20f * s, panel.yMax - 20f * s, 18f * s, 18f * s);
				Fx.Grip(panel);   // the skin's own resize mark (no font glyph)
				if (e.type == EventType.MouseDown && grip.Contains(e.mousePosition))
				{
					_resizing = true; _resizeStartMouse = e.mousePosition; _resizeStartSize = new Vector2(_win.width, _win.height); e.Use(); return;
				}
			}
			if (e.type == EventType.MouseDown && title.Contains(e.mousePosition))
			{
				_dragging = true; _dragStartMouse = e.mousePosition; _dragStartPos = _win.position; e.Use();
			}
			else if (_resizing && e.type == EventType.MouseDrag)
			{
				_win.width = Mathf.Clamp(_resizeStartSize.x + (e.mousePosition.x - _resizeStartMouse.x) / s, MinW, MaxW);
				_win.height = Mathf.Clamp(_resizeStartSize.y + (e.mousePosition.y - _resizeStartMouse.y) / s, MinH, MaxH);
				e.Use();
			}
			else if (_dragging && e.type == EventType.MouseDrag)
			{
				_win.position = _dragStartPos + (e.mousePosition - _dragStartMouse); e.Use();
			}
			else if ((_resizing || _dragging) && e.type == EventType.MouseUp)
			{
				_resizing = false; _dragging = false; SaveLayout(); e.Use();
			}
		}

		private void SaveLayout()
		{
			_winX.Value = _win.x; _winY.Value = _win.y; _winW.Value = _win.width; _winH.Value = _win.height;
			Config.Save();
			_cachedDpi = -1f;
		}
	}
}
