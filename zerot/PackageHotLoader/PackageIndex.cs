using System;
using System.Collections.Generic;

namespace ZeroT.PackageHotLoader
{
	public enum Outcome { Missing, Exact, Newer }

	public sealed class Found
	{
		public string Path;        // the file on disk
		public string Uid;         // "Author.Package.12"
		public bool Disabled;      // true: it is a switched-off copy (.DISABLED / .var.disabled), not a plain .var
		public Outcome How;        // Exact = the version asked for (or the newest for .latest), Newer = the exact one is not on disk, a higher one stands in
	}

	// Which packages exist on disk, by uid, and which file to use for a request such as "Author.Pkg.38", "Author.Pkg.latest" or "Author.Pkg.min3".
	// Pure logic (no VaM types): the plugin feeds it the files of AddonPackages, tests feed it names.
	public sealed class PackageIndex
	{
		private sealed class Entry { public string Path; public bool Disabled; }

		// group "Author.Pkg" -> version -> the best file for that version (a plain .var beats a switched-off copy)
		private readonly Dictionary<string, SortedDictionary<int, Entry>> groups = new Dictionary<string, SortedDictionary<int, Entry>>(StringComparer.OrdinalIgnoreCase);
		public int Count { get; private set; }

		// "Author.Pkg.12.var", "Author.Pkg.12.DISABLED", "Author.Pkg.12.var.disabled" (any case). Not: .par2 recovery files, other extensions.
		public static bool TryParseFileName(string fileName, out string group, out int version, out bool disabled)
		{
			group = null; version = 0; disabled = false;
			if (string.IsNullOrEmpty(fileName)) return false;
			string n = fileName;
			int slash = Math.Max(n.LastIndexOf('/'), n.LastIndexOf((char)92));
			if (slash >= 0) n = n.Substring(slash + 1);
			string stem;
			if (n.EndsWith(".var.disabled", StringComparison.OrdinalIgnoreCase)) { stem = n.Substring(0, n.Length - 13); disabled = true; }
			else if (n.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) { stem = n.Substring(0, n.Length - 9); disabled = true; }
			else if (n.EndsWith(".var", StringComparison.OrdinalIgnoreCase)) stem = n.Substring(0, n.Length - 4);
			else return false;
			int dot = stem.LastIndexOf('.');
			if (dot <= 0 || dot >= stem.Length - 1) return false;
			if (!int.TryParse(stem.Substring(dot + 1), out version) || version < 0) return false;
			group = stem.Substring(0, dot);
			// VaM's uid is Author.Package.Version: exactly three parts
			if (group.Split('.').Length != 2 || group.StartsWith(".") || group.EndsWith(".")) return false;
			return true;
		}

		public bool Add(string path)
		{
			string group; int version; bool disabled;
			if (!TryParseFileName(path, out group, out version, out disabled)) return false;
			SortedDictionary<int, Entry> g;
			if (!groups.TryGetValue(group, out g)) { g = new SortedDictionary<int, Entry>(); groups[group] = g; }
			Entry e;
			if (g.TryGetValue(version, out e)) { if (e.Disabled && !disabled) { e.Path = path; e.Disabled = false; } return true; }
			g[version] = new Entry { Path = path, Disabled = disabled };
			Count++;
			return true;
		}

		// uid as it appears in a scene: "Author.Pkg.38", "Author.Pkg.latest", "Author.Pkg.min3"
		public Found Resolve(string uid)
		{
			string group, v;
			int i = (uid ?? "").LastIndexOf('.');
			if (i <= 0 || i >= uid.Length - 1) return null;
			group = uid.Substring(0, i); v = uid.Substring(i + 1);
			SortedDictionary<int, Entry> g;
			if (!groups.TryGetValue(group, out g) || g.Count == 0) return null;
			int newest = -1; foreach (int k in g.Keys) newest = k;
			int want; Outcome how = Outcome.Exact;
			if (v.Equals("latest", StringComparison.OrdinalIgnoreCase)) want = newest;
			else if (v.StartsWith("min", StringComparison.OrdinalIgnoreCase))
			{
				int min;
				if (!int.TryParse(v.Substring(3), out min)) return null;
				if (newest < min) return null;
				want = newest;
			}
			else
			{
				if (!int.TryParse(v, out want)) return null;
				if (!g.ContainsKey(want))
				{
					// not on disk: a HIGHER version may stand in (a lower one would lack what the scene needs)
					int next = -1; foreach (int k in g.Keys) if (k > want) { next = k; break; }
					if (next < 0) return null;
					want = next; how = Outcome.Newer;
				}
			}
			Entry e = g[want];
			return new Found { Path = e.Path, Uid = group + "." + want, Disabled = e.Disabled, How = how };
		}
	}
}
