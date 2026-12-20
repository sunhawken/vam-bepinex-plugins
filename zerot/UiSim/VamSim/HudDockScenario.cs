using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

// HUD Dock against stand-in plugins registered the way BepInEx registers them: it must find each one by GUID, flip its own config entry (or a private
// flag), collapse it, hide all and bring back exactly the ones that were showing, and list a plugin that is not loaded as such.
public sealed class FakeWindowPlugin : BaseUnityPlugin { public bool guiVisible; }

public static class HudDockScenario
{
	private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	private static FakeWindowPlugin Fake(string guid, string showSection, string showKey, string collapseSection, string collapseKey, bool show, bool collapsed, string activeKey = "Active", bool active = true)
	{
		var go = new GameObject(guid);
		var p = go.AddComponent<FakeWindowPlugin>();
		if (showSection != null) p.Config.Bind(showSection, showKey, show);
		if (collapseSection != null) p.Config.Bind(collapseSection, collapseKey, collapsed);
		if (activeKey != null) p.Config.Bind("General", activeKey, active);
		BepInEx.Bootstrap.Chainloader.PluginInfos[guid] = new BepInEx.PluginInfo { Instance = p };
		return p;
	}

	[Scenario("huddock", "ZeroT.HudDock")]
	public static void Dock(Harness h)
	{
		BepInEx.Bootstrap.Chainloader.PluginInfos.Clear();
		var fast = Fake("zerot.vamfastmode", "Window", "Show", "Window", "Collapsed", true, false);
		var anus = Fake("charlestone.anusphysicscontrol.standalone", "Window", "Visible", "Window", "Collapsed", true, true);
		var pc = Fake("com.14mhz.penetrationcounter.bepinex", "Desktop GUI", "ShowOnStart", "Desktop GUI", "Collapsed", true, false);
		pc.guiVisible = true;
		var slaps = Fake("ridgerock.proceduralslaps.standalone", "Window", "Show", "Window", "Collapsed", false, false);   // already hidden by the user
		h.Start();
		var dock = h.Plugin;
		var dt = dock.GetType();
		var targets = (IList)dt.GetField("_targets", All).GetValue(dock);
		Func<string, object> find = label => targets.Cast<object>().First(o => (string)o.GetType().GetField("Label").GetValue(o) == label);
		Func<object, string, object> prop = (o, n) => o.GetType().GetProperty(n).GetValue(o, null);
		Action resolve = () =>
		{
			foreach (var o in targets) { o.GetType().GetField("NextResolve").SetValue(o, 0f); dt.GetMethod("Resolve", All).Invoke(dock, new object[] { o }); }
		};
		Func<string, bool> visible = l => (bool)prop(find(l), "Visible");
		Func<string, bool> found = l => (bool)prop(find(l), "Found");
		Func<string, bool> collapsed = l => (bool)prop(find(l), "Collapsed");
		Action<string, bool> setVis = (l, v) => dt.GetMethod("SetVisible", All).Invoke(dock, new object[] { find(l), v });
		Action<string, bool> setCol = (l, v) => dt.GetMethod("SetCollapsed", All).Invoke(dock, new object[] { find(l), v });

		resolve();
		h.Check(targets.Count >= 14, "the list carries the HUDs (" + targets.Count + ")");
		h.Check(found("FastMode") && found("Anus Physics") && found("Penetration Counter") && found("Procedural Slaps"), "plugins that are loaded are found by their GUID");
		h.Check(!found("GiveMeFPS") && !found("Orifice Dynamics"), "a plugin that is not loaded is listed as such");
		h.Check(visible("FastMode") && visible("Anus Physics") && visible("Penetration Counter") && !visible("Procedural Slaps"), "visibility is read from each plugin's own setting / flag");

		setVis("FastMode", false);
		h.Check(!fast.Config.Find("Window", "Show").GetType().GetProperty("Value").GetValue(fast.Config.Find("Window", "Show"), null).Equals(true), "FastMode: its own Window.Show entry was switched off");
		setVis("Anus Physics", false);
		h.Check(!visible("Anus Physics"), "Anus Physics: Window.Visible switched off");
		setVis("Penetration Counter", false);
		h.Check(!pc.guiVisible && !visible("Penetration Counter"), "Penetration Counter: its private flag was switched off");
		var showOnStart = (ConfigEntry<bool>)pc.Config.Find("Desktop GUI", "ShowOnStart");
		h.Check(!showOnStart.Value, "...and ShowOnStart follows, so the next start matches");
		setVis("FastMode", true); setVis("Anus Physics", true); setVis("Penetration Counter", true);
		h.Check(visible("FastMode") && visible("Anus Physics") && pc.guiVisible && showOnStart.Value, "switched back on again");

		h.Check(!collapsed("FastMode") && collapsed("Anus Physics"), "collapsed state is read from the plugin");
		setCol("FastMode", true); setCol("Anus Physics", false);
		h.Check(collapsed("FastMode") && !collapsed("Anus Physics"), "collapse / expand flips the plugin's Collapsed entry");

		// hide all, then bring back exactly what was showing (Procedural Slaps was hidden before and must stay hidden)
		dt.GetMethod("HideAll", All).Invoke(dock, null);
		h.Check(!visible("FastMode") && !visible("Anus Physics") && !visible("Penetration Counter") && !pc.guiVisible && !visible("Procedural Slaps"), "Hide all: every HUD is off");
		h.Check((bool)dt.GetField("_hidden", All).GetValue(dock), "Hide all is remembered as active");
		dt.GetMethod("ShowAgain", All).Invoke(dock, null);
		h.Check(visible("FastMode") && visible("Anus Physics") && visible("Penetration Counter") && pc.guiVisible, "Show again: the ones that were showing are back");
		h.Check(!visible("Procedural Slaps"), "...and the one that was hidden before stays hidden");
		h.Check(!(bool)dt.GetField("_hidden", All).GetValue(dock), "Hide all is no longer active");

		dt.GetMethod("AllOn", All).Invoke(dock, null);
		h.Check(visible("Procedural Slaps"), "All on switches every loaded HUD on");

		// Detached UI Panel (its window flag is Window.Show, like most)
		var dup = Fake("zero.vam.detached-ui-panel", "Window", "Show", "Window", "Collapsed", true, true);
		resolve();
		h.Check(found("Detached UI Panel") && visible("Detached UI Panel") && collapsed("Detached UI Panel"), "Detached UI Panel is listed and read");
		setVis("Detached UI Panel", false);
		h.Check(!visible("Detached UI Panel"), "Detached UI Panel can be hidden");
		setVis("Detached UI Panel", true);

		// XRay + Slap and Deeper Plugin (the shared in-game window: Window.Show / Window.Collapsed)
		Fake("zerot.xrayslapstandalone", "Window", "Show", "Window", "Collapsed", true, true);
		Fake("com.zerot.deeperplugin.standalone", "Window", "Show", "Window", "Collapsed", true, false);
		resolve();
		h.Check(found("XRay + Slap") && found("Deeper Plugin") && collapsed("XRay + Slap") && !collapsed("Deeper Plugin"), "XRay + Slap and Deeper Plugin are listed and read");
		setVis("XRay + Slap", false); setVis("Deeper Plugin", false);
		h.Check(!visible("XRay + Slap") && !visible("Deeper Plugin"), "both can be hidden");
		setVis("XRay + Slap", true); setVis("Deeper Plugin", true);

		// the plugin's own on / off: General.Active, General.Enabled, another plugin's switch, or the component itself
		var ctp = Fake("hasno.counterthrust.standalone", "GUI", "VisibleLowImpact", "GUI", "Collapsed", true, false, "Enabled", true);
		var thigh = Fake("com.particlepinnacle.thighcompressorandvibrations", "Touch Filters", "ShowControlWindow", "Touch Filters", "ControlWindowCollapsed", true, false, null);
		var skin = Fake("zerot.particlepinnacle.uiskin", null, null, null, null, false, false, "Active", true);
		var vpb = Fake("com.zerot.vpbrandomlook", "Window", "Show", "Window", "Collapsed", true, false, null);
		resolve();
		Func<string, bool> canActive = l => (bool)prop(find(l), "CanActive");
		Func<string, bool> isActive = l => (bool)prop(find(l), "IsActive");
		Action<string, bool> setAct = (l, v) => dt.GetMethod("SetActive", All).Invoke(dock, new object[] { find(l), v });
		Func<BaseUnityPlugin, string, bool> entry = (pl, k) => ((ConfigEntry<bool>)pl.Config.Find("General", k)).Value;
		h.Check(canActive("FastMode") && isActive("FastMode"), "FastMode: its General.Active switch is found (on)");
		setAct("FastMode", false);
		h.Check(!entry(fast, "Active") && !isActive("FastMode") && fast.enabled, "...switching it off sets General.Active and leaves the component alone");
		setAct("FastMode", true);
		h.Check(entry(fast, "Active") && isActive("FastMode"), "...and on again");
		setAct("CounterThrust", false);
		h.Check(!entry(ctp, "Enabled") && !isActive("CounterThrust"), "CounterThrust: General.Enabled is its switch");
		setAct("CounterThrust", true);
		setAct("Thigh Compressor", false);
		h.Check(!entry(skin, "Active") && !isActive("Thigh Compressor") && thigh.enabled, "Thigh Compressor: its on / off lives in the ParticlePinnacle UI Skin plugin");
		setAct("Thigh Compressor", true);
		h.Check(canActive("VPB Random Look") && isActive("VPB Random Look"), "a plugin without a switch can still be turned on / off");
		setAct("VPB Random Look", false);
		h.Check(!vpb.enabled && !isActive("VPB Random Look"), "...as a component (its Update / OnGUI stop)");
		setAct("VPB Random Look", true);
		h.Check(vpb.enabled, "...and back");
		((ConfigEntry<bool>)BepInEx.Bootstrap.Chainloader.PluginInfos["zerot.xrayslapstandalone"].Instance.Config.Find("General", "Active")).Value = false;   // switched off in the plugin's own config
		h.Check(!isActive("XRay + Slap"), "a plugin that is switched off in its own config shows as off (read live)");

		// the Orgasm Suite row: its ON / OFF is Suite.Active (off removes the suite from the Persons)
		var suite = Fake("com.zerot.orgasmsuite", "Window", "Show", "Window", "Collapsed", true, false, null);
		suite.Config.Bind("Suite", "Active", true);
		resolve();
		h.Check(canActive("Orgasm Suite") && isActive("Orgasm Suite"), "Orgasm Suite: its Suite.Active switch is found (on)");
		setAct("Orgasm Suite", false);
		h.Check(!((ConfigEntry<bool>)suite.Config.Find("Suite", "Active")).Value && !isActive("Orgasm Suite") && suite.enabled, "...the dock's OFF sets Suite.Active and leaves the component alone");
		setAct("Orgasm Suite", true);
		h.Check(((ConfigEntry<bool>)suite.Config.Find("Suite", "Active")).Value, "...and ON again");

		// a plugin that loads later is picked up
		var late = Fake("zerot.fluidbridge.helper", "Window", "Show", "Window", "Collapsed", true, false);
		resolve();
		h.Check(found("FluidBridge Helper") && visible("FluidBridge Helper"), "a plugin that loads after the dock is found later");

		// ================================================================== QA of every HUD Dock setting
		Func<string, object> cfg = n => dt.GetField(n, All).GetValue(dock);
		Func<object, object> get = e => e.GetType().GetProperty("Value").GetValue(e, null);
		Action<object, object> put = (e, v) => e.GetType().GetProperty("Value").SetValue(e, v, null);
		Func<string, MethodInfo> m = n => dt.GetMethod(n, All);
		var guiT = typeof(GameObject).Assembly.GetTypes().First(x => x.Name == "Gui" && x.GetField("Cmds") != null);
		Func<System.Collections.Generic.List<string>> drawn = () =>
		{
			((IList)guiT.GetField("Cmds").GetValue(null)).Clear();
			Event.current = new Event { type = EventType.Repaint, mousePosition = new Vector2(-1000f, -1000f) };
			m("OnGUI").Invoke(dock, null);
			var l = new System.Collections.Generic.List<string>();
			foreach (var c in (IEnumerable)guiT.GetField("Cmds").GetValue(null)) { var f = c.GetType().GetField("text"); string tx = f == null ? null : (string)f.GetValue(c); if (!string.IsNullOrEmpty(tx)) l.Add(tx.ToUpperInvariant().Replace(" ", "")); }
			return l;
		};
		Func<System.Collections.Generic.List<string>, string, bool> has = (l, s) => l.Any(x => x.Contains(s.ToUpperInvariant().Replace(" ", "")));

		// Window.Show / Collapsed / Tab: what is drawn
		put(cfg("_tab"), 0); put(cfg("_collapsed"), false); put(cfg("_showWindow"), true);
		var d0 = drawn();
		h.Check(d0.Count > 0 && has(d0, "Hide all") && has(d0, "HUDS") && has(d0, "PLUGINS"), "Window.Show on, Tab 0: the window with the two tabs and the HUD list is drawn");
		put(cfg("_showWindow"), false);
		h.Check(drawn().Count == 0, "Window.Show off: nothing is drawn");
		put(cfg("_showWindow"), true); put(cfg("_collapsed"), true);
		var dc = drawn();
		h.Check(dc.Count > 0 && !has(dc, "Hide all") && has(dc, "shown"), "Window.Collapsed: only the bar with 'n of m shown' (no list, no Hide all)");
		put(cfg("_collapsed"), false);
		put(cfg("_tab"), 1);
		var dp = drawn();
		h.Check(has(dp, "PLUGIN") && !has(dp, "Hide all") && has(dp, "A-Z"), "Window.Tab 1: the Plugins list (heads, sort buttons) replaces the HUD list");
		put(cfg("_tab"), 0);

		// Scale: S- / S+ clamp and rounding; DpiAware off = 1
		m("SetScale").Invoke(dock, new object[] { 9f });
		float sMax = (float)get(cfg("_scale"));
		m("SetScale").Invoke(dock, new object[] { 0.1f });
		float sMin = (float)get(cfg("_scale"));
		m("SetScale").Invoke(dock, new object[] { 1.04f });
		float sRound = (float)get(cfg("_scale"));
		h.Check(sMax == 2.5f && sMin == 0.5f && Math.Abs(sRound - 1.0f) < 0.001f, "Window.Scale clamps to 0.5..2.5 and rounds to 0.1 (" + sMin + " / " + sRound + " / " + sMax + ")");
		put(cfg("_scale"), 1.0f); put(cfg("_dpiAware"), false);
		h.Check((float)m("DpiScale").Invoke(dock, null) == 1f, "Window.DpiAware off: DPI scale is 1");
		put(cfg("_dpiAware"), true);
		float dpi = (float)m("DpiScale").Invoke(dock, null);
		h.Check(dpi >= 1f && dpi <= 2.5f, "Window.DpiAware on: DPI scale stays within 1..2.5 (" + dpi + ")");

		// Hide all keeps State.Saved / State.Hidden; Show again clears Hidden
		m("HideAll").Invoke(dock, null);
		h.Check((bool)get(cfg("_hiddenCfg")) && ((string)get(cfg("_state"))).Contains("FastMode="), "Hide all stores State.Hidden and State.Saved");
		m("ShowAgain").Invoke(dock, null);
		h.Check(!(bool)get(cfg("_hiddenCfg")), "Show again clears State.Hidden");

		// Memory: a hidden / switched-off / collapsed row is put back that way when its plugin loads on the next start
		foreach (var o in targets) { o.GetType().GetField("RestoredV").SetValue(o, true); o.GetType().GetField("RestoredA").SetValue(o, true); o.GetType().GetField("RestoredC").SetValue(o, true); }
		setVis("FastMode", false); setAct("FastMode", false); setCol("FastMode", true);
		string mem = (string)get(cfg("_memory"));
		h.Check(mem.Contains("FastMode=0,0,1"), "State.Memory records the row's shown / on / collapsed state (" + mem + ")");
		// simulate the next start: the plugin comes up with its defaults, the row has not been restored yet
		fast.Config.Find("Window", "Show").GetType().GetProperty("Value").SetValue(fast.Config.Find("Window", "Show"), true, null);
		fast.Config.Find("Window", "Collapsed").GetType().GetProperty("Value").SetValue(fast.Config.Find("Window", "Collapsed"), false, null);
		fast.Config.Find("General", "Active").GetType().GetProperty("Value").SetValue(fast.Config.Find("General", "Active"), true, null);
		var fr = find("FastMode");
		foreach (var f in new[] { "RestoredV", "RestoredA", "RestoredC" }) fr.GetType().GetField(f).SetValue(fr, false);
		fr.GetType().GetField("FoundAt").SetValue(fr, -1f);
		resolve();
		m("Restore").Invoke(dock, new object[] { fr });                 // starts the 1.5 s start-up grace
		h.Step(2f);
		m("Restore").Invoke(dock, new object[] { fr });
		h.Check(!visible("FastMode") && !isActive("FastMode") && collapsed("FastMode"), "...and Restore puts FastMode back hidden, off and collapsed after the plugin's own start-up");
		setVis("FastMode", true); setAct("FastMode", true); setCol("FastMode", false);

		// Order: saved labels keep their order, an unknown row follows the row before it
		var order0 = targets.Cast<object>().Select(o => (string)o.GetType().GetField("Label").GetValue(o)).ToList();
		put(cfg("_order"), "Deeper Plugin|FastMode");
		m("ApplyOrder").Invoke(dock, null);
		var order1 = targets.Cast<object>().Select(o => (string)o.GetType().GetField("Label").GetValue(o)).ToList();
		h.Check(order1.IndexOf("Deeper Plugin") < order1.IndexOf("FastMode") && order1.Count == order0.Count && order1.Distinct().Count() == order1.Count, "State.Order: a partial saved list keeps its relative order, unknown rows stay in the list, none lost or doubled");
		var rev = new System.Collections.Generic.List<string>(order0); rev.Reverse();
		put(cfg("_order"), string.Join("|", rev.ToArray()));
		m("ApplyOrder").Invoke(dock, null);
		var orderR = targets.Cast<object>().Select(o => (string)o.GetType().GetField("Label").GetValue(o)).ToList();
		h.Check(orderR.SequenceEqual(rev), "State.Order: a full saved list is followed exactly (dragged order)");
		put(cfg("_order"), string.Join("|", order0.ToArray()));
		m("ApplyOrder").Invoke(dock, null);
		var order2 = targets.Cast<object>().Select(o => (string)o.GetType().GetField("Label").GetValue(o)).ToList();
		h.Check(order2.SequenceEqual(order0), "...and the original order restores");
		m("SaveOrder").Invoke(dock, null);
		h.Check(((string)get(cfg("_order"))).Split('|').Length == order0.Count, "SaveOrder stores every label");

		// ExtraHuds: a custom row is added, a malformed one is skipped
		put(cfg("_extra"), "My Hud|my.extra.plugin|Window|Show|Window|Collapsed;Broken|only.two");
		m("BuildTargets").Invoke(dock, null);
		var labels = targets.Cast<object>().Select(o => (string)o.GetType().GetField("Label").GetValue(o)).ToList();
		h.Check(labels.Contains("My Hud") && !labels.Contains("Broken"), "Window.ExtraHuds adds a row and skips a malformed entry");
		var extra = Fake("my.extra.plugin", "Window", "Show", "Window", "Collapsed", true, false);
		resolve();
		h.Check(found("My Hud") && visible("My Hud"), "...and the extra row finds its plugin by GUID");
		put(cfg("_extra"), "");
		m("BuildTargets").Invoke(dock, null);
		resolve();

		// SceneAtoms / PreviewAtoms: one on / off button per listed atom, greyed when the atom is not in the scene
		put(cfg("_previewAtoms"), "HDRI:1,PostAnother:-");
		dt.GetField("_atomButtonsFor", All).SetValue(dock, null);
		dt.GetField("_nextAtomProbe", All).SetValue(dock, 0f);
		m("RefreshAtomButtons").Invoke(dock, null);
		var atomBtns = (IList)cfg("_atomButtons");
		bool a0 = (bool)atomBtns[0].GetType().GetField("Found").GetValue(atomBtns[0]) && (bool)atomBtns[0].GetType().GetField("On").GetValue(atomBtns[0]);
		bool a1 = !(bool)atomBtns[1].GetType().GetField("Found").GetValue(atomBtns[1]);
		h.Check(atomBtns.Count == 2 && a0 && a1, "Window.SceneAtoms + PreviewAtoms: HDRI is listed on, PostAnother is listed as not in the scene");
		put(cfg("_sceneAtoms"), "");
		dt.GetField("_atomButtonsFor", All).SetValue(dock, null);
		dt.GetField("_nextAtomProbe", All).SetValue(dock, 0f);
		m("RefreshAtomButtons").Invoke(dock, null);
		h.Check(((IList)cfg("_atomButtons")).Count == 0, "SceneAtoms empty: no atom buttons");
		put(cfg("_sceneAtoms"), "HDRI;PostAnother"); put(cfg("_previewAtoms"), "");
		dt.GetField("_atomButtonsFor", All).SetValue(dock, null);

		// the Plugins tab: sorting, the off list put back at the next start, the dock cannot switch itself off
		put(cfg("_sortCost"), false); put(cfg("_sortCalls"), false);
		dt.GetField("_nextPRefresh", All).SetValue(dock, 0f);
		h.Step(0.1f);
		m("StepPlugins").Invoke(dock, null);
		var rows = (IList)cfg("_prows");
		var names = rows.Cast<object>().Select(o => (string)o.GetType().GetField("Name").GetValue(o)).ToList();
		var sorted = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
		h.Check(rows.Count > 0 && names.SequenceEqual(sorted), "Plugins tab: sorted by name (" + rows.Count + " rows)");
		var selfRow = rows.Cast<object>().FirstOrDefault(o => (bool)o.GetType().GetField("Self").GetValue(o));
		if (selfRow != null)
		{
			m("ApplyPluginOn").Invoke(dock, new object[] { selfRow, false, true });
			h.Check(dock.enabled, "Plugins tab: the dock refuses to switch itself off");
		}
		h.Check(!rows.Cast<object>().Any(o => (string)o.GetType().GetField("Guid").GetValue(o) == "zerot.fluidbridge.helper" || (string)o.GetType().GetField("Guid").GetValue(o) == "zerot.vamfastmode"), "Plugins tab: a plugin that has a HUDS row is not listed again");
		var other = Fake("zerot.some.other.plugin", "Window", "Show", "Window", "Collapsed", true, false);
		rows.Clear();
		dt.GetField("_nextPRefresh", All).SetValue(dock, 0f);
		m("StepPlugins").Invoke(dock, null);
		rows = (IList)cfg("_prows");
		var otherRow = rows.Cast<object>().First(o => (string)o.GetType().GetField("Guid").GetValue(o) == "zerot.some.other.plugin");
		m("ApplyPluginOn").Invoke(dock, new object[] { otherRow, false, true });
		bool otherOff = !other.enabled && !(bool)((ConfigEntry<bool>)other.Config.Find("General", "Active")).Value;
		h.Check(otherOff && ((string)get(cfg("_pluginsOff"))).Contains("zerot.some.other.plugin"), "Plugins tab: off = component + its General.Active, remembered in State.PluginsOff");
		// next start: the plugin is up again, the dock switches it off again once it has had a moment
		other.enabled = true; ((ConfigEntry<bool>)other.Config.Find("General", "Active")).Value = true;
		rows.Clear();
		dt.GetField("_nextPRefresh", All).SetValue(dock, 0f);
		m("StepPlugins").Invoke(dock, null);
		h.Step(2f);
		dt.GetField("_nextPRefresh", All).SetValue(dock, 0f);
		m("StepPlugins").Invoke(dock, null);
		h.Check(!other.enabled, "...and it is switched off again when it loads with the dock (the remembered off list)");
		var otherRow2 = ((IList)cfg("_prows")).Cast<object>().First(o => (string)o.GetType().GetField("Guid").GetValue(o) == "zerot.some.other.plugin");
		m("ApplyPluginOn").Invoke(dock, new object[] { otherRow2, true, true });
		h.Check(other.enabled && !((string)get(cfg("_pluginsOff"))).Contains("zerot.some.other.plugin"), "...switching it on forgets it");

		// the switches show the real state: a plugin that is switched from outside reads that on the next look, and one that puts itself back is re-switched
		{
			var vrow = ((IList)cfg("_prows")).Cast<object>().First(o => (string)o.GetType().GetField("Guid").GetValue(o) == "zerot.some.other.plugin");
			Func<bool> vOn = () => (bool)vrow.GetType().GetProperty("On").GetValue(vrow, null);
			other.enabled = true; ((ConfigEntry<bool>)other.Config.Find("General", "Active")).Value = true;
			h.Check(vOn(), "a plugin that is on reads on");
			((ConfigEntry<bool>)other.Config.Find("General", "Active")).Value = false;
			h.Check(!vOn(), "...its own switch flipped from outside reads off at once");
			((ConfigEntry<bool>)other.Config.Find("General", "Active")).Value = true; other.enabled = false;
			h.Check(!vOn(), "...and the component disabled from outside reads off at once");
			other.enabled = true;
			m("ApplyPluginOn").Invoke(dock, new object[] { vrow, false, true });
			other.enabled = true;                                       // the plugin puts itself back
			h.Step(1.0f);
			dt.GetField("_nextPRefresh", All).SetValue(dock, 0f);
			m("StepPlugins").Invoke(dock, null);
			h.Check(!vOn() && !(bool)vrow.GetType().GetField("Stuck").GetValue(vrow), "a plugin that put itself back is switched off again by the dock's read-back");
			m("ApplyPluginOn").Invoke(dock, new object[] { vrow, true, true });
			h.Step(1.0f);
			m("StepPlugins").Invoke(dock, null);
		}

		// the VPB gallery is closed once after a scene load - and only then
		{
			var gal = typeof(GameObject).Assembly.GetType("VPB.Gallery") ?? AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("VPB.Gallery", false)).First(x => x != null);
			var closedF = gal.GetField("Closed");
			Func<int> closed = () => (int)closedF.GetValue(null);
			closedF.SetValue(null, 0);
			h.Step(5f);
			h.Check(closed() == 0, "VPB is not closed at any time other than after a scene load");
			h.Sc.BeginLoad();
			h.Step(1f);
			h.Check(closed() == 0, "...nor while a scene is loading");
			h.Sc.EndLoad();
			h.Step(1f);
			h.Check(closed() == 0, "...nor the instant it has finished (the settle delay comes first)");
			h.Step(4f);
			h.Check(closed() == 1, "VPB Close All runs once after the scene load has finished");
			h.Step(10f);
			h.Check(closed() == 1, "...and not again");
			var cv = (ConfigEntry<bool>)dock.Config.Find("Window", "CloseVpbAfterSceneLoad");
			cv.Value = false;
			h.Sc.BeginLoad(); h.Step(0.5f); h.Sc.EndLoad(); h.Step(6f);
			h.Check(closed() == 1, "CloseVpbAfterSceneLoad off: the next scene load leaves VPB alone");
			cv.Value = true;
		}

		// hotkey: None must not throw; the default is F7
		put(cfg("_hotkey"), KeyCode.None);
		h.Step(0.2f);
		put(cfg("_hotkey"), KeyCode.F7);
		h.Check(true, "Window.Hotkey: None and F7 both run (default F7)");
		h.Check(!h.LogHas("Exception") && !h.LogHas("NullReference"), "no exception logged during the settings QA");
	}
}
