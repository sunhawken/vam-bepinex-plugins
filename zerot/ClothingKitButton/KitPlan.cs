using System;
using System.Collections.Generic;
using SimpleJSON;

namespace ZeroT.ClothingKitButton
{
	// What the "+K" button puts on a clothing item, and the decision logic (no Unity types: it is tested on its own).
	//
	// The kit = the item's own plugin slots (its MVRPluginManager), in this order:
	//   1  Stopper.ClothingPluginManager      (manages the item's plugin list, adds the item's "Plugins" tab, saves the list with the scene)
	//   2  Regguise.CustomShaderLoader        (loads the stocking shader from Regguise.Shader_Stocking onto the item's materials)
	//   3  lulu.EZStocking                    (tearing / pulling; binds to the host clothing item by itself)
	// Same plugin URLs and the same settings shape as a ".clothingplugins" file (see Regguise's "Fishnet Body Suit Seamless.default.clothingplugins").
	internal enum Part { None, Stopper, ShaderLoader, EzStocking }

	internal sealed class SlotInfo
	{
		public string Uid;
		public string Url;
		public SlotInfo(string uid, string url) { Uid = uid; Url = url; }
	}

	internal sealed class KitPlan
	{
		public readonly List<string> Remove = new List<string>();   // slot uids to take out first
		public readonly List<Part> Add = new List<Part>();          // what to create, in this order
		public bool Complete { get { return Remove.Count == 0 && Add.Count == 0; } }
	}

	internal static class Kit
	{
		public static string StopperUrl = "Stopper.ClothingPluginManager.7:/Custom/Scripts/Stopper/ClothingPluginManager/ClothingPluginManager.cs";
		public static string ShaderLoaderUrl = "Regguise.CustomShaderLoader.11:/Custom/Scripts/Regguise/CustomShaderLoader/CustomShaderLoader.cslist";
		public static string EzStockingUrl = "lulu.EZStocking.4:/Custom/Scripts/lulu/EZStocking/EZStocking.cslist";
		public static string ShaderBundle = "Regguise.Shader_Stocking.3:/Custom/Assets/Guise/stocking.assetbundle";
		public static string ShaderProperties = "Regguise.Shader_Stocking.3:/Custom/Assets/Guise/Stocking.json";
		public static string ShaderName = "Stocking";

		// the package groups the kit uses and the file each one provides: with "newest version" on, the plugin asks VaM for the highest ENABLED
		// version of every group and builds the URLs from it (UseVersions); the URLs above are the fallback / the "newest off" values
		public const string StopperGroup = "Stopper.ClothingPluginManager";
		public const string ShaderLoaderGroup = "Regguise.CustomShaderLoader";
		public const string EzStockingGroup = "lulu.EZStocking";
		public const string ShaderPackGroup = "Regguise.Shader_Stocking";
		public const string StopperPath = "/Custom/Scripts/Stopper/ClothingPluginManager/ClothingPluginManager.cs";
		public const string ShaderLoaderPath = "/Custom/Scripts/Regguise/CustomShaderLoader/CustomShaderLoader.cslist";
		public const string EzStockingPath = "/Custom/Scripts/lulu/EZStocking/EZStocking.cslist";
		public const string ShaderBundlePath = "/Custom/Assets/Guise/stocking.assetbundle";
		public const string ShaderPropertiesPath = "/Custom/Assets/Guise/Stocking.json";

		// each argument is a package uid such as "lulu.EZStocking.4" (null / empty = keep the current URL of that part)
		public static void UseVersions(string stopperUid, string shaderLoaderUid, string ezStockingUid, string shaderPackUid)
		{
			if (!string.IsNullOrEmpty(stopperUid)) StopperUrl = stopperUid + ":" + StopperPath;
			if (!string.IsNullOrEmpty(shaderLoaderUid)) ShaderLoaderUrl = shaderLoaderUid + ":" + ShaderLoaderPath;
			if (!string.IsNullOrEmpty(ezStockingUid)) EzStockingUrl = ezStockingUid + ":" + EzStockingPath;
			if (!string.IsNullOrEmpty(shaderPackUid)) { ShaderBundle = shaderPackUid + ":" + ShaderBundlePath; ShaderProperties = shaderPackUid + ":" + ShaderPropertiesPath; }
		}

