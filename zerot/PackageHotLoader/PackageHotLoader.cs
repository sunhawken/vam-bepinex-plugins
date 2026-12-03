using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using MVR.FileManagement;
using UnityEngine;

namespace ZeroT.PackageHotLoader
{
	// Makes a package available to the RUNNING VaM without a restart or a rescan, also when it is switched off (.DISABLED / .var.disabled).
	// Standalone: it needs nothing but VaM itself. Other plugins (ZeroT.QvaroAppearanceBridge) call
	//     ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Ensure("Author.Pkg.12")      (also "Author.Pkg.latest", "Author.Pkg.min3")
	// from the main thread and get one of:
	//     "have"             VaM already has it
	//     "have:<uid>"       VaM already has a higher version that stands in for a version that is not on disk
	//     "loaded:<uid>"     it was registered now (a switched-off copy is registered through a hard link; the archive itself is never renamed or touched)
	//     "substituted:<uid>" the version asked for is not on disk, the higher one named was registered instead
	//     "missing"          no such package (or no usable version) in AddonPackages
	//     "failed:<why>"     found, but VaM refused it
	//
	// How: VaM's FileManager.RegisterPackage(path) (protected: called by reflection) puts the package into its tables; a switched-off archive
	// cannot be given to VaM under its own name (its uid parser rejects it), so a hard link "<uid>.var" to the same bytes is registered.
	// VPB, when installed, blocks registrations it did not make (its scan filter); the standalone raises VPB's own "allow" flag around the call.
	[BepInPlugin("com.zerot.packagehotloader", "Package Hot Loader", "1.0.0")]
	public sealed class PackageHotLoaderPlugin : BaseUnityPlugin
	{
		private const string LinkDir = "Cache/ZeroT_HotLoad";

		private static PackageHotLoaderPlugin instance;
		private ConfigEntry<bool> cfgActive, cfgCopyFallback;
		private ConfigEntry<float> cfgPrebuild;
		private string vamRoot;
		private PackageIndex index;
		private readonly object indexLock = new object();
		private bool indexBuilding;
		private DateTime indexBuiltAt = DateTime.MinValue;
		private readonly Dictionary<string, string> linkByArchive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

		private void Awake()
		{
			instance = this;
			cfgActive = Config.Bind<bool>("General", "Active", true, "Answer Ensure() calls from other plugins.");
			cfgCopyFallback = Config.Bind<bool>("General", "CopyWhenLinkFails", true, "A switched-off archive on another drive than <VaM>/Cache cannot be hard-linked: copy it there instead (slow for big packages).");
			cfgPrebuild = Config.Bind<float>("Index", "PrebuildDelaySeconds", 45f, "Seconds after start before the list of packages on disk is built in the background (it is also built on first use).");
			try { vamRoot = Directory.GetParent(Application.dataPath).FullName; } catch { vamRoot = null; }
			if (vamRoot == null) { Logger.LogWarning("Package Hot Loader: cannot find the VaM folder."); return; }
			float delay = Mathf.Max(0f, cfgPrebuild.Value);
			ThreadPool.QueueUserWorkItem(_ => { try { Thread.Sleep((int)(delay * 1000f)); BuildIndex(); } catch (Exception e) { Logger.LogWarning("Package Hot Loader: index: " + e.Message); } });
		}

		// ------------------------------------------------------------------ the list of packages on disk
		private PackageIndex BuildIndex()
		{
			lock (indexLock)
			{
				if (index != null && (DateTime.UtcNow - indexBuiltAt).TotalSeconds < 120) return index;
				DateTime t0 = DateTime.UtcNow;
				PackageIndex fresh = new PackageIndex();
				foreach (string sub in new string[] { "AddonPackages", "AllPackages" })
				{
					string dir = Path.Combine(vamRoot, sub);
					if (!Directory.Exists(dir)) continue;
					try
					{
						foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) fresh.Add(f);
					}
					catch (Exception e) { Logger.LogWarning("Package Hot Loader: scanning " + dir + ": " + e.Message); }
				}
				index = fresh; indexBuiltAt = DateTime.UtcNow;
				Logger.LogInfo("Package Hot Loader: " + fresh.Count + " package file(s) indexed in " + (int)(DateTime.UtcNow - t0).TotalMilliseconds + " ms");
				return index;
			}
		}

		// ------------------------------------------------------------------ what VaM has
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool VaMHas(string uid)
		{
			try { return FileManager.GetPackage(uid) != null; } catch { return false; }
		}

