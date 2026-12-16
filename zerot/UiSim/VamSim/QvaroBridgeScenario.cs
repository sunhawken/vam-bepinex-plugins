using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SimpleJSON;
using UnityEngine;

// stand-in for the standalone ZeroT.PackageHotLoader (the bridge finds it by type name and calls Ensure)
namespace ZeroT.PackageHotLoader
{
	public static class PackageHotLoaderPlugin
	{
		public static readonly HashSet<string> Off = new HashSet<string>();
		public static readonly List<string> Loaded = new List<string>();
		public static readonly List<string> Paths = new List<string>();
		public static readonly Dictionary<string, string[]> Provides = new Dictionary<string, string[]>();
		public static string Ensure(string uid, string relPath)
		{
			if (uid == "Broken.Pkg.1") return "failed:VaM did not take it";
			if (!Off.Contains(uid)) return "missing";
			if (relPath != null && relPath.Length > 0) Paths.Add(relPath);
			string[] items; if (Provides.TryGetValue(uid, out items)) foreach (string i in items) FakeAppearanceLoader.Have.Add(i);
			Loaded.Add(uid); return "loaded:" + uid;
		}
	}
}

// stand-ins for the two scripts the Zaje template touches: ky1001.AppearanceLoader (the switches and load actions the template uses) and a plugin it unloads
public sealed class FakeAppearanceLoader : MVRScript
{
	public static readonly List<string> Calls = new List<string>();
	public static int Alive;
	private JSONStorableString filename, fileUrl;
	private JSONStorableBool loadPlugin, clearCua, loadCua;
	// what the real script keeps: a private text field with its "Missing..." lines and a message that ends with "Finished"
	public static readonly List<string> Wanted = new List<string>();
	public static readonly HashSet<string> Have = new HashSet<string>();
	private JSONStorableString message = new JSONStorableString("", ""), missingItem = new JSONStorableString("", "");
	private float finishAt = -1f;
	private void Update()
	{
		if (finishAt > 0f && Time.unscaledTime >= finishAt)
		{
			finishAt = -1f;
			foreach (string w in Wanted)
				if (!Have.Contains(w)) missingItem.val += (w.StartsWith("Custom/Hair") ? "Missing Hair:" : w.StartsWith("Custom/Clothing") ? "Missing Clothing:" : "Missing:") + w + "\n";
			message.val += "Finished";
		}
	}
	public override void Init()
	{
		Alive++;
		filename = new JSONStorableString("Set Appearance Filename", "Custom/Atom/Person/Appearance/"); RegisterString(filename);
		fileUrl = new JSONStorableUrl("Set Appearance File URL", ""); RegisterUrl((JSONStorableUrl)fileUrl);
		loadPlugin = new JSONStorableBool("Load Plugin", false); RegisterBool(loadPlugin);
		clearCua = new JSONStorableBool("Clear Old Custom Unity Asset", false); RegisterBool(clearCua);
		loadCua = new JSONStorableBool("Load CUA (Scene only)", true); RegisterBool(loadCua);
		foreach (var name in new[] { "Load Appearance From Scene", "Load Appearance from VapPreset", "Load Appearance from JsonPreset" })
		{
			string n = name;
			RegisterAction(new JSONStorableAction(n, () => { message.val = "Processing"; missingItem.val = ""; finishAt = Time.unscaledTime + 0.3f; Calls.Add(n + "|" + filename.val + "|clear=" + clearCua.val + "|cua=" + loadCua.val + "|plugin=" + loadPlugin.val + "|on=" + enabledJSON.val); }));
		}
	}
	private void OnDestroy() { Alive--; }
}

public sealed class FakeSolidNails : MVRScript
{
	public static int Alive;
	public override void Init() { Alive++; }
	private void OnDestroy() { Alive--; }
}

// Qvaro Appearance Bridge: a request file (what Qvaro's "send to VaM" button writes) makes the plugin run the steps of the user's UIAssist
// "Zaje" grid on the female the user last had selected, with the card's file name swapped in. The grid here is a small copy of the real one.
public static class QvaroBridgeScenario
{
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