		public static string VersionsText()
		{
			return Short(StopperUrl) + ", " + Short(ShaderLoaderUrl) + ", " + Short(EzStockingUrl) + ", " + Short(ShaderBundle);
		}

		private static string Short(string url) { int i = url == null ? -1 : url.IndexOf(':'); return i > 0 ? url.Substring(0, i) : (url ?? ""); }

		public static string UrlOf(Part p)
		{
			switch (p)
			{
				case Part.Stopper: return StopperUrl;
				case Part.ShaderLoader: return ShaderLoaderUrl;
				case Part.EzStocking: return EzStockingUrl;
			}
			return "";
		}

		public static Part Classify(string url)
		{
			if (string.IsNullOrEmpty(url)) return Part.None;
			string u = url.Replace('\\', '/');
			if (u.IndexOf("ClothingPluginManager", StringComparison.OrdinalIgnoreCase) >= 0) return Part.Stopper;
			if (u.IndexOf("CustomShaderLoader", StringComparison.OrdinalIgnoreCase) >= 0) return Part.ShaderLoader;
			if (u.IndexOf("EZStocking", StringComparison.OrdinalIgnoreCase) >= 0) return Part.EzStocking;
			return Part.None;
		}

		private static bool SameUrl(string a, string b)
		{
			return string.Equals((a ?? "").Replace('\\', '/').Trim(), (b ?? "").Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase);
		}

		// what has to change so the item has exactly one of each part at the kit's version (Stopper: any version stays - it manages the list)
		public static KitPlan Make(IList<SlotInfo> slots)
		{
			KitPlan plan = new KitPlan();
			bool stopper = false;
			foreach (Part part in new Part[] { Part.ShaderLoader, Part.EzStocking })
			{
				int exact = 0;
				List<string> others = new List<string>();
				for (int i = 0; i < slots.Count; i++)
				{
					if (Classify(slots[i].Url) != part) continue;
					if (SameUrl(slots[i].Url, UrlOf(part)) && exact == 0) exact++;
					else others.Add(slots[i].Uid);   // another version, or a duplicate
				}
				plan.Remove.AddRange(others);
				if (exact == 0) plan.Add.Add(part);
			}
			for (int i = 0; i < slots.Count; i++) if (Classify(slots[i].Url) == Part.Stopper) { stopper = true; break; }
			if (!stopper) plan.Add.Insert(0, Part.Stopper);
			return plan;
		}

		// "take the kit off": the shader loader and EZStocking slots (Stopper stays: other plugins may rely on it)
		public static List<string> KitSlots(IList<SlotInfo> slots)
		{
			List<string> r = new List<string>();
			for (int i = 0; i < slots.Count; i++)
			{
				Part p = Classify(slots[i].Url);
				if (p == Part.ShaderLoader || p == Part.EzStocking) r.Add(slots[i].Uid);
			}
			return r;
		}

		// the CustomShaderLoader settings, as a ".clothingplugins" entry carries them: clothing mode, the Stocking shader from the bundle, every material slot on
		public static JSONClass ShaderLoaderConfig(string storeId)
		{
			JSONClass jc = new JSONClass();
			jc["id"] = storeId;
			jc["pluginMode"] = "clothing";
			jc["selectedShader"] = ShaderName;
			jc["Select Shader"] = ShaderName;
			jc["shaderBundle"] = ShaderBundle;
			jc["Load Shader Bundle"] = ShaderBundle;
			jc["shaderPropertiesFile"] = ShaderProperties;
			JSONArray slots = new JSONArray();
			for (int i = 0; i < 10; i++) slots.Add("true");
			jc["materialSlots"] = slots;
			JSONClass props = new JSONClass();   // Stocking.json's own defaults
			props["_MaxEdgeAlpha"] = "0.8";
			props["_EdgeColorDarken"] = "0.9";
			props["_EdgeThreshold"] = "0.3";
			props["_EdgeSmooth"] = "0.5";
			props["_AnisotropicStrength"] = "1";
			props["_AnisotropicOffset"] = "0";
			props["_AnisotropicFalloff"] = "5";
			props["_FilterCutoff"] = "0.5";
			jc["shaderProperties"] = props;
			return jc;
		}

		// the four files the kit reads: all must be registered packages, else nothing is changed
		public static string[] RequiredFiles()
		{
			return new string[] { StopperUrl, ShaderLoaderUrl, EzStockingUrl, ShaderBundle, ShaderProperties };
		}
	}
}
