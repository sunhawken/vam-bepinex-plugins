using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using SimpleJSON;

namespace ZeroT.QvaroAppearanceBridge
{
	public enum OpKind { Unload, Load, SetSettings, SetBoolTrue, Action, Unknown }

	public sealed class PluginVar
	{
		public string Name, Type, Value;
	}

	public sealed class PluginLoad
	{
		public string FilePath;
		public bool SingleInstance, UseLatest;
	}

	// one step of a UIAssist button ("Unload Specific Plugins", "Load Plugin(s)", "Set Plugin Settings", "Set Plugin Bool True", "Plugin Action")
	public sealed class Op
	{
		public OpKind Kind;
		public string RawType = "";
		public string PluginType = "";       // part of the plugin's url / script name the step is about
		public string Param = "";            // targetParamNameOn: the bool to set / the action to call
		public List<PluginVar> Vars = new List<PluginVar>();
		public List<PluginLoad> Loads = new List<PluginLoad>();
		public override string ToString() { return RawType + (PluginType.Length > 0 ? " " + PluginType : "") + (Param.Length > 0 && Param != "No Actions available" ? " [" + Param + "]" : ""); }
	}

	// What "send to VaM" does, read from a UIAssist grid (the user's "Zaje" grid) instead of being hard-coded:
	// the grid's character buttons are all the same steps with a different look; one of them is the template and only the
	// look's file name is swapped. The steps themselves (which plugins to unload, which version of AppearanceLoader to load,
	// which of its switches to set) stay exactly as the user built them in UIAssist.
	public static class Template
	{
		public const string FilenameVar = "Set Appearance Filename";
		public const string ActionScene = "Load Appearance From Scene";
		public const string ActionVap = "Load Appearance from VapPreset";
		public const string ActionJson = "Load Appearance from JsonPreset";

		private static string S(JSONNode n, string key) { JSONNode v = n == null ? null : n[key]; return v == null || v.Value == null ? "" : v.Value; }
		private static bool B(JSONNode n, string key) { return string.Equals(S(n, key), "true", StringComparison.OrdinalIgnoreCase); }

		public static JSONNode GridOf(JSONNode root, string label)
		{
			JSONArray grids = root == null ? null : root["ButtonGrids"].AsArray;
			if (grids == null) return null;
			for (int i = 0; i < grids.Count; i++) if (string.Equals(S(grids[i], "gridLabel"), label, StringComparison.OrdinalIgnoreCase)) return grids[i];
			return null;
		}

		public static List<Op> ParseButton(JSONNode button)
		{
			List<Op> ops = new List<Op>();
			JSONArray arr = button == null ? null : button["ButtonOperations"].AsArray;
			if (arr == null) return ops;
			for (int i = 0; i < arr.Count; i++)
			{
				JSONNode o = arr[i];
				Op op = new Op();
				op.RawType = S(o, "buttonType");
				switch (op.RawType)
				{
					case "Unload Specific Plugins": op.Kind = OpKind.Unload; break;
					case "Load Plugin(s)": op.Kind = OpKind.Load; break;
					case "Set Plugin Settings": op.Kind = OpKind.SetSettings; break;
					case "Set Plugin Bool True": op.Kind = OpKind.SetBoolTrue; break;
					case "Plugin Action": op.Kind = OpKind.Action; break;
					default: op.Kind = OpKind.Unknown; break;
				}
				JSONNode ps = o["PluginSettingComponent"];
				if (ps != null)
				{
					op.PluginType = S(ps, "pluginType");
					op.Param = S(ps, "targetParamNameOn");
					JSONArray vars = ps["pluginVariablesOn"]["pluginVariables"].AsArray;
					for (int v = 0; vars != null && v < vars.Count; v++)
					{
						JSONNode pv = vars[v];
						string type = S(pv, "pluginVarType");
						string val = type == "BOOL" ? S(pv, "pluginVarBoolValue") : S(pv, "pluginVarStringValue");
						if (val.Length == 0 && type == "FLOAT") val = S(pv, "pluginVarFloatValue");
						op.Vars.Add(new PluginVar { Name = S(pv, "pluginVarName"), Type = type, Value = val });
					}
				}
				JSONNode pl = o["PluginLoadComponent"];
				if (pl != null)
				{
					bool latest = B(pl, "useLatestVAR");
					JSONArray loads = pl["pluginLoads"].AsArray;
					for (int v = 0; loads != null && v < loads.Count; v++)
						op.Loads.Add(new PluginLoad { FilePath = S(loads[v], "filePath"), SingleInstance = B(loads[v], "singleInstancePerAtom"), UseLatest = latest });
				}
				ops.Add(op);
			}
			return ops;
		}

