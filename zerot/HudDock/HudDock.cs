using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using ZeroT.OrgasmSuite;   // the shared "UI Future Pack" skin (FutureSkin.cs is compiled into this assembly too)

namespace ZeroT.HudDock
{
	// One vertical window with a switch for every other plugin's HUD / window: show or hide each one, collapse each one, hide them all and bring
	// back exactly the ones that were showing. The other plugins already read a bool from their own BepInEx config every frame (Window.Show, GUI.Visible ...),
	// so this plugin only flips those entries; nothing is patched and a plugin that is not loaded is simply listed as such.
	[BepInPlugin(PluginGuid, "HUD Dock", "1.0.0")]
	public sealed class HudDockPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.zerot.huddock";

		// ------------------------------------------------------------------ what can be switched
		private sealed class Target
		{
			public string Label, Guid, ShowSection, ShowKey, CollapseSection, CollapseKey, Field;
			// the plugin's own on / off switch (General.Active / General.Enabled): 'Turn the plugin off completely'. A plugin without one is switched as a
			// Unity component instead (its Update / OnGUI stop), and ActiveGuid points at another plugin that owns the switch (Thigh Compressor -> its UI skin)
			public string ActiveGuid, ActiveSection = "General", ActiveKey = "Active";
			public ConfigEntry<bool> Show, Collapse, ActiveEntry;
			public bool FakeActive = true;
			public BaseUnityPlugin Owner;
			public FieldInfo VisibleField;
			public float NextResolve, FoundAt = -1f;
			public bool RestoredV, RestoredA, RestoredC;
			public bool Fake, FakeVisible, FakeCollapsed;

			public bool Found { get { return Fake || Show != null || VisibleField != null; } }
			public bool CanCollapse { get { return Fake || Collapse != null; } }
			public bool CanActive { get { return Fake || ActiveEntry != null || Owner != null; } }
			public bool IsActive
			{
				get
				{
					if (Fake) return FakeActive;
					if (ActiveEntry != null) return ActiveEntry.Value;
					return Owner != null && Owner.enabled;
				}
			}
			public bool Visible
			{
				get
				{
					if (Fake) return FakeVisible;
					if (Show != null) return Show.Value;
					if (VisibleField != null && Owner != null) { try { object o = VisibleField.GetValue(Owner); return o is bool && (bool)o; } catch { } }
					return false;
				}
			}
			public bool Collapsed { get { return Fake ? FakeCollapsed : (Collapse != null && Collapse.Value); } }
		}

		private static Target T(string label, string guid, string section, string key, string cSection, string cKey)
		{
			Target t = new Target();
			t.Label = label; t.Guid = guid; t.ShowSection = section; t.ShowKey = key; t.CollapseSection = cSection; t.CollapseKey = cKey;
			return t;
		}

		private readonly List<Target> _targets = new List<Target>();

		private static Target Native(Target t, string key) { t.ActiveKey = key; return t; }
		private static Target Native(Target t, string guid, string section, string key) { t.ActiveGuid = guid; t.ActiveSection = section; t.ActiveKey = key; return t; }

