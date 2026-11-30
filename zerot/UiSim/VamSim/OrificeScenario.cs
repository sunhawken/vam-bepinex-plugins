using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

// a stand-in for the core script: same namespace and class name the host looks for (the real core is a compiled DLL the simulator cannot run)
namespace Skynet
{
	public sealed class OrificeDynamics : MVRScript
	{
		public static int Alive, Destroyed;
		public override void Init() { Alive++; }
		private void OnDestroy() { Alive--; Destroyed++; }
	}
}

// Orifice Dynamics Standalone: the HUD Dock's Off (General.Active = false) really removes the standalone core from the female Persons, the
// original .var's slot is left alone, nothing comes back while it is off (also not by AutoAttach or a scene that restores the slot), and On
// brings back exactly the Persons it was taken from - even with AutoAttachFemale off.
public static class OrificeScenario
{
	private const string Core = "Custom/Scripts/Skynet/OrificeDynamicsStandalone34/OrificeDynamics.Core.dll";

	private static MVRPluginManager AddManager(Atom a)
	{
		var mg = new GameObject("PluginManager");
		mg.transform.SetParent(a.transform, false);
		var m = mg.AddComponent<MVRPluginManager>();
		m.storeId = "PluginManager"; m.containingAtom = a;
		a.storables["PluginManager"] = m;
		return m;
	}

	private static List<string> Urls(Atom a) { return ((MVRPluginManager)a.GetStorableByID("PluginManager")).plugins.Select(p => p.pluginURLJSON.val).ToList(); }
	private static bool HasCore(Atom a) { return Urls(a).Any(u => u.Replace('\\', '/').EndsWith("OrificeDynamicsStandalone34/OrificeDynamics.Core.dll")); }

	[Scenario("orifice", "Skynet.OrificeDynamicsStandalone.1.0.0")]
	public static void Orifice(Harness h)
	{
		string game = Path.Combine(Path.GetTempPath(), "vamsim_orifice_game_" + Environment.ProcessId);
		if (Directory.Exists(game)) Directory.Delete(game, true);
		Directory.CreateDirectory(game);
		BepInEx.Paths.GameRootPath = game;
		var cfgFile = Path.Combine(BepInEx.Paths.ConfigPath, "skynet.orificedynamics.standalone.cfg");
		if (File.Exists(cfgFile)) File.Delete(cfgFile);
		Skynet.OrificeDynamics.Alive = 0; Skynet.OrificeDynamics.Destroyed = 0;

		MVRPluginManager.SimLoader = (mgr, plugin, url) =>
		{
			if (url.Replace('\\', '/').IndexOf("OrificeDynamicsStandalone34/OrificeDynamics.Core.dll", StringComparison.OrdinalIgnoreCase) < 0) return null;
			var script = SceneHost.Spawn(typeof(Skynet.OrificeDynamics), mgr.containingAtom, mgr.gameObject, plugin.uid, url);
			script.Init();
			return script.gameObject;
		};

		var anna = h.Person("Anna", false); AddManager(anna);
		var bea = h.Person("Bea", false); AddManager(bea);
		var man = h.Person("Man", true); AddManager(man);
		var orig = h.Person("Orig", false); var om = AddManager(orig);
		var p = om.CreatePlugin(); p.pluginURLJSON.val = "Skynet.OrificeDynamics.35:/Custom/Scripts/Skynet/Orifice Dynamics/OrificeDynamics.cslist";   // the original .var's own slot

		h.Start();
		h.Step(8f);
		var plugin = h.Plugin;
		var active = (ConfigEntry<bool>)plugin.Config.Find("General", "Active");
		var autoAttach = (ConfigEntry<bool>)plugin.Config.Find("People", "AutoAttachFemale");
		h.Check(File.Exists(Path.Combine(game, Core.Replace('/', Path.DirectorySeparatorChar))), "the embedded core was written under Custom/Scripts/Skynet/OrificeDynamicsStandalone34");
		h.Check(HasCore(anna) && HasCore(bea), "On: the standalone core is on every female Person");
		h.Check(!HasCore(man), "...not on the man");
		h.Check(!HasCore(orig) && Urls(orig).Count == 1, "...and not next to the original .var's own slot");
		h.Check(Skynet.OrificeDynamics.Alive == 2, "two core scripts are running (" + Skynet.OrificeDynamics.Alive + ")");

		// ---- Off (what the HUD Dock does): the config entry
		active.Value = false;
		h.Step(0.2f);
		h.Check(!HasCore(anna) && !HasCore(bea), "Off: the core's plugin slot is gone from both women at once");
		h.Check(Skynet.OrificeDynamics.Alive == 0 && Skynet.OrificeDynamics.Destroyed == 2, "Off: the scripts were destroyed, so their own shutdown cleanup ran (alive " + Skynet.OrificeDynamics.Alive + ", destroyed " + Skynet.OrificeDynamics.Destroyed + ")");
		h.Check(Urls(orig).Count == 1 && Urls(orig)[0].StartsWith("Skynet.OrificeDynamics.35:"), "Off: the original .var's slot is untouched");
		h.Step(12f);
		h.Check(!HasCore(anna) && !HasCore(bea), "Off: nothing re-attaches while it is off (AutoAttach on)");

		// a loaded scene can bring the slot back: it is taken off again
		var abm = (MVRPluginManager)anna.GetStorableByID("PluginManager");
		var back = abm.CreatePlugin(); back.pluginURLJSON.val = Core;
		h.Check(HasCore(anna), "(a scene restores the slot while it is off)");
		h.Step(3f);
		h.Check(!HasCore(anna), "Off: a slot a scene brought back is removed again within a few seconds");

		// ---- On again: only the Persons it was taken from, also with AutoAttach off
		autoAttach.Value = false;
		active.Value = true;
		h.Step(8f);
		h.Check(HasCore(anna) && HasCore(bea), "On: the core is back on the women it was taken from (AutoAttach off)");
		h.Check(!HasCore(man) && !HasCore(orig), "On: still not on the man or next to the original");
		h.Check(Skynet.OrificeDynamics.Alive == 2, "two core scripts are running again (" + Skynet.OrificeDynamics.Alive + ")");

		// ---- a scene is loading: Off waits, then removes
		var sc = h.Sc;
		autoAttach.Value = true;
		sc.isLoading = true;
		active.Value = false;
		h.Step(1f);
		h.Check(HasCore(anna) && HasCore(bea), "Off while a scene loads: nothing is touched yet");
		sc.isLoading = false;
		h.Step(3f);
		h.Check(!HasCore(anna) && !HasCore(bea), "...and removed once loading is over");
		active.Value = true;
		h.Step(8f);
		h.Check(HasCore(anna) && HasCore(bea), "On: back again");
		MVRPluginManager.SimLoader = null;
		try { Directory.Delete(game, true); } catch { }
	}
}