	private static JSONClass Var(string name, string type, string val)
	{
		var v = new JSONClass(); v["pluginVarName"] = name; v["pluginVarType"] = type;
		v[type == "BOOL" ? "pluginVarBoolValue" : "pluginVarStringValue"] = val;
		return v;
	}

	private static JSONClass Step(string type, string plugin, string param, params JSONClass[] vars)
	{
		var o = new JSONClass(); o["buttonType"] = type;
		var ps = new JSONClass(); ps["pluginType"] = plugin; ps["targetParamNameOn"] = param;
		var on = new JSONClass(); var arr = new JSONArray(); foreach (var v in vars) arr.Add(v); on["pluginVariables"] = arr; ps["pluginVariablesOn"] = on;
		o["PluginSettingComponent"] = ps;
		return o;
	}

	private static string Uiap()
	{
		var load = new JSONClass(); load["buttonType"] = "Load Plugin(s)";
		var plc = new JSONClass(); plc["useLatestVAR"] = "true";
		var loads = new JSONArray(); var l1 = new JSONClass(); l1["filePath"] = "ky1001.AppearanceLoader.28:/Custom/Scripts/ky1001/AppearanceLoader/AppearanceLoader.cs"; l1["singleInstancePerAtom"] = "true"; loads.Add(l1);
		plc["pluginLoads"] = loads; load["PluginLoadComponent"] = plc;
		var ops = new JSONArray();
		ops.Add(Step("Unload Specific Plugins", "Skynet.SolidNails", ""));
		ops.Add(Step("Unload Specific Plugins", "ky1001.AppearanceLoader", "Load Appearance From Scene"));
		ops.Add(load);
		ops.Add(Step("Set Plugin Settings", "ky1001.AppearanceLoader", "No Actions available", Var("Load Plugin", "BOOL", "true"), Var("Set Appearance Filename", "STRING", "saves/scene/z/goth mom.json"), Var("Set Appearance File URL", "URL", "")));
		ops.Add(Step("Set Plugin Bool True", "ky1001.AppearanceLoader", "Clear Old Custom Unity Asset", Var("Set Appearance Filename", "STRING", "saves/scene/z/goth.json"), Var("enabled", "BOOL", "true")));
		ops.Add(Step("Set Plugin Bool True", "ky1001.AppearanceLoader", "Load CUA (Scene only)", Var("enabled", "BOOL", "true")));
		ops.Add(Step("Plugin Action", "ky1001.AppearanceLoader", "Load Appearance From Scene", Var("enabled", "BOOL", "true"), Var("Set Appearance Filename", "STRING", "Saves\\scene\\Z\\Goth Mom.json")));
		// a button that is not an appearance one (comes first: the template must skip it)
		var vr = new JSONClass(); var vrOps = new JSONArray(); vrOps.Add(Step("Set Plugin Settings", "everlaster.TriggerUserPreferences", "No Actions available")); vr["ButtonOperations"] = vrOps; vr["buttonLabelOn"] = "VR Hand";
		var goth = new JSONClass(); goth["ButtonOperations"] = ops;
		var skin = new JSONClass(); var sk = new JSONClass(); sk["customTextureURL"] = "Saves/scene/Z/Goth Mom.jpg"; skin["buttonSkinOnParams"] = sk; goth["ButtonSkin"] = skin;
		var buttons = new JSONArray(); buttons.Add(vr); buttons.Add(goth);
		var grid = new JSONClass(); grid["gridLabel"] = "Zaje"; grid["Buttons"] = buttons;
		var other = new JSONClass(); other["gridLabel"] = "Graphics"; other["Buttons"] = new JSONArray();
		var grids = new JSONArray(); grids.Add(other); grids.Add(grid);
		var root = new JSONClass(); root["ButtonGrids"] = grids;
		return root.ToString();
	}