		private void BuildTargets()
		{
			_targets.Clear();
			_targets.Add(T("Scene Performance", "com.zerot.sceneperformance.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("GiveMeFPS", "com.zerot.givemefps.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("SmartWardrobe", "bplus.smartwardrobe.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Anus Physics", "charlestone.anusphysicscontrol.standalone", "Window", "Visible", "Window", "Collapsed"));
			_targets.Add(Native(T("CounterThrust", "hasno.counterthrust.standalone", "GUI", "VisibleLowImpact", "GUI", "Collapsed"), "Enabled"));
			_targets.Add(Native(T("Penis Path Alignment", "helicalpink.penispalignment.standalone", "GUI", "Visible", "GUI", "Collapsed"), "Enabled"));
			_targets.Add(T("Move Controls", "ky1001.movecontrolstobody.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(Native(T("Thigh Compressor", "com.particlepinnacle.thighcompressorandvibrations", "Touch Filters", "ShowControlWindow", "Touch Filters", "ControlWindowCollapsed"), "zerot.particlepinnacle.uiskin", "General", "Active"));
			Target pc = T("Penetration Counter", "com.14mhz.penetrationcounter.bepinex", "Desktop GUI", "ShowOnStart", "Desktop GUI", "Collapsed");
			pc.Field = "guiVisible";   // its window is a private flag (F-key toggled); ShowOnStart only decides the state at startup
			_targets.Add(pc);
			_targets.Add(T("Procedural Slaps", "ridgerock.proceduralslaps.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Orifice Dynamics", "skynet.orificedynamics.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("FastMode", "zerot.vamfastmode", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("FluidBridge Helper", "zerot.fluidbridge.helper", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("XRay + Slap", "zerot.xrayslapstandalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Deeper Plugin", "com.zerot.deeperplugin.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Detached UI Panel", "zero.vam.detached-ui-panel", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Music and VFX", "com.zerot.musicvfxboxes", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("Browser Assist", "com.zerot.browserassist.standalone", "Window", "Show", "Window", "Collapsed"));
			_targets.Add(T("ColliderFit", "com.zerot.colliderfit.headless", "Window", "Show", "Window", "Collapsed"));   // headless mutoe.ColliderFit: General.Active is its on / off
			_targets.Add(Native(T("Orgasm Suite", "com.zerot.orgasmsuite", "Window", "Show", "Window", "Collapsed"), "com.zerot.orgasmsuite", "Suite", "Active"));
			_targets.Add(T("VPB Random Look", "com.zerot.vpbrandomlook", "Window", "Show", "Window", "Collapsed"));
			// more of your own: 'Label|plugin guid|show section|show key|collapsed section|collapsed key' separated by ;
			string extra = _extra == null ? "" : _extra.Value;
			string[] items = (extra ?? "").Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < items.Length; i++)
			{
				string[] f = items[i].Split('|');
				if (f.Length < 4) continue;
				_targets.Add(T(f[0].Trim(), f[1].Trim(), f[2].Trim(), f[3].Trim(), f.Length > 5 ? f[4].Trim() : f[2].Trim(), f.Length > 5 ? f[5].Trim() : "Collapsed"));
			}
			// screenshots: 'Label:visible:collapsed,...' with 1 / 0
			string fake = _previewRows == null ? "" : _previewRows.Value;
			if (!string.IsNullOrEmpty(fake))
			{
				_targets.Clear();
				string[] parts = fake.Split(',');
				for (int i = 0; i < parts.Length; i++)
				{
					string[] f = parts[i].Split(':');
					if (f.Length < 2 || f[0].Trim().Length == 0) continue;
					Target t = T(f[0].Trim(), "", "", "", "", "");
					t.Fake = true; t.FakeVisible = f[1].Trim() == "1"; t.FakeCollapsed = f.Length > 2 && f[2].Trim() == "1"; t.FakeActive = f.Length <= 3 || f[3].Trim() == "1";
					_targets.Add(t);
				}
			}
			ApplyOrder();
		}

		// the saved order of the list: labels the user placed keep that order; a row the saved list does not know (a new plugin) goes right after the row that preceded it by default
		private void ApplyOrder()
		{
			string saved = _order == null ? "" : _order.Value;
			if (string.IsNullOrEmpty(saved)) return;
			string[] labels = saved.Split('|');
			List<Target> result = new List<Target>();
			List<Target> defaults = new List<Target>(_targets);
			for (int i = 0; i < labels.Length; i++)
			{
				Target t = defaults.Find(x => x.Label == labels[i]);
				if (t != null && !result.Contains(t)) result.Add(t);
			}
			for (int i = 0; i < defaults.Count; i++)
			{
				if (result.Contains(defaults[i])) continue;
				int at = 0;
				for (int k = i - 1; k >= 0; k--) { int pos = result.IndexOf(defaults[k]); if (pos >= 0) { at = pos + 1; break; } }
				result.Insert(at, defaults[i]);
			}
			_targets.Clear();
			_targets.AddRange(result);
		}

		private void SaveOrder()
		{
			string[] labels = new string[_targets.Count];
			for (int i = 0; i < labels.Length; i++) labels[i] = _targets[i].Label;
			_order.Value = string.Join("|", labels);
			Config.Save();
		}

		// find the other plugin and its config entries (it may load after this one, so unfound rows are retried)
		private void Resolve(Target t)
		{
			if (t.Fake || t.Found && (t.Collapse != null || t.CollapseKey.Length == 0) && t.ActiveEntry != null) return;
			float now = Time.realtimeSinceStartup;
			if (now < t.NextResolve) return;
			t.NextResolve = now + 3f;
			try
			{
				PluginInfo info;
				if (!Chainloader.PluginInfos.TryGetValue(t.Guid, out info) || info == null || info.Instance == null) return;
				t.Owner = info.Instance;
				ConfigFile cfg = t.Owner.Config;
				ConfigEntry<bool> e;
				if (t.Show == null && t.VisibleField == null)
				{
					if (!string.IsNullOrEmpty(t.Field)) t.VisibleField = t.Owner.GetType().GetField(t.Field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
					if (t.VisibleField == null && cfg.TryGetEntry<bool>(t.ShowSection, t.ShowKey, out e)) t.Show = e;
				}
				if (t.Collapse == null && t.CollapseKey.Length > 0 && cfg.TryGetEntry<bool>(t.CollapseSection, t.CollapseKey, out e)) t.Collapse = e;
				if (t.ActiveEntry == null)
				{
					BaseUnityPlugin owner = t.Owner;
					PluginInfo ainfo;
					if (!string.IsNullOrEmpty(t.ActiveGuid) && Chainloader.PluginInfos.TryGetValue(t.ActiveGuid, out ainfo) && ainfo != null && ainfo.Instance != null) owner = ainfo.Instance;
					else if (!string.IsNullOrEmpty(t.ActiveGuid) && t.ActiveGuid != t.Guid) owner = null;
					if (owner != null && owner.Config.TryGetEntry<bool>(t.ActiveSection, t.ActiveKey, out e)) t.ActiveEntry = e;
				}
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: " + t.Label + ": " + ex.Message); }
		}

		// ------------------------------------------------------------------ remembered button states (State.Memory: 'label=V,A,C;...' with 1 / 0 / -)
		private readonly Dictionary<string, string> _mem = new Dictionary<string, string>();
		private bool _noRemember;

		private void LoadMemory()
		{
			string[] items = (_memory.Value ?? "").Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < items.Length; i++)
			{
				int eq = items[i].LastIndexOf('=');
				if (eq > 0 && items[i].Length - eq - 1 == 5) _mem[items[i].Substring(0, eq)] = items[i].Substring(eq + 1);
			}
		}

		private void Remember(Target t, int slot, bool v)
		{
			if (_noRemember || t.Fake || _memory == null) return;
			string cur; if (!_mem.TryGetValue(t.Label, out cur)) cur = "-,-,-";
			string[] p = cur.Split(',');
			p[slot] = v ? "1" : "0";
			_mem[t.Label] = string.Join(",", p);
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			foreach (KeyValuePair<string, string> kv in _mem) { if (sb.Length > 0) sb.Append(';'); sb.Append(kv.Key).Append('=').Append(kv.Value); }
			_memory.Value = sb.ToString();
			Config.Save();
		}

		// puts a row back the way you left it once its plugin is up (each part when its handle exists; Hide all keeps the visibility parts off)
		private void Restore(Target t)
		{
			if (t.Fake || (t.RestoredV && t.RestoredA && t.RestoredC)) return;
			string cur; if (!_mem.TryGetValue(t.Label, out cur)) { t.RestoredV = t.RestoredA = t.RestoredC = true; return; }
			if (t.Found && t.FoundAt < 0f) t.FoundAt = Time.realtimeSinceStartup;
			if (t.FoundAt < 0f || Time.realtimeSinceStartup < t.FoundAt + 1.5f) return;   // let the plugin finish its own start-up first
			string[] p = cur.Split(',');
			bool was = _noRemember; _noRemember = true;
			try
			{
				if (!t.RestoredV) { t.RestoredV = true; if (!_hidden && p[0] != "-" && t.Visible != (p[0] == "1")) SetVisible(t, p[0] == "1"); }
				if (!t.RestoredA && (t.ActiveEntry != null || t.Owner != null)) { t.RestoredA = true; if (p[1] != "-" && t.IsActive != (p[1] == "1")) SetActive(t, p[1] == "1"); }
				if (!t.RestoredC && t.Collapse != null) { t.RestoredC = true; if (p[2] != "-" && t.Collapsed != (p[2] == "1")) SetCollapsed(t, p[2] == "1"); }
				if (!t.RestoredC && t.CollapseKey.Length == 0) t.RestoredC = true;
			}
			finally { _noRemember = was; }
		}

		private void SetVisible(Target t, bool v)
		{
			Remember(t, 0, v);
			try
			{
				if (t.Fake) { t.FakeVisible = v; return; }
				if (t.VisibleField != null && t.Owner != null)
				{
					t.VisibleField.SetValue(t.Owner, v);
					ConfigEntry<bool> keep;
					if (t.Owner.Config.TryGetEntry<bool>(t.ShowSection, t.ShowKey, out keep)) keep.Value = v;   // remembered for the next start
				}
				else if (t.Show != null) t.Show.Value = v;
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: could not switch " + t.Label + ": " + ex.Message); }
		}

		private void SetActive(Target t, bool v)
		{
			Remember(t, 1, v);
			try
			{
				if (t.Fake) { t.FakeActive = v; return; }
				if (t.ActiveEntry != null) t.ActiveEntry.Value = v;
				else if (t.Owner != null) t.Owner.enabled = v;
				Logger.LogInfo("HUD Dock: " + t.Label + " switched " + (v ? "on" : "off") + (t.ActiveEntry != null ? " (its own " + t.ActiveEntry.Definition.Section + "." + t.ActiveEntry.Definition.Key + ")" : " (plugin component)") + ", now reads " + (t.IsActive ? "on" : "off"));
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: could not switch " + t.Label + " on / off: " + ex.Message); }
		}

		private void SetCollapsed(Target t, bool v)
		{
			Remember(t, 2, v);
			try { if (t.Fake) t.FakeCollapsed = v; else if (t.Collapse != null) t.Collapse.Value = v; }
			catch (Exception ex) { Logger.LogWarning("HUD Dock: could not collapse " + t.Label + ": " + ex.Message); }
		}

		// ------------------------------------------------------------------ hide all / bring back
		private string _saved = "";   // 'guid=1;guid=0' of what was showing when "Hide all" was pressed
		private bool _hidden;

		private void HideAll()
		{
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			for (int i = 0; i < _targets.Count; i++)
			{
				Target t = _targets[i];
				if (!t.Found) continue;
				if (sb.Length > 0) sb.Append(';');
				sb.Append(t.Label).Append('=').Append(t.Visible ? '1' : '0');
				_noRemember = true; SetVisible(t, false); _noRemember = false;
			}
			_saved = sb.ToString();
			_hidden = true;
			_state.Value = _saved; _hiddenCfg.Value = true;
		}

		private void ShowAgain()
		{
			HashSet<string> was = new HashSet<string>();
			string[] items = (_saved ?? "").Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < items.Length; i++) if (items[i].EndsWith("=1")) was.Add(items[i].Substring(0, items[i].Length - 2));
			for (int i = 0; i < _targets.Count; i++) if (_targets[i].Found && was.Contains(_targets[i].Label)) SetVisible(_targets[i], true);
			_hidden = false; _hiddenCfg.Value = false;
		}

		private void AllOn()
		{
			for (int i = 0; i < _targets.Count; i++) if (_targets[i].Found) SetVisible(_targets[i], true);
			_hidden = false; _hiddenCfg.Value = false;
		}

		// ------------------------------------------------------------------ config + window state
		private ConfigEntry<bool> _showWindow, _collapsed, _dpiAware, _hiddenCfg;
		private ConfigEntry<string> _memory, _order;
		private ConfigEntry<float> _scale, _winX, _winY, _winW, _winH;
		private ConfigEntry<string> _extra, _previewRows, _state, _sceneAtoms, _previewAtoms;
		private ConfigEntry<KeyCode> _hotkey;
		private ConfigEntry<int> _tab;
		private ConfigEntry<bool> _sortCost, _sortCalls;
		private ConfigEntry<float> _capU, _capL, _vpbDelay;
		private ConfigEntry<bool> _closeVpb;
		private ConfigEntry<string> _noCap;
		private ConfigEntry<string> _pluginsOff;

		private ConfigEntry<bool> _lockScene;
		private Rect _win = new Rect(20f, 60f, 290f, 660f);
		private bool _dragging, _resizing;
		private Vector2 _dragStartMouse, _dragStartPos, _resizeStartMouse, _resizeStartSize;
		private const float MinW = 260f, MaxW = 480f, MinH = 180f, MaxH = 900f;
		private int _dragRow = -1;   // list row being dragged by its grip (-1 = none)
		private float _dragScrollAt;
		private int _first;          // first list row shown (the list scrolls by whole rows)
		private int _listRows;       // rows that fit, set while drawing

		private void Awake()
		{
			_showWindow = Config.Bind("Window", "Show", true, "Show the HUD Dock window.");
			_collapsed = Config.Bind("Window", "Collapsed", false, "Collapse the window to its title bar.");
			_scale = Config.Bind("Window", "Scale", 1.0f, "Extra scale multiplier applied on top of DPI (S- / S+).");
			_winX = Config.Bind("Window", "X", 20f, "Saved horizontal position.");
			_winY = Config.Bind("Window", "Y", 60f, "Saved vertical position.");
			_winW = Config.Bind("Window", "Width", 290f, "Saved width.");
			_winH = Config.Bind("Window", "Height", 660f, "Saved height.");
			_dpiAware = Config.Bind("Window", "DpiAware", true, "Scale with the monitor's DPI.");
			_hotkey = Config.Bind("Window", "Hotkey", KeyCode.F7, "Shows / hides this window (it has no other way back once closed).");
			_extra = Config.Bind("Window", "ExtraHuds", "", "More HUDs to list, ';' separated: 'Label|plugin guid|show section|show key|collapsed section|collapsed key' (the last two optional).");
			_sceneAtoms = Config.Bind("Window", "SceneAtoms", "HDRI;PostAnother", "Scene atoms that get an on / off button (Misc / CustomUnityAsset atoms such as the HDRI and a post-processing atom), ';' separated atom ids. Empty = no row.");
			_previewAtoms = Config.Bind("Window", "PreviewAtoms", "", "For screenshots: fake scene atoms 'HDRI:1,PostAnother:0' (1 = on, 0 = off, - = not in the scene). Empty = the real scene.");
			_previewRows = Config.Bind("Window", "PreviewRows", "", "For screenshots: fake rows 'Label:visible:collapsed,...' (1 / 0). Empty = the real plugins.");
			_tab = Config.Bind("Window", "Tab", 0, "0 = HUDS list, 1 = PLUGINS list (every loaded BepInEx plugin: on / off + how often its hooks run).");
			_sortCost = Config.Bind("Window", "PluginsSortByCost", false, "Plugins tab: sort by time spent instead of by name.");
			_lockScene = Config.Bind("Window", "LockSceneOverDock", true, "While the mouse is over the dock the scene does not move: the wheel scrolls the dock (no camera zoom), right / middle drag does not orbit or pan, and clicks do not reach the scene behind.");
			_sortCalls = Config.Bind("Window", "PluginsSortByCalls", true, "Plugins tab: sort by hook calls per second (highest polling first). Wins over PluginsSortByCost.");
			_capU = Config.Bind("Window", "PluginsUpdateHz", 120f, "Every plugin (also those with a HUDS row): its Update runs at most this many times per second (0 = no cap). A frame with a key / mouse press is never skipped; FixedUpdate and OnGUI are never capped.");
			_capL = Config.Bind("Window", "PluginsLateUpdateHz", 120f, "Every plugin (also those with a HUDS row): its LateUpdate runs at most this many times per second (0 = no cap).");
			_noCap = Config.Bind("Window", "PluginsNotCapped", "", "Plugin GUIDs (';' separated) the caps leave alone, for a plugin that moves by a fixed step per frame or reads input in Update and misbehaves when capped.");
			_closeVpb = Config.Bind("Window", "CloseVpbAfterSceneLoad", true, "Close the VPB gallery windows (VPB's Close All) once after each scene load - and only then.");
			_vpbDelay = Config.Bind("Window", "CloseVpbDelaySeconds", 3f, "Seconds after the scene load has finished before VPB is closed (VaM keeps restoring the scene for a moment).");
			_pluginsOff = Config.Bind("State", "PluginsOff", "", "GUIDs of plugins switched off in the Plugins tab, ';' separated; switched off again when they load.");
			_state = Config.Bind("State", "Saved", "", "What was showing when Hide all was pressed.");
			_hiddenCfg = Config.Bind("State", "Hidden", false, "Hide all is active.");
			_memory = Config.Bind("State", "Memory", "", "Remembered On / Off, shown and collapsed state of every row (label=shown,on,collapsed with 1 / 0 / -), put back when the plugin loads.");
			_order = Config.Bind("State", "Order", "", "The order of the list, set by dragging a row by its grip (labels separated by |). Saved on every drop.");
			SceneLock.Enabled = _lockScene.Value;
			try { SceneLock.Install(new HarmonyLib.Harmony("com.zerot.huddock.scenelock")); } catch { }
			LoadMemory();
			_saved = _state.Value ?? "";
			_hidden = _hiddenCfg.Value;
			_win = new Rect(_winX.Value, _winY.Value, Mathf.Clamp(_winW.Value, MinW, MaxW), Mathf.Clamp(_winH.Value, MinH, MaxH));
			BuildTargets();
		}

		private void Update()
		{
			if (_lockScene != null) SceneLock.Enabled = _lockScene.Value;
			CloseVpbAfterLoad();
			if (_hotkey != null && _hotkey.Value != KeyCode.None && Input.GetKeyDown(_hotkey.Value)) { _showWindow.Value = !_showWindow.Value; Config.Save(); }
			if (Time.frameCount % 30 == 0) for (int i = 0; i < _targets.Count; i++) { Resolve(_targets[i]); Restore(_targets[i]); }
			StepPlugins();
		}

		// ------------------------------------------------------------------ the Plugins tab: every loaded BepInEx plugin, on / off, and how often its hooks run
		private sealed class PRow
		{
			public string Name, Guid;
			public BaseUnityPlugin Inst;
			public ConfigEntry<bool> Entry;       // its own General.Active / General.Enabled when it has one
			public PluginMeter.Counter Ctr;
			public readonly List<Behaviour> Helpers = new List<Behaviour>();   // other components of the plugin's DLL that were running when it was switched off (put back on with it)
			public bool Applied, Self;
			public float Found;
			public int Want = -1;                 // the state the last click asked for (1 on / 0 off), checked again a moment later; -1 = nothing pending
			public float WantAt;
			public bool Retried, Stuck;           // Stuck: the plugin put itself back after the dock switched it (the row is marked)
			public bool On { get { return Inst != null && Inst.enabled && (Entry == null || Entry.Value); } }
		}

		private readonly List<PRow> _prows = new List<PRow>();
		private readonly PluginMeter _meter = new PluginMeter();
		private float _nextPRefresh, _nextSort;
		private int _firstP;
		private string _pHead = "", _pHeadKey = "";

		private HashSet<string> OffSet()
		{
			HashSet<string> s = new HashSet<string>();
			string[] a = (_pluginsOff == null ? "" : (_pluginsOff.Value ?? "")).Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < a.Length; i++) s.Add(a[i]);
			return s;
		}

		private void StepPlugins()
		{
			float now = Time.realtimeSinceStartup;
			PluginMeter.On = _showWindow.Value && !_collapsed.Value && _tab.Value == 1 && string.IsNullOrEmpty(_previewRows.Value);
			VerifyRows(now);
			PluginMeter.CapU = Mathf.Max(0f, _capU.Value); PluginMeter.CapL = Mathf.Max(0f, _capL.Value);
			if (PluginMeter.On || PluginMeter.CapU > 0f || PluginMeter.CapL > 0f) _meter.Step(now);
			if (now < _nextPRefresh) return;
			_nextPRefresh = now + (_tab.Value == 1 && _showWindow.Value ? 2f : 4f);
			try
			{
				HashSet<string> off = null;
				// a plugin that already has a row on the HUDS tab is managed there, not listed twice
				HashSet<string> inHuds = new HashSet<string>();
				for (int i = 0; i < _targets.Count; i++) { if (!string.IsNullOrEmpty(_targets[i].Guid)) inHuds.Add(_targets[i].Guid); }
				_prows.RemoveAll(r => inHuds.Contains(r.Guid));
				foreach (KeyValuePair<string, PluginInfo> kv in Chainloader.PluginInfos)
				{
					PluginInfo info = kv.Value;
					if (info == null || info.Instance == null) continue;
					// the caps cover every plugin, also the ones that have a HUDS row and so are not listed here (never the dock itself)
					if (inHuds.Contains(kv.Key))
					{
						PluginMeter.Counter hc = _meter.Of(info.Instance.GetType().Assembly);
						if (hc != null) hc.Capped = info.Instance != this && !NotCapped().Contains(kv.Key);
						continue;
					}
					PRow row = _prows.Find(r => r.Guid == kv.Key);
					if (row == null)
					{
						row = new PRow(); row.Guid = kv.Key; row.Name = info.Metadata != null ? info.Metadata.Name : info.Instance.GetType().Name; row.Inst = info.Instance; row.Found = now; row.Self = info.Instance == this;
						ConfigEntry<bool> e;
						if (info.Instance.Config.TryGetEntry<bool>("General", "Active", out e) || info.Instance.Config.TryGetEntry<bool>("General", "Enabled", out e)) row.Entry = e;
						_prows.Add(row);
					}
					if (row.Ctr == null) row.Ctr = _meter.Of(info.Instance.GetType().Assembly);
					if (row.Ctr != null) row.Ctr.Capped = !row.Self && !NotCapped().Contains(row.Guid);
					// switched off in an earlier session: off again once it has had a moment to start up
					if (!row.Applied && !row.Self && now - row.Found > 1.5f)
					{
						row.Applied = true;
						if (off == null) off = OffSet();
						if (off.Contains(row.Guid) && row.On) ApplyPluginOn(row, false, false);
					}
				}
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: plugin list: " + ex.Message); }
			SortPlugins();
		}

		private HashSet<string> _noCapSet; private string _noCapFor;
		private HashSet<string> NotCapped()
		{
			string v = _noCap.Value ?? "";
			if (_noCapSet == null || v != _noCapFor) { _noCapFor = v; _noCapSet = new HashSet<string>(v.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries)); }
			return _noCapSet;
		}

		private void SortPlugins()
		{
			if (_sortCalls.Value) _prows.Sort((a, b) => { float ca = a.Ctr == null ? -1f : a.Ctr.Rate[0] + a.Ctr.Rate[1] + a.Ctr.Rate[2] + a.Ctr.Rate[3], cb = b.Ctr == null ? -1f : b.Ctr.Rate[0] + b.Ctr.Rate[1] + b.Ctr.Rate[2] + b.Ctr.Rate[3]; int c = cb.CompareTo(ca); if (c != 0) return c; float ma = a.Ctr == null ? -1f : a.Ctr.Ms, mb = b.Ctr == null ? -1f : b.Ctr.Ms; c = mb.CompareTo(ma); return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
			else if (_sortCost.Value) _prows.Sort((a, b) => { float ma = a.Ctr == null ? -1f : a.Ctr.Ms, mb = b.Ctr == null ? -1f : b.Ctr.Ms; int c = mb.CompareTo(ma); return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
			else _prows.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
		}

		// 'off' = its own switch when it has one + the Unity component (its Update / FixedUpdate / LateUpdate / OnGUI stop). Coroutines it started and Harmony patches it installed keep running.
		private void ApplyPluginOn(PRow r, bool on, bool remember)
		{
			try
			{
				if (r.Self && !on) return;
				if (r.Entry != null) r.Entry.Value = on;
				r.Inst.enabled = on;
				int helpers = SetHelpers(r, on);
				r.Want = on ? 1 : 0; r.WantAt = Time.realtimeSinceStartup + 0.7f; if (remember) { r.Retried = false; r.Stuck = false; }
				if (remember)
				{
					HashSet<string> off = OffSet();
					if (on) off.Remove(r.Guid); else off.Add(r.Guid);
					string[] a = new string[off.Count]; off.CopyTo(a);
					_pluginsOff.Value = string.Join(";", a);
					Config.Save();
				}
				Logger.LogInfo("HUD Dock: plugin " + r.Name + " switched " + (on ? "on" : "off") + (r.Entry != null ? " (its " + r.Entry.Definition.Section + "." + r.Entry.Definition.Key + " + component" : " (component") + (helpers > 0 ? " + " + helpers + " helper component(s)" : "") + "), now reads " + (r.On ? "on" : "off"));
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: could not switch " + r.Name + ": " + ex.Message); }
		}

		// a switch must show what is really happening: a moment after a click the row's real state is read back; a plugin that put itself back
		// is switched once more, and when it still does not stay the row is marked with a '!' (and the log says so)
		private void VerifyRows(float now)
		{
			for (int i = 0; i < _prows.Count; i++)
			{
				PRow r = _prows[i];
				if (r.Want < 0 || now < r.WantAt) continue;
				bool want = r.Want == 1;
				if (r.On == want) { r.Want = -1; r.Stuck = false; continue; }
				if (!r.Retried) { r.Retried = true; ApplyPluginOn(r, want, false); continue; }
				r.Want = -1; r.Stuck = true;
				Logger.LogWarning("HUD Dock: " + r.Name + " did not stay " + (want ? "on" : "off") + " (the plugin put itself back); marked with ! in the list");
			}
		}

		// every other component from the plugin's own DLL (helper behaviours it added to this or other objects) goes off with it and comes back with it
		private int SetHelpers(PRow r, bool on)
		{
			int n = 0;
			if (!on)
			{
				r.Helpers.Clear();
				System.Reflection.Assembly asm = r.Inst.GetType().Assembly;
				MonoBehaviour[] all = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>();
				for (int i = 0; i < all.Length; i++)
				{
					MonoBehaviour m = all[i];
					if (m == null || m == r.Inst || m == this || !m.enabled || m.GetType().Assembly != asm || m is BaseUnityPlugin) continue;
					try { m.enabled = false; r.Helpers.Add(m); n++; } catch { }
				}
				return n;
			}
			for (int i = 0; i < r.Helpers.Count; i++)
			{
				Behaviour b = r.Helpers[i];
				if (b == null) continue;
				try { b.enabled = true; n++; } catch { }
			}
			r.Helpers.Clear();
			return n;
		}

		private void DrawPlugins(Rect panel, float x, float y, float w, float s, float gap, int small)
		{
			int on = 0;
			for (int i = 0; i < _prows.Count; i++) if (_prows[i].On) on++;
			string key = on + "/" + _prows.Count;
			if (key != _pHeadKey) { _pHeadKey = key; _pHead = "PLUGINS   " + N(on) + " / " + N(_prows.Count); }
			float mb = 30f * s;
			Fx.Section(new Rect(x, y, w - 3f * mb - 2f * gap - 4f * s, 16f * s), _pHead, s);
			if (Fx.Mini(new Rect(x + w - 3f * mb - 2f * gap, y, mb, 16f * s), "A-Z", s)) { _sortCost.Value = false; _sortCalls.Value = false; SortPlugins(); Config.Save(); }
			if (Fx.Mini(new Rect(x + w - 2f * mb - gap, y, mb, 16f * s), "ms", s)) { _sortCost.Value = true; _sortCalls.Value = false; SortPlugins(); Config.Save(); }
			if (Fx.Mini(new Rect(x + w - mb, y, mb, 16f * s), "Hz", s)) { _sortCalls.Value = true; SortPlugins(); Config.Save(); }
			y += 20f * s;

			float cw = 27f * s, cwm = 34f * s, rh = 20f * s, footer = Mathf.Max(38f * s, 38f);
			float cols = 4f * cw + cwm;
			float listBottom = panel.yMax - footer - 8f * s;
			int rowsFit = Mathf.Max(1, Mathf.FloorToInt((listBottom - (y + rh)) / rh));
			int n = _prows.Count;
			int maxFirst = Mathf.Max(0, n - rowsFit);
			_firstP = Mathf.Clamp(_firstP, 0, maxFirst);
			float barW = n > rowsFit ? 6f * s : 0f;
			float nameW = w - barW - cols;
			// column heads
			string[] heads = new string[] { "U", "F", "L", "G", "ms" };
			for (int k = 0; k < 5; k++) Fx.Text(new Rect(x + nameW + (k < 4 ? k * cw : 4f * cw), y, k < 4 ? cw : cwm, rh), heads[k], small, TextAnchor.MiddleRight, Fx.Dim, false);
			Fx.Text(new Rect(x + 4f * s, y, nameW, rh), _meter.Patched == 0 && PluginMeter.On ? "starting the meter..." : "PLUGIN", small, TextAnchor.MiddleLeft, Fx.Dim, false);
			y += rh;
			Rect listRect = new Rect(x, y, w, rowsFit * rh);
			Event ev = Event.current;
			if (ev != null && ev.type == EventType.ScrollWheel && listRect.Contains(ev.mousePosition) && maxFirst > 0)
			{
				_firstP = Mathf.Clamp(_firstP + (ev.delta.y > 0f ? 2 : -2), 0, maxFirst);
				ev.Use();
			}
			int chars = Mathf.Max(6, Mathf.FloorToInt((nameW - 30f * s) / (5.4f * s)));
			for (int r = 0; r < rowsFit && _firstP + r < n; r++)
			{
				PRow row = _prows[_firstP + r];
				float ry = y + r * rh;
				bool isOn = row.On;
				if (row.Self) Fx.Text(new Rect(x + 4f * s, ry, nameW, rh), Fit(row.Name, chars) + " (this)", small, TextAnchor.MiddleLeft, Fx.Dim, false);
				else if (Fx.Toggle(new Rect(x, ry, nameW, rh), Fit(row.Name, chars) + (row.Stuck ? " !" : ""), isOn, row.Stuck ? Fx.Amber : Fx.Lite, s, false)) ApplyPluginOn(row, !isOn, true);
				PluginMeter.Counter c = row.Ctr;
				for (int k = 0; k < 5; k++)
				{
					string txt = c == null ? "-" : c.Txt[k];
					Color col = !isOn ? Fx.Faint : (k == 4 && c != null && c.Ms >= 10f ? Fx.Amber : Fx.Ink);
					Fx.Text(new Rect(x + nameW + (k < 4 ? k * cw : 4f * cw), ry, k < 4 ? cw : cwm, rh), txt, small, TextAnchor.MiddleRight, col, false);
				}
			}
			if (barW > 0f)
			{
				float track = listRect.height;
				Fx.Fill(new Rect(listRect.xMax - barW + 2f * s, listRect.y, 2f * s, track), Fx.Faint);
				float th = Mathf.Max(14f * s, track * rowsFit / n);
				float ty2 = listRect.y + (track - th) * (maxFirst == 0 ? 0f : (float)_firstP / maxFirst);
				Fx.Fill(new Rect(listRect.xMax - barW + 1f * s, ty2, 4f * s, th), Fx.Dim);
			}
			float fy = panel.yMax - footer - 2f * s, fl = Mathf.Max(12f * s, 12f);
			Fx.Text(new Rect(x, fy, w, fl), "U F L G: Update/Fixed/Late/GUI per s", small, TextAnchor.MiddleLeft, Fx.Dim, false);
			Fx.Text(new Rect(x, fy + fl, w, fl), "ms: time spent per second", small, TextAnchor.MiddleLeft, Fx.Dim, false);
			Fx.Text(new Rect(x, fy + 2f * fl, w, fl), "Off stops hooks, not coroutines", small, TextAnchor.MiddleLeft, Fx.Dim, false);
		}

		// ------------------------------------------------------------------ DPI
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

		private void SetScale(float v)
		{
			_scale.Value = Mathf.Clamp((float)Math.Round(v, 1), 0.5f, 2.5f);
			Config.Save();
		}

		// ------------------------------------------------------------------ window
		private ZeroT.UiKit.RlImguiExternal _ext;
		private readonly ZeroT.UiKit.RlChrome.WindowHome _home = new ZeroT.UiKit.RlChrome.WindowHome();

		// Close All / Create Gallery (VPB, greyed while VPB is not loaded) and the scene-atom buttons (HDRI, PostAnother ...: greyed while the atom is not in the scene).
		// Used by the full window and by the collapsed bar, so both always have the same buttons.
		private void DrawQuickButtons(float x, ref float y, float w, float s, float lh, float gap)
		{
			float half = (w - gap) / 2f;
			bool vpbUp = VpbUp();
			bool wasEnabled = GUI.enabled;
			GUI.enabled = wasEnabled && vpbUp;
			if (Fx.Button(new Rect(x, y, half, lh), "Close All", Fx.Lite, false, s, false)) VpbCall("VPB.Gallery", "CloseAll", "Close All");
			if (Fx.Button(new Rect(x + half + gap, y, half, lh), "Create Gallery", Fx.Lite, false, s, false)) VpbCall("VPB.VamHookPlugin", "OpenCreateGallery", "Create Gallery");
			GUI.enabled = wasEnabled;
			y += lh + gap;
			RefreshAtomButtons();
			for (int ai = 0; ai < _atomButtons.Count; ai += 2)
			{
				bool pair = ai + 1 < _atomButtons.Count;
				for (int k = 0; k < (pair ? 2 : 1); k++)
				{
					AtomButton ab = _atomButtons[ai + k];
					GUI.enabled = wasEnabled && ab.Found;
					string cap = Fit(ab.Uid, 14) + (ab.Found ? (ab.On ? "  on" : "  off") : "  -");
					Rect ar = pair ? new Rect(x + k * (half + gap), y, half, lh) : new Rect(x, y, w, lh);
					if (Fx.Button(ar, cap, Fx.Lite, ab.Found && ab.On, s, false)) ToggleAtom(ab);
				}
				GUI.enabled = wasEnabled;
				y += lh + gap;
			}
		}

		// the collapsed bar: title, the shown count, then the quick buttons (22 + 4 per line, unscaled)
		private float CollapsedHeight()
		{
			RefreshAtomButtons();
			int rows = 1 + (_atomButtons.Count + 1) / 2;
			return 58f + rows * 26f + 6f;
		}


		private void DrawExternal(float w, float h)
		{
			Rect panel = new Rect(0f, 0f, w, h);
			float es = Mathf.Clamp(_scale.Value, 0.3f, 2.5f);
			Fx.Window(panel, es, false);
			DrawWindow(panel, es, false);
		}

		private void OnGUI()
		{
			if (_showWindow == null || !_showWindow.Value) { SceneLock.Clear(); return; }
			// explicit rectangles only (no IMGUI layout): the Layout pass and key / move events have nothing to draw or answer
			EventType et = Event.current.type;
			if (et != EventType.Repaint && et != EventType.MouseDown && et != EventType.MouseUp && et != EventType.MouseDrag && et != EventType.ScrollWheel) return;
			if (_ext == null) _ext = new ZeroT.UiKit.RlImguiExternal(this, "Window", "HUD Dock");
			if (_ext.Run(DrawExternal)) { SceneLock.Clear(); return; }
			float scale = DpiScale() * Mathf.Clamp(_scale.Value, 0.3f, 2.5f);
			bool collapsed = _collapsed.Value;
			float w = _win.width * scale;
			float h = (collapsed ? CollapsedHeight() : _win.height) * scale;
			_home.Begin(ref _win);
			_win.x = Mathf.Clamp(_win.x, -(w - 60f), Mathf.Max(0f, Screen.width - 60f));
			_win.y = Mathf.Clamp(_win.y, 0f, Mathf.Max(0f, Screen.height - 24f));
			_home.End(ref _win);
			Rect panel = new Rect(_win.x, _win.y, w, h);
			SceneLock.Publish(panel);
			Fx.Window(panel, scale, collapsed);
			DrawWindow(panel, scale, collapsed);
		}

		private static readonly string[] CountText = BuildCounts();
		private static string[] BuildCounts() { string[] a = new string[64]; for (int i = 0; i < a.Length; i++) a[i] = i.ToString(); return a; }
		private static string N(int n) { return n >= 0 && n < CountText.Length ? CountText[n] : n.ToString(); }

		private string _hotkeyText;
		private KeyCode _hotkeyFor;
		private string _countCaption = "", _countKey = "";
		private string Caption(int shown, int found)
		{
			string key = shown + "/" + found;
			if (key != _countKey) { _countKey = key; _countCaption = "HUDS   " + N(shown) + " / " + N(found); }
			return _countCaption;
		}

		// ------------------------------------------------------------------ scene atoms (HDRI, PostAnother ...): an on / off button each
		private sealed class AtomButton { public string Uid; public Atom Atom; public bool Found, On; }
		private readonly List<AtomButton> _atomButtons = new List<AtomButton>();
		private string _atomButtonsFor;
		private float _nextAtomProbe;

		// refreshed twice a second: which of the listed atoms are in the scene right now and whether each is on
		private void RefreshAtomButtons()
		{
			string spec = _sceneAtoms == null ? "" : (_sceneAtoms.Value ?? "");
			string fake = _previewAtoms == null ? "" : (_previewAtoms.Value ?? "");
			if (spec != _atomButtonsFor)
			{
				_atomButtonsFor = spec;
				_atomButtons.Clear();
				string[] ids = spec.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
				for (int i = 0; i < ids.Length; i++) { string id = ids[i].Trim(); if (id.Length > 0) { AtomButton b = new AtomButton(); b.Uid = id; _atomButtons.Add(b); } }
				_nextAtomProbe = 0f;
			}
			float now = Time.realtimeSinceStartup;
			if (now < _nextAtomProbe) return;
			_nextAtomProbe = now + 0.5f;
			if (fake.Length > 0)
			{
				string[] parts = fake.Split(',');
				for (int i = 0; i < _atomButtons.Count; i++)
				{
					AtomButton b = _atomButtons[i];
					b.Found = false; b.On = false;
					for (int k = 0; k < parts.Length; k++)
					{
						string[] f = parts[k].Split(':');
						if (f.Length >= 2 && f[0].Trim() == b.Uid) { b.Found = f[1].Trim() != "-"; b.On = f[1].Trim() == "1"; }
					}
				}
				return;
			}
			SuperController sc = SuperController.singleton;
			for (int i = 0; i < _atomButtons.Count; i++)
			{
				AtomButton b = _atomButtons[i];
				try
				{
					if (b.Atom == null || !b.Atom) b.Atom = sc == null ? null : sc.GetAtomByUid(b.Uid);   // a removed / reloaded atom is looked up again
					b.Found = b.Atom != null && b.Atom;
					b.On = b.Found && b.Atom.on;
				}
				catch { b.Atom = null; b.Found = false; b.On = false; }
			}
		}

		private void ToggleAtom(AtomButton b)
		{
			try
			{
				if (_previewAtoms != null && !string.IsNullOrEmpty(_previewAtoms.Value)) return;
				if (b.Atom == null || !b.Atom) return;
				bool to = !b.Atom.on;
				b.Atom.SetOn(to);
				b.On = b.Atom.on;
				Logger.LogInfo("HUD Dock: atom " + b.Uid + " switched " + (to ? "on" : "off") + ", now reads " + (b.On ? "on" : "off"));
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: could not switch atom " + b.Uid + ": " + ex.Message); }
		}

		private void DrawWindow(Rect panel, float s, bool collapsed)
		{
			float pad = 14f * s, lh = 22f * s, gap = 4f * s;
			int ts = Mathf.Max(9, Mathf.RoundToInt(13f * s));
			int small = Mathf.Max(8, Mathf.RoundToInt(10f * s));
			Fx.Text(new Rect(panel.x + pad, panel.y + 6f * s, panel.width - 150f * s, 22f * s), Fx.Spaced("HUD Dock"), ts, TextAnchor.MiddleLeft, Fx.Ink, true);
			float bw = 24f * s, bh = 18f * s, by = panel.y + 8f * s;
			float bx = panel.xMax - pad - (4f * bw + 3f * gap);
			if (Fx.Mini(new Rect(bx, by, bw, bh), "S-", s)) SetScale(_scale.Value - 0.1f);
			if (Fx.Mini(new Rect(bx + (bw + gap), by, bw, bh), "S+", s)) SetScale(_scale.Value + 0.1f);
			if (Fx.Mini(new Rect(bx + 2f * (bw + gap), by, bw, bh), collapsed ? "+" : "-", s)) { _collapsed.Value = !collapsed; Config.Save(); }
			if (Fx.Mini(new Rect(bx + 3f * (bw + gap), by, bw, bh), "x", s)) { _showWindow.Value = false; Config.Save(); }
			HandleDragResize(panel, s, collapsed);

			int found = 0, shown = 0;
			for (int i = 0; i < _targets.Count; i++) { if (_targets[i].Found) { found++; if (_targets[i].Visible) shown++; } }

			if (collapsed)
			{
				Fx.Text(new Rect(panel.x + pad, panel.y + 34f * s, panel.width - 2f * pad, 20f * s), Fx.Spaced(_hidden ? "All hidden" : N(shown) + " of " + N(found) + " shown"), small, TextAnchor.MiddleLeft, _hidden ? Fx.Amber : Fx.Dim, false);
				float qy = panel.y + 58f * s;
				DrawQuickButtons(panel.x + pad, ref qy, panel.width - 2f * pad, s, lh, gap);
				return;
			}

			float ty = panel.y + 34f * s;
			Fx.TitleRule(panel.x + pad, ty, panel.width - 2f * pad, s);
			float x = panel.x + pad, w = panel.width - 2f * pad, y = panel.y + 44f * s;

			// ---- tabs: the HUD switches, or every loaded plugin
			float tabHalf = (w - gap) / 2f;
			if (Fx.Button(new Rect(x, y, tabHalf, lh), "HUDS", Fx.Lite, _tab.Value == 0, s, false)) { _tab.Value = 0; Config.Save(); }
			if (Fx.Button(new Rect(x + tabHalf + gap, y, tabHalf, lh), "PLUGINS", Fx.Lite, _tab.Value == 1, s, false)) { _tab.Value = 1; Config.Save(); }
			y += lh + gap + 2f * s;
			if (_tab.Value == 1) { DrawPlugins(panel, x, y, w, s, gap, small); return; }

			// ---- hide all / bring back + all on
			float half = (w - gap) / 2f;
			if (Fx.Button(new Rect(x, y, half, lh), _hidden ? "Show again" : "Hide all", Fx.Amber, _hidden, s)) { if (_hidden) ShowAgain(); else HideAll(); }
			if (Fx.Button(new Rect(x + half + gap, y, half, lh), "All on", Fx.Lite, false, s)) AllOn();
			y += lh + gap;

			// ---- the quick buttons: VPB's Close All / Create Gallery + one on / off per scene atom (the collapsed bar has the same four)
			DrawQuickButtons(x, ref y, w, s, lh, gap);
			y += 6f * s;

			Fx.Section(new Rect(x, y, w, 16f * s), Caption(shown, found), s);
			y += 22f * s;

			// ---- the list: one row per HUD, switch + collapse; scrolls by whole rows
			float rh = 24f * s;
			float footer = 26f * s;
			float listBottom = panel.yMax - footer - 8f * s;
			_listRows = Mathf.Max(1, Mathf.FloorToInt((listBottom - y) / rh));
			int n = _targets.Count;
			int maxFirst = Mathf.Max(0, n - _listRows);
			_first = Mathf.Clamp(_first, 0, maxFirst);
			Rect listRect = new Rect(x, y, w, _listRows * rh);
			Event ev = Event.current;
			if (ev != null && ev.type == EventType.ScrollWheel && listRect.Contains(ev.mousePosition) && maxFirst > 0)
			{
				_first = Mathf.Clamp(_first + (ev.delta.y > 0f ? 1 : -1), 0, maxFirst);
				ev.Use();
			}
			float barW = n > _listRows ? 6f * s : 0f;
			float cw = 24f * s;
			for (int r = 0; r < _listRows && _first + r < n; r++)
			{
				Target t = _targets[_first + r];
				float ry = y + r * rh;
				bool vis = t.Visible;
				// the grip: press and drag it to move the row, it is saved where it is dropped
				float gw = 12f * s;
				Rect gripRect = new Rect(x, ry, gw, rh);
				bool dragged = _dragRow == _first + r;
				for (int gl = -1; gl <= 1; gl++) Fx.Fill(new Rect(x + 2f * s, ry + rh * 0.5f + gl * 4f * s - 0.5f * s, 7f * s, 1.5f * s), dragged ? Fx.Lite : (gripRect.Contains(ev.mousePosition) ? Fx.Dim : Fx.Faint));
				if (ev.type == EventType.MouseDown && ev.button == 0 && gripRect.Contains(ev.mousePosition)) { _dragRow = _first + r; ev.Use(); }
				float lx = x + gw, lw = w - gw;
				if (!t.Found)
				{
					Fx.Text(new Rect(lx + 6f * s, ry, w - gw - 6f * s - barW - 44f * s, rh), t.Label.ToUpperInvariant(), small, TextAnchor.MiddleLeft, Fx.Faint, false);
					Fx.Text(new Rect(x + w - barW - 44f * s, ry, 42f * s, rh), "N/A", small, TextAnchor.MiddleRight, Fx.Faint, false);
					continue;
				}
				float aw = t.CanActive ? 34f * s : 0f;
				float tw = lw - barW - (t.CanCollapse ? cw + gap : 0f) - (aw > 0f ? aw + gap : 0f);
				if (Fx.Toggle(new Rect(lx, ry, tw, rh), t.Label, vis, Fx.Lite, s, false)) { SetVisible(t, !vis); if (!vis) { _hidden = false; _hiddenCfg.Value = false; } }
				float cx = lx + tw + gap;
				if (aw > 0f)
				{
					// the plugin's own on / off ("Active" / "Enabled"): lit = running
					bool on = t.IsActive;
					if (Fx.Button(new Rect(cx, ry + 2f * s, aw, rh - 4f * s), on ? "On" : "Off", Fx.Lite, on, s, false)) SetActive(t, !on);
					cx += aw + gap;
				}
				if (t.CanCollapse)
				{
					bool was = GUI.enabled;
					GUI.enabled = was && vis;
					if (Fx.Mini(new Rect(cx, ry + 3f * s, cw, rh - 6f * s), t.Collapsed ? "+" : "-", s)) SetCollapsed(t, !t.Collapsed);
					GUI.enabled = was;
				}
			}
			if (_dragRow >= 0 && ev != null)
			{
				int target = Mathf.Clamp(_first + Mathf.FloorToInt((ev.mousePosition.y - y) / rh), 0, n - 1);
				// near the top / bottom edge of the list the list scrolls while dragging
				if (Time.realtimeSinceStartup > _dragScrollAt)
				{
					if (ev.mousePosition.y < y && _first > 0) { _first--; _dragScrollAt = Time.realtimeSinceStartup + 0.12f; }
					else if (ev.mousePosition.y > y + _listRows * rh && _first < maxFirst) { _first++; _dragScrollAt = Time.realtimeSinceStartup + 0.12f; }
				}
				int shownRow = Mathf.Clamp(target - _first, 0, _listRows - 1);
				float lineY = y + (target > _dragRow ? shownRow + 1 : shownRow) * rh;
				if (target != _dragRow) Fx.Fill(new Rect(x, lineY - 1f * s, w - barW, 2f * s), Fx.Lite);
				if (ev.type == EventType.MouseDrag) ev.Use();
				else if (ev.type == EventType.MouseUp)
				{
					if (target != _dragRow)
					{
						Target moved = _targets[_dragRow];
						_targets.RemoveAt(_dragRow);
						_targets.Insert(target, moved);
						SaveOrder();
					}
					_dragRow = -1;
					ev.Use();
				}
			}
			if (barW > 0f)
			{
				float track = listRect.height;
				Fx.Fill(new Rect(listRect.xMax - barW + 2f * s, listRect.y, 2f * s, track), Fx.Faint);
				float th = Mathf.Max(14f * s, track * _listRows / n);
				float ty2 = listRect.y + (track - th) * (maxFirst == 0 ? 0f : (float)_first / maxFirst);
				Fx.Fill(new Rect(listRect.xMax - barW + 1f * s, ty2, 4f * s, th), Fx.Dim);
			}

			// ---- footer
			if (_hotkeyText == null || _hotkeyFor != _hotkey.Value) { _hotkeyFor = _hotkey.Value; _hotkeyText = _hotkeyFor == KeyCode.None ? "" : _hotkeyFor + " shows / hides this window"; }
			Fx.Text(new Rect(x, panel.yMax - footer - 2f * s, w - 14f * s, 18f * s), _hotkeyText, small, TextAnchor.MiddleLeft, Fx.Dim, false);
		}

		// ------------------------------------------------------------------ VPB gallery calls (by reflection: VPB is not referenced, so it may be absent)
		private static object VpbSingleton(string typeName)
		{
			Type ty = null;
			Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
			for (int i = 0; i < all.Length && ty == null; i++)
			{
				try { ty = all[i].GetType(typeName, false); } catch { }
			}
			if (ty == null) return null;
			BindingFlags f = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
			FieldInfo fi = ty.GetField("singleton", f);
			if (fi != null) return fi.GetValue(null);
			PropertyInfo pi = ty.GetProperty("singleton", f);
			return pi != null ? pi.GetValue(null, null) : null;
		}

		// once per scene load: when VaM stops loading, wait a few seconds, then VPB's Close All (retried for up to 20 s if VPB is not up yet; never at any other time)
		private bool _sawLoading;
		private float _vpbCloseAt, _vpbGiveUpAt;
		private void CloseVpbAfterLoad()
		{
			if (_closeVpb == null || !_closeVpb.Value) { _vpbCloseAt = 0f; return; }
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			float now = Time.realtimeSinceStartup;
			if (sc.isLoading) { _sawLoading = true; _vpbCloseAt = 0f; return; }
			if (_sawLoading)
			{
				_sawLoading = false;
				_vpbCloseAt = now + Mathf.Max(0f, _vpbDelay.Value);
				_vpbGiveUpAt = _vpbCloseAt + 20f;
			}
			if (_vpbCloseAt <= 0f || now < _vpbCloseAt) return;
			if (now > _vpbGiveUpAt) { _vpbCloseAt = 0f; return; }
			if (!VpbUp()) { _vpbCloseAt = now + 1f; return; }
			_vpbCloseAt = 0f;
			Logger.LogInfo("HUD Dock: scene loaded, closing the VPB gallery");
			VpbCall("VPB.Gallery", "CloseAll", "Close All (after scene load)");
		}

		private double _nextVpbProbe;
		private bool _vpbUp;

		private bool VpbUp()
		{
			double now = Time.realtimeSinceStartup;
			if (now < _nextVpbProbe) return _vpbUp;
			_nextVpbProbe = now + 1.0;
			try { _vpbUp = VpbSingleton("VPB.Gallery") != null && VpbSingleton("VPB.VamHookPlugin") != null; } catch { _vpbUp = false; }
			return _vpbUp;
		}

		private void VpbCall(string typeName, string method, string label)
		{
			try
			{
				object o = VpbSingleton(typeName);
				if (o == null) { Logger.LogWarning("HUD Dock: " + label + ": VPB is not loaded."); return; }
				MethodInfo m = o.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (m == null) { Logger.LogWarning("HUD Dock: " + label + ": VPB has no " + method + "()."); return; }
				m.Invoke(o, null);
			}
			catch (Exception ex) { Logger.LogWarning("HUD Dock: " + label + ": " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message)); }
		}

		private static string Fit(string t, int n) { return t.Length <= n ? t : t.Substring(0, n - 1) + "~"; }

		private void HandleDragResize(Rect panel, float s, bool collapsed)
		{
			Rect title = new Rect(panel.x, panel.y, panel.width - 130f * s, 30f * s);
			Event e = Event.current;
			if (!collapsed)
			{
				Rect grip = new Rect(panel.xMax - 20f * s, panel.yMax - 20f * s, 18f * s, 18f * s);
				Fx.Grip(panel);   // the skin's own resize mark (drawn rules, no font glyph)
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