		private static readonly MethodInfo RegisterMethod = FindRegister();
		private static MethodInfo FindRegister()
		{
			try
			{
				MethodInfo m = typeof(FileManager).GetMethod("RegisterPackage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy, null, new Type[] { typeof(string) }, null);
				return m;
			}
			catch { return null; }
		}

		// VPB's scan filter drops registrations unless this is set
		private static FieldInfo vpbAllow;
		private static bool vpbLooked;
		private static FieldInfo VpbAllowField()
		{
			if (vpbLooked) return vpbAllow;
			vpbLooked = true;
			try
			{
				foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					Type t = null;
					try { t = asm.GetType("VPB.VamOnDemandLoader", false); } catch { }
					if (t == null) continue;
					vpbAllow = t.GetField("s_AllowRegistration", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					break;
				}
			}
			catch { }
			return vpbAllow;
		}

		private string Rel(string full)
		{
			string f = Path.GetFullPath(full).Replace((char)92, '/');
			string r = vamRoot.Replace((char)92, '/').TrimEnd('/') + "/";
			return f.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? f.Substring(r.Length) : f;
		}

		// the file VaM can be given: a plain .var as it is, a switched-off archive as a "<uid>.var" hard link (or copy) under Cache
		private string Registrable(Found hit, out string why)
		{
			why = null;
			if (!hit.Disabled) return Rel(hit.Path);
			lock (linkByArchive)
			{
				string cached;
				if (linkByArchive.TryGetValue(hit.Path, out cached) && File.Exists(Path.Combine(vamRoot, cached))) return cached;
				try
				{
					string dir = Path.Combine(vamRoot, LinkDir.Replace('/', Path.DirectorySeparatorChar));
					Directory.CreateDirectory(dir);
					string link = Path.Combine(dir, hit.Uid + ".var");
					if (File.Exists(link) && new FileInfo(link).Length != new FileInfo(hit.Path).Length) File.Delete(link);   // a stale one from another archive of the same uid
					if (!File.Exists(link))
					{
						if (!CreateHardLinkW(Path.GetFullPath(link), Path.GetFullPath(hit.Path), IntPtr.Zero))
						{
							if (!cfgCopyFallback.Value) { why = "hard link failed (win32 " + Marshal.GetLastWin32Error() + ") and copying is off"; return null; }
							File.Copy(hit.Path, link);
						}
					}
					string rel = Rel(link);
					linkByArchive[hit.Path] = rel;
					return rel;
				}
				catch (Exception e) { why = e.Message; return null; }
			}
		}

		// ------------------------------------------------------------------ the API
		public static string Ensure(string uid)
		{
			PackageHotLoaderPlugin p = instance;
			if (p == null || !p.cfgActive.Value || p.vamRoot == null) return "failed:Package Hot Loader is not running";
			try { return p.EnsureCore(uid); }
			catch (Exception e) { return "failed:" + (e.InnerException ?? e).Message; }
		}

		private string EnsureCore(string uid)
		{
			if (string.IsNullOrEmpty(uid)) return "missing";
			if (VaMHas(uid)) return "have";
			string group, version;
			int dot = uid.LastIndexOf('.');
			if (dot <= 0) return "missing";
			group = uid.Substring(0, dot); version = uid.Substring(dot + 1);
			int v;
			bool exact = int.TryParse(version, out v);

			PackageIndex idx = BuildIndex();
			Found hit = idx.Resolve(uid);
			if (hit == null && (DateTime.UtcNow - indexBuiltAt).TotalSeconds > 10)
			{
				lock (indexLock) { index = null; }   // a file may have appeared since the list was made
				hit = BuildIndex().Resolve(uid);
			}
			if (hit == null) return "missing";
			if (VaMHas(hit.Uid)) return hit.How == Outcome.Newer ? "have:" + hit.Uid : "have";

			if (RegisterMethod == null) return "failed:this VaM has no FileManager.RegisterPackage";
			string why;
			string reg = Registrable(hit, out why);
			if (reg == null) return "failed:" + why;
			FieldInfo allow = VpbAllowField();
			try
			{
				if (allow != null) allow.SetValue(null, true);
				RegisterMethod.Invoke(null, new object[] { reg });
			}
			catch (Exception e) { return "failed:" + (e.InnerException ?? e).Message; }
			finally { if (allow != null) { try { allow.SetValue(null, false); } catch { } } }
			if (!VaMHas(hit.Uid)) return "failed:VaM did not take " + reg;
			Logger0("registered " + hit.Uid + " from " + reg + (hit.Disabled ? " (switched-off archive)" : ""));
			return hit.How == Outcome.Newer ? "substituted:" + hit.Uid : "loaded:" + hit.Uid;
		}

		private static void Logger0(string m) { if (instance != null) instance.Logger.LogInfo("Package Hot Loader: " + m); }
	}
}