	private static string Request(string game, string job, string kind, string reference, string atom = "", string[] pkgs = null)
	{
		var q = new JSONClass(); q["job"] = job; q["kind"] = kind; q["ref"] = reference; q["title"] = "card " + job; if (atom.Length > 0) q["atom"] = atom;
		if (pkgs != null) { var pa = new JSONArray(); foreach (string x in pkgs) { var o = new JSONClass(); o["uid"] = x.Split('|')[0]; o["path"] = x.Split('|')[1]; pa.Add(o); } q["packages"] = pa; }
		string dir = Path.Combine(game, "Qvaro_Data", "applyvam_queue");
		Directory.CreateDirectory(dir);
		string tmp = Path.Combine(dir, job + ".tmp"), fin = Path.Combine(dir, job + ".json");
		File.WriteAllText(tmp, q.ToString()); File.Move(tmp, fin);
		return Path.Combine(game, "Qvaro_Data", "applyvam_status_" + job + ".json");
	}

	private static string StateOf(string statusFile, out string message)
	{
		message = "";
		if (!File.Exists(statusFile)) return "none";
		var j = JSON.Parse(File.ReadAllText(statusFile)); message = j["message"].Value; return j["state"].Value;
	}

	[Scenario("qvaroappearancebridge", "ZeroT.QvaroAppearanceBridge")]
	public static void Bridge(Harness h)
	{
		string game = Path.Combine(Path.GetTempPath(), "vamsim_qvarobridge_" + Environment.ProcessId);
		if (Directory.Exists(game)) Directory.Delete(game, true);
		Directory.CreateDirectory(Path.Combine(game, "VaM_Data"));
		Directory.CreateDirectory(Path.Combine(game, "Saves", "PluginData", "JayJayWon", "UIAssist"));
		string uiap = Path.Combine(game, "Saves", "PluginData", "JayJayWon", "UIAssist", "default.1.uiap");
		File.WriteAllText(uiap, Uiap());
		BepInEx.Paths.GameRootPath = game;
		Application.dataPath = Path.Combine(game, "VaM_Data");
		var cfgFile = Path.Combine(BepInEx.Paths.ConfigPath, "com.zerot.qvaroappearancebridge.cfg");
		if (File.Exists(cfgFile)) File.Delete(cfgFile);
		FakeAppearanceLoader.Calls.Clear(); FakeAppearanceLoader.Alive = 0; FakeSolidNails.Alive = 0;
		MVR.FileManagementSecure.FileManagerSecure.SimReset();
		MVR.FileManagementSecure.FileManagerSecure.SimAddFile("Saves/scene/Z/Goth Mom.json");
		MVR.FileManagementSecure.FileManagerSecure.SimAddFile("Saves/scene/Z/Red Hood.json");
		MVR.FileManagementSecure.FileManagerSecure.SimAddFile("Damarmau.Talia.2:/Custom/Atom/Person/Appearance/Preset_DAMAR Talia standard v2 - 1.vap");

		MVRPluginManager.SimLoader = (mgr, plugin, url) =>
		{
			Type t = url.Contains("AppearanceLoader") ? typeof(FakeAppearanceLoader) : url.Contains("SolidNails") ? typeof(FakeSolidNails) : null;
			if (t == null) return null;
			var script = SceneHost.Spawn(t, mgr.containingAtom, mgr.gameObject, plugin.uid, url);
			script.Init();
			return script.gameObject;
		};

		var anna = h.Person("Anna", false); AddManager(anna);
		var bea = h.Person("Bea", false); var bm = AddManager(bea);
		var man = h.Person("Man", true); AddManager(man);
		var nails = bm.CreatePlugin(); nails.pluginURLJSON.val = "Skynet.SolidNails.4:/Custom/Scripts/Skynet/SolidNails/SolidNails.cs";
		var old = bm.CreatePlugin(); old.pluginURLJSON.val = "ky1001.AppearanceLoader.27:/Custom/Scripts/ky1001/AppearanceLoader/AppearanceLoader.cs";
		var am = (MVRPluginManager)anna.GetStorableByID("PluginManager");
		var anails = am.CreatePlugin(); anails.pluginURLJSON.val = "Skynet.SolidNails.4:/Custom/Scripts/Skynet/SolidNails/SolidNails.cs";
		h.Check(FakeSolidNails.Alive == 2 && FakeAppearanceLoader.Alive == 1, "(setup: two SolidNails and an old AppearanceLoader are running)");

		h.Sc.selectedAtom = bea;
		h.Start();
		h.Step(1f);
		h.Check(h.Plugin != null && Directory.Exists(Path.Combine(game, "Qvaro_Data", "applyvam_queue")), "the plugin started and made its request folder");

		// ---- a scene card
		string st = Request(game, "j1", "scene", "Saves/scene/Z/Goth Mom.json");
		h.Step(4f);
		string msg; string state = StateOf(st, out msg);
		h.Check(state == "done", "scene: the request finishes (" + state + ": " + msg + ")");
		h.Check(!Urls(bea).Any(u => u.Contains("SolidNails")), "scene: step 'unload SolidNails' removed it from the selected woman");
		h.Check(Urls(anna).Count(u => u.Contains("SolidNails")) == 1, "...and left the other woman alone");
		h.Check(Urls(bea).Count(u => u.Contains("AppearanceLoader")) == 1 && Urls(bea).Any(u => u.StartsWith("ky1001.AppearanceLoader.28:")), "scene: the old AppearanceLoader was unloaded and ONE fresh .28 was loaded (" + string.Join(" ; ", Urls(bea).ToArray()) + ")");
		h.Check(Urls(man).Count == 0 && Urls(anna).All(u => !u.Contains("AppearanceLoader")), "...nothing was loaded on the man or the other woman");
		h.Check(FakeAppearanceLoader.Calls.Count == 1 && FakeAppearanceLoader.Calls[0] == "Load Appearance From Scene|Saves/scene/Z/Goth Mom.json|clear=True|cua=True|plugin=True|on=True", "scene: the template's switches were set and the scene load action ran with THIS file (" + string.Join(" ; ", FakeAppearanceLoader.Calls.ToArray()) + ")");

		// ---- a second look: the loader loaded last time is replaced, the file name changes
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j2", "scene", "Saves/scene/Z/Red Hood.json");
		h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1 && FakeAppearanceLoader.Calls[0].Contains("|Saves/scene/Z/Red Hood.json|") && Urls(bea).Count(u => u.Contains("AppearanceLoader")) == 1, "second scene: one loader, the new file (" + state + ": " + string.Join(" ; ", FakeAppearanceLoader.Calls.ToArray()) + ")");