		// "auto": the first button that loads AppearanceLoader and calls one of its load actions (prefers the plain 10-step ones, not
		// the buttons that carry extras such as an outfit apply). "#12" = the 12th button (1-based). Anything else = the thumbnail's
		// file name (Goth Mom) or the button's label.
		public static JSONNode FindButton(JSONNode grid, string selector, out string name)
		{
			name = "";
			JSONArray buttons = grid == null ? null : grid["Buttons"].AsArray;
			if (buttons == null) return null;
			selector = (selector ?? "auto").Trim();
			if (selector.StartsWith("#"))
			{
				int n;
				if (int.TryParse(selector.Substring(1), out n) && n >= 1 && n <= buttons.Count) { name = Describe(buttons[n - 1], n - 1); return buttons[n - 1]; }
				return null;
			}
			JSONNode best = null; int bestIndex = -1;
			for (int i = 0; i < buttons.Count; i++)
			{
				JSONNode b = buttons[i];
				if (selector.Length > 0 && !string.Equals(selector, "auto", StringComparison.OrdinalIgnoreCase))
				{
					string tex = S(b["ButtonSkin"]["buttonSkinOnParams"], "customTextureURL").Replace('\\', '/');
					int slash = tex.LastIndexOf('/'); if (slash >= 0) tex = tex.Substring(slash + 1);
					int dot = tex.LastIndexOf('.'); if (dot > 0) tex = tex.Substring(0, dot);
					if (string.Equals(tex, selector, StringComparison.OrdinalIgnoreCase) || string.Equals(S(b, "buttonLabelOn"), selector, StringComparison.OrdinalIgnoreCase)) { name = Describe(b, i); return b; }
					continue;
				}
				List<Op> ops = ParseButton(b);
				if (!IsAppearanceTemplate(ops)) continue;
				if (best == null || (ops.Count == 10 && ParseButton(best).Count != 10)) { best = b; bestIndex = i; }
				if (ops.Count == 10) break;
			}
			if (best != null) name = Describe(best, bestIndex);
			return best;
		}

		private static string Describe(JSONNode b, int index)
		{
			string tex = S(b["ButtonSkin"]["buttonSkinOnParams"], "customTextureURL").Replace('\\', '/');
			int slash = tex.LastIndexOf('/'); if (slash >= 0) tex = tex.Substring(slash + 1);
			string lbl = S(b, "buttonLabelOn");
			return "#" + (index + 1) + " " + (lbl.Length > 0 ? lbl : tex);
		}

		public static bool IsAppearanceTemplate(List<Op> ops)
		{
			bool load = false, action = false;
			foreach (Op o in ops)
			{
				if (o.Kind == OpKind.Load) foreach (PluginLoad l in o.Loads) if (l.FilePath.IndexOf("AppearanceLoader", StringComparison.OrdinalIgnoreCase) >= 0) load = true;
				if (o.Kind == OpKind.Action && o.Param.StartsWith("Load Appearance", StringComparison.OrdinalIgnoreCase)) action = true;
			}
			return load && action;
		}

		public static string ActionFor(string kind)
		{
			switch (kind)
			{
				case "vap": return ActionVap;
				case "json": return ActionJson;
				default: return ActionScene;
			}
		}

		// the template with this one look in it: the file name goes into every "Set Appearance Filename" and the load action becomes the
		// one for the kind of file (a scene, a .vap appearance preset or a .json appearance preset)
		public static List<Op> Fill(List<Op> template, string kind, string reference)
		{
			List<Op> r = new List<Op>();
			foreach (Op o in template)
			{
				Op c = new Op { Kind = o.Kind, RawType = o.RawType, PluginType = o.PluginType, Param = o.Param };
				foreach (PluginVar v in o.Vars) c.Vars.Add(new PluginVar { Name = v.Name, Type = v.Type, Value = v.Name == FilenameVar ? reference : v.Value });
				foreach (PluginLoad l in o.Loads) c.Loads.Add(new PluginLoad { FilePath = l.FilePath, SingleInstance = l.SingleInstance, UseLatest = l.UseLatest });
				if (c.Kind == OpKind.Action && c.Param.StartsWith("Load Appearance", StringComparison.OrdinalIgnoreCase)) c.Param = ActionFor(kind);
				r.Add(c);
			}
			return r;
		}

		// which kind of file is it, and is the reference sane?   kind: scene | vap | json
		public static string KindOf(string reference, string hint)
		{
			string r = (reference ?? "").ToLowerInvariant();
			if (hint == "clothing") return r.EndsWith(".vam") || r.EndsWith(".vap") ? "clothing" : "";   // the clothing tab: one item / preset, no UIAssist template
			if (r.EndsWith(".vap")) return "vap";
			if (hint == "scene" || r.Contains("/saves/scene/") || r.StartsWith("saves/") || r.Contains(":/saves/")) return "scene";
			if (r.EndsWith(".json")) return "json";
			return "";
		}

		public static bool SaneReference(string reference)
		{
			if (string.IsNullOrEmpty(reference)) return false;
			string r = reference.Replace('\\', '/');
			if (r.Contains("..") || r.StartsWith("/") || Regex.IsMatch(r, "^[A-Za-z]:[^/]")) return false;
			if (Regex.IsMatch(r, "^[A-Za-z]:/")) return false;   // a drive path, not a VaM reference
			return true;
		}

		// "Author.Package.12:/Custom/x.vap" for a package item, the plain relative path for a local one
		public static string Reference(string packageId, string path)
		{
			string p = (path ?? "").Replace('\\', '/').TrimStart('/');
			return string.IsNullOrEmpty(packageId) ? p : packageId + ":/" + p;
		}

		// "ky1001.AppearanceLoader.28:/Custom/..." -> group "ky1001.AppearanceLoader", version "28", inner path
		private static readonly Regex FileRef = new Regex(@"^(?<g>.+?)\.(?<v>\d+|latest):(?<p>.*)$", RegexOptions.Compiled);

		public static string LatestFile(string filePath, Func<string, string> newestUidOfGroup)
		{
			Match m = FileRef.Match(filePath ?? "");
			if (!m.Success) return filePath;
			string uid = null;
			try { uid = newestUidOfGroup(m.Groups["g"].Value); } catch { }
			return string.IsNullOrEmpty(uid) ? filePath : uid + ":" + m.Groups["p"].Value;
		}

		public static string GroupOf(string filePath)
		{
			Match m = FileRef.Match(filePath ?? "");
			return m.Success ? m.Groups["g"].Value : "";
		}

		// the packages a scene / appearance file needs: every "Author.Package.N:/..." (also .latest and .minN) it mentions, in order of first appearance
		private static readonly Regex PackageRef = new Regex("\"(?<u>[^\"\\\\/:\\r\\n]{1,120}?\\.(?:\\d+|latest|min\\d+)):/", RegexOptions.Compiled | RegexOptions.IgnoreCase);

		public static List<string> RequiredPackages(string text, int max)
		{
			List<string> r = new List<string>();
			if (string.IsNullOrEmpty(text)) return r;
			HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (Match m = PackageRef.Match(text); m.Success && r.Count < max; m = m.NextMatch())
			{
				string u = m.Groups["u"].Value.Trim();
				if (u.Length == 0 || u.Equals("SELF", StringComparison.OrdinalIgnoreCase) || u.IndexOf('.') < 0) continue;
				if (seen.Add(u)) r.Add(u);
			}
			return r;
		}

		// "Author.Pkg.12" -> group "Author.Pkg", version "12" (or "latest" / "min3")
		public static bool SplitUid(string uid, out string group, out string version)
		{
			group = version = "";
			int i = (uid ?? "").LastIndexOf('.');
			if (i <= 0 || i >= uid.Length - 1) return false;
			group = uid.Substring(0, i); version = uid.Substring(i + 1);
			return true;
		}

		// "Author.Pkg.12:/Saves/x.json" -> "Author.Pkg.12", a local path -> ""
		public static string HostUid(string reference)
		{
			int i = (reference ?? "").IndexOf(":/", StringComparison.Ordinal);
			return i > 0 ? reference.Substring(0, i) : "";
		}

		// does a plugin slot belong to a step's "pluginType"? (its url, or the script's type name, contains it)
		public static bool Matches(string pluginType, string url, string scriptTypeName)
		{
			if (string.IsNullOrEmpty(pluginType)) return false;
			string u = (url ?? "").Replace('\\', '/');
			return u.IndexOf(pluginType, StringComparison.OrdinalIgnoreCase) >= 0 || (scriptTypeName ?? "").IndexOf(pluginType, StringComparison.OrdinalIgnoreCase) >= 0;
		}
	}
}