		// ---- an appearance preset from a package
		FakeAppearanceLoader.Calls.Clear();
		string vap = "Damarmau.Talia.2:/Custom/Atom/Person/Appearance/Preset_DAMAR Talia standard v2 - 1.vap";
		st = Request(game, "j3", "vap", vap);
		h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1 && FakeAppearanceLoader.Calls[0].StartsWith("Load Appearance from VapPreset|" + vap + "|"), "appearance (.vap in a package): the VapPreset action ran with the package reference (" + state + ": " + string.Join(" ; ", FakeAppearanceLoader.Calls.ToArray()) + ")");

		// ---- target: the man is selected -> the last woman selected is used; a named atom wins
		h.Sc.selectedAtom = man;
		h.Step(1f);
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j4", "scene", "Saves/scene/Z/Goth Mom.json");
		h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && Urls(man).Count == 0 && Urls(bea).Count(u => u.Contains("AppearanceLoader")) == 1, "a man is selected: the woman selected last (Bea) gets it, the man is not touched (" + state + ")");
		st = Request(game, "j5", "scene", "Saves/scene/Z/Goth Mom.json", "Anna");
		h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && Urls(anna).Count(u => u.Contains("AppearanceLoader")) == 1 && !Urls(anna).Any(u => u.Contains("SolidNails")), "a request that names the atom ('Anna') goes to her (" + state + ")");
		st = Request(game, "j6", "scene", "Saves/scene/Z/Goth Mom.json", "Man");
		h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("not a female"), "naming the man is refused (" + state + ": " + msg + ")");

		// ---- refusals, each with a reason, and the queue keeps working afterwards
		st = Request(game, "j7", "scene", "Saves/scene/Z/Nope.json"); h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("cannot see"), "a file VaM cannot see is reported (" + msg + ")");
		st = Request(game, "j8", "scene", "C:/x/y.json"); h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("not a VaM file reference"), "a drive path is refused (" + msg + ")");
		st = Request(game, "j9", "scene", "Saves/../x.json"); h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error", "'..' in the path is refused (" + msg + ")");
		File.Move(uiap, uiap + ".off");
		st = Request(game, "j10", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("does not exist"), "a missing UIAssist file is reported (" + msg + ")");
		File.Move(uiap + ".off", uiap);
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j11", "scene", "Saves/scene/Z/Red Hood.json"); h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1, "...and the next request works again (" + state + ")");

		// ---- the template is read from the grid: change the grid, the next request follows (no restart)
		var j = JSON.Parse(File.ReadAllText(uiap));
		var steps = j["ButtonGrids"].AsArray[1]["Buttons"].AsArray[1]["ButtonOperations"].AsArray;
		steps[4]["PluginSettingComponent"]["targetParamNameOn"] = "No Actions available";   // the "Clear Old Custom Unity Asset" step no longer sets it
		File.WriteAllText(uiap, j.ToString());
		File.SetLastWriteTimeUtc(uiap, DateTime.UtcNow.AddSeconds(5));
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j12", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1 && FakeAppearanceLoader.Calls[0].Contains("clear=False"), "an edit of the Zaje grid in UIAssist changes what the next send does (" + string.Join(" ; ", FakeAppearanceLoader.Calls.ToArray()) + ")");

		// ---- requirements: the packages the file mentions are made available (switched-off ones through VPB) before the template runs
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Add("Foo.Disabled.1"); ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Add("Host.Pkg.1");
		string needsJson = "{ \"atoms\": [ { \"id\": \"Person\" } ] }";
		MVR.FileManagementSecure.FileManagerSecure.SimAddText("Host.Pkg.1:/Saves/scene/needs.json", needsJson);
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j15", "scene", "Host.Pkg.1:/Saves/scene/needs.json", "", new[] { "Host.Pkg.1|AddonPackages/keep/Host.Pkg.1.DISABLED", "Foo.Disabled.1|AddonPackages/x/Foo.Disabled.1.var", "Bar.Missing.2|AddonPackages/x/Bar.Missing.2.var", "Broken.Pkg.1|AddonPackages/x/Broken.Pkg.1.var" }); h.Step(6f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1, "a scene from a switched-off package still gets applied (" + state + ": " + msg + ")");
		h.Check(ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.Contains("Host.Pkg.1") && ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.Contains("Foo.Disabled.1"), "its own package and the switched-off package it mentions were loaded by the standalone hot loader (" + string.Join(", ", ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.ToArray()) + ")");
		h.Check(ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.Count == 2 && ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Paths.Contains("AddonPackages/x/Foo.Disabled.1.var"), "...each once, with the path Qvaro sent (nothing is scanned or guessed)");
		h.Check(msg.Contains("requirements (from Qvaro): 4 package(s)") && msg.Contains("2 hot-loaded") && msg.Contains("2 NOT loaded") && msg.Contains("Bar.Missing.2") && msg.Contains("Broken.Pkg.1 [VaM did not take it]"), "the result names what was loaded and what was not, and why (" + msg + ")");
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.Clear(); ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Paths.Clear();
		h.Set("Requirements", "HotLoad", "false");
		st = Request(game, "j16", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(4f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && !msg.Contains("requirements") && ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded.Count == 0, "Requirements.HotLoad off: nothing is registered or reported (" + msg + ")");
		h.Set("Requirements", "HotLoad", "true");
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Clear();

		// ---- closed loop: AppearanceLoader's own "Missing..." list is read, Qvaro names the packages, they are loaded and the look is loaded again
		var hl = ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Loaded;
		hl.Clear(); ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Paths.Clear();
		FakeAppearanceLoader.Wanted.Clear(); FakeAppearanceLoader.Have.Clear(); FakeAppearanceLoader.Calls.Clear();
		FakeAppearanceLoader.Wanted.Add("Custom/Hair/Female/X/hairx.vam"); FakeAppearanceLoader.Wanted.Add("Pkg.Y.1:/Custom/Atom/Person/Morphs/female/m.vmi");
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Add("Foo.Hair.1"); ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Add("Pkg.Y.1");
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Provides["Foo.Hair.1"] = new[] { "Custom/Hair/Female/X/hairx.vam" };
		ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Provides["Pkg.Y.1"] = new[] { "Pkg.Y.1:/Custom/Atom/Person/Morphs/female/m.vmi" };
		File.WriteAllText(Path.Combine(game, "Qvaro_Data", "applyvam_resolved_j20.json"), "{\"job\":\"j20\",\"round\":1,\"packages\":[{\"uid\":\"Foo.Hair.1\",\"path\":\"AddonPackages/x/Foo.Hair.1.DISABLED\"}]}");
		st = Request(game, "j20", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(20f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 2, "the look is loaded a second time after the missing items were fixed (" + state + ", loads=" + FakeAppearanceLoader.Calls.Count + ": " + msg + ")");
		h.Check(hl.Contains("Pkg.Y.1") && hl.Contains("Foo.Hair.1"), "the package a line named was found directly, the loose hair path through Qvaro's answer (" + string.Join(", ", hl.ToArray()) + ")");
		h.Check(msg.Contains("everything found after 1 retry round"), "the result says everything was found (" + msg + ")");
		h.Check(!File.Exists(Path.Combine(game, "Qvaro_Data", "applyvam_resolved_j20.json")) && !File.Exists(Path.Combine(game, "Qvaro_Data", "applyvam_resolve_j20.json")), "the look-up files are cleaned up");

		// Qvaro closed: nothing answers, the item stays missing and the result says so (no endless retry)
		hl.Clear(); FakeAppearanceLoader.Calls.Clear(); FakeAppearanceLoader.Have.Clear(); FakeAppearanceLoader.Wanted.Clear();
		FakeAppearanceLoader.Wanted.Add("Custom/Clothing/Female/Z/nowhere.vam");
		h.Set("ClosedLoop", "QvaroAnswerSeconds", "2");
		st = Request(game, "j21", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(15f);
		state = StateOf(st, out msg);
		h.Check(state == "done" && FakeAppearanceLoader.Calls.Count == 1 && msg.Contains("1 still missing (Custom/Clothing/Female/Z/nowhere.vam)"), "an item nobody can supply is reported, not retried forever (" + state + ", loads=" + FakeAppearanceLoader.Calls.Count + ": " + msg + ")");
		h.Set("ClosedLoop", "QvaroAnswerSeconds", "20");
		FakeAppearanceLoader.Wanted.Clear(); ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Off.Clear(); hl.Clear();

		// ---- clothing tab: no UIAssist template involved; a package that is not there is reported, the outfit is never touched on failure
		System.Reflection.MethodInfo same = null;
		foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { var ty = asm.GetType("ZeroT.QvaroAppearanceBridge.QvaroAppearanceBridgePlugin"); if (ty != null) same = ty.GetMethod("SamePath"); }
		Func<string, string, bool> SamePath = (x, y) => same != null && (bool)same.Invoke(null, new object[] { x, y });
		h.Check(SamePath("Pkg.Cloth.3:/Custom/Clothing/Female/A/a.vam", "pkg.cloth.latest:/custom/clothing/female/A/a.vam") &&
			!SamePath("Pkg.Cloth.3:/Custom/Clothing/Female/A/a.vam", "Other.Cloth.3:/Custom/Clothing/Female/A/a.vam") &&
			!SamePath("Pkg.Cloth.3:/Custom/Clothing/Female/A/a.vam", "Pkg.Cloth.3:/Custom/Clothing/Female/A/b.vam") &&
			SamePath("Custom/Clothing/Female/A/a.vam", "custom/clothing/female/a/A.vam"), "clothing items are matched by package name + file, whatever the version");
		FakeAppearanceLoader.Calls.Clear();
		MVR.FileManagementSecure.FileManagerSecure.SimAddText("Pkg.Cloth.1:/Custom/Clothing/Female/A/a.vam", "{}");
		st = Request(game, "j30", "clothing", "Pkg.Cloth.1:/Custom/Clothing/Female/A/a.vam"); h.Step(8f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("does not list this clothing item") && FakeAppearanceLoader.Calls.Count == 0, "a clothing item VaM cannot list is reported and nothing else runs (" + state + ": " + msg + ")");
		{
			string qf = Path.Combine(game, "Qvaro_Data", "applyvam_queue");
			MVR.FileManagementSecure.FileManagerSecure.SimAddText("Pkg.Cloth.1:/Custom/Clothing/Female/B/b.vam", "{}");
			var q = new JSONClass(); q["job"] = "j32"; q["kind"] = "clothing"; q["ref"] = "Pkg.Cloth.1:/Custom/Clothing/Female/A/a.vam"; q["title"] = "2 clothing items";
			var arr = new JSONArray(); foreach (string r in new[] { "Pkg.Cloth.1:/Custom/Clothing/Female/A/a.vam", "Pkg.Cloth.1:/Custom/Clothing/Female/B/b.vam", "Pkg.Cloth.1:/Custom/Clothing/Female/C/gone.vam" }) { var o = new JSONClass(); o["ref"] = r; o["uid"] = ""; arr.Add(o); }
			q["items"] = arr;
			File.WriteAllText(Path.Combine(qf, "j32.tmp"), q.ToString()); File.Move(Path.Combine(qf, "j32.tmp"), Path.Combine(qf, "j32.json"));
			h.Step(14f);
			state = StateOf(Path.Combine(game, "Qvaro_Data", "applyvam_status_j32.json"), out msg);
			h.Check(state == "error" && msg.Contains("none of the 3 items could be put on") && msg.Contains("a.vam") && msg.Contains("b.vam") && msg.Contains("gone.vam: VaM cannot see it"), "several selected clothing items are each tried and each failure named (" + state + ": " + msg + ")");
		}
		st = Request(game, "j31", "clothing", "Saves/scene/Z/Goth Mom.json"); h.Step(3f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("unknown kind"), "the clothing kind only takes .vam / .vap files (" + state + ": " + msg + ")");

		// ---- a request that sat there while VaM was not running is dropped, not applied
		FakeAppearanceLoader.Calls.Clear();
		st = Request(game, "j14", "scene", "Saves/scene/Z/Goth Mom.json");
		File.SetLastWriteTimeUtc(Path.Combine(game, "Qvaro_Data", "applyvam_queue", "j14.json"), DateTime.UtcNow.AddMinutes(-10));
		h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "error" && msg.Contains("older than") && FakeAppearanceLoader.Calls.Count == 0, "a 10-minute-old request is dropped with a reason (" + msg + ")");

		// ---- switched off: requests are left alone
		h.Set("General", "Active", "false");
		st = Request(game, "j13", "scene", "Saves/scene/Z/Goth Mom.json"); h.Step(2f);
		state = StateOf(st, out msg);
		h.Check(state == "none", "General.Active off: the request is not picked up");

		MVRPluginManager.SimLoader = null;
		try { Directory.Delete(game, true); } catch { }
	}
}
