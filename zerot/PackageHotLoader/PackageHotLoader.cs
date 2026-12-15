using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using MVR.FileManagement;
using UnityEngine;

namespace ZeroT.PackageHotLoader
{
	// Makes a package available to the RUNNING VaM without a restart or a rescan, also when it is switched off (.DISABLED / .var.disabled).
	// Standalone and index-free: the caller (Qvaro, from its own catalog, at click time) says which file is the package. Other plugins call
	//     ZeroT.PackageHotLoader.PackageHotLoaderPlugin.Ensure("Author.Pkg.12", "AddonPackages/dir/Author.Pkg.12.var")
	// from the main thread and get one of:
	//     "have"             VaM already has it
	//     "loaded:<uid>"     it was registered now (a switched-off copy is registered through a hard link; the archive itself is never renamed or touched)
	//     "missing"          the path is not an existing file under AddonPackages/ or AllPackages/
	//     "failed:<why>"     found, but VaM refused it
	//
	// How: VaM's FileManager.RegisterPackage(path) (protected: called by reflection) puts the package into its tables; a switched-off archive
	// cannot be given to VaM under its own name (its uid parser rejects it), so a hard link "<uid>.var" to the same bytes is registered.
	// VPB, when installed, blocks registrations it did not make (its scan filter); the loader raises VPB's own "allow" flag around the call.
	[BepInPlugin("com.zerot.packagehotloader", "Package Hot Loader", "2.0.0")]
	public sealed class PackageHotLoaderPlugin : BaseUnityPlugin
	{
		private const string LinkDir = "Cache/ZeroT_HotLoad";

		private static PackageHotLoaderPlugin instance;
		private ConfigEntry<bool> cfgActive, cfgCopyFallback;
		private string vamRoot;
		private readonly Dictionary<string, string> linkByArchive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

		private void Awake()
		{
			instance = this;
			cfgActive = Config.Bind<bool>("General", "Active", true, "Answer Ensure() calls from other plugins.");
			cfgCopyFallback = Config.Bind<bool>("General", "CopyWhenLinkFails", true, "A switched-off archive on another drive than <VaM>/Cache cannot be hard-linked: copy it there instead (slow for big packages).");
			try { vamRoot = Directory.GetParent(Application.dataPath).FullName; } catch { vamRoot = null; }
			if (vamRoot == null) Logger.LogWarning("Package Hot Loader: cannot find the VaM folder.");
		}

		// ------------------------------------------------------------------ what VaM has
		// "VaM can really read this package": it is registered, switched on, and is not a placeholder for a .DISABLED archive
		// (VPB lists those without indexing their files, so a bare GetPackage() != null is not enough: the hair/clothing/morphs inside would still be "missing")
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static bool VaMHas(string uid)
		{
			try
			{
				VarPackage p = FileManager.GetPackage(uid);
				if (p == null || !p.Enabled) return false;
				return p.Path == null || !p.Path.EndsWith(".DISABLED", StringComparison.OrdinalIgnoreCase);
			}
			catch { return false; }
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static VarPackage Stub(string uid)
		{
			try { return FileManager.GetPackage(uid); } catch { return null; }
		}

		// VPB (when installed) has its own on-demand registration: it knows its refresh/whitelist state, so it goes first
		private static Type vpbLoaderType;
		private static bool vpbLoaderLooked;
		public static Type VpbLoader()
		{
			if (vpbLoaderLooked) return vpbLoaderType;
			vpbLoaderLooked = true;
			try
			{
				foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					try { vpbLoaderType = asm.GetType("VPB.VamOnDemandLoader", false); } catch { }
					if (vpbLoaderType != null) break;
				}
			}
			catch { }
			return vpbLoaderType;
		}

		private static void VpbRegister(string uid)
		{
			Type t = VpbLoader();
			if (t == null) return;
			try
			{
				MethodInfo reg = t.GetMethod("TryRegisterPackageOnDemand", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string), typeof(bool) }, null);
				if (reg != null) reg.Invoke(null, new object[] { uid, false });
				MethodInfo flush = t.GetMethod("FlushPendingRegistrationsNow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
				if (flush != null) flush.Invoke(null, new object[] { 4096 });
			}
			catch { }
		}

		private static readonly MethodInfo RegisterMethod = FindRegister();
		private static MethodInfo FindRegister()
		{
			try
			{
				return typeof(FileManager).GetMethod("RegisterPackage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy, null, new Type[] { typeof(string) }, null);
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
		private string Registrable(string path, string uid, bool disabled, out string why)
		{
			why = null;
			if (!disabled) return Rel(path);
			lock (linkByArchive)
			{
				string cached;
				if (linkByArchive.TryGetValue(path, out cached) && File.Exists(Path.Combine(vamRoot, cached))) return cached;
				try
				{
					string dir = Path.Combine(vamRoot, LinkDir.Replace('/', Path.DirectorySeparatorChar));
					Directory.CreateDirectory(dir);
					string link = Path.Combine(dir, uid + ".var");
					if (File.Exists(link) && new FileInfo(link).Length != new FileInfo(path).Length) File.Delete(link);   // a stale one from another archive of the same uid
					if (!File.Exists(link))
					{
						if (!CreateHardLinkW(Path.GetFullPath(link), Path.GetFullPath(path), IntPtr.Zero))
						{
							if (!cfgCopyFallback.Value) { why = "hard link failed (win32 " + Marshal.GetLastWin32Error() + ") and copying is off"; return null; }
							File.Copy(path, link);
						}
					}
					string rel = Rel(link);
					linkByArchive[path] = rel;
					return rel;
				}
				catch (Exception e) { why = e.Message; return null; }
			}
		}

		// ------------------------------------------------------------------ the API
		public static string Ensure(string uid, string relPath)
		{
			PackageHotLoaderPlugin p = instance;
			if (p == null || !p.cfgActive.Value || p.vamRoot == null) return "failed:Package Hot Loader is not running";
			try { return p.EnsureCore(uid, relPath); }
			catch (Exception e) { return "failed:" + (e.InnerException ?? e).Message; }
		}

		private string EnsureCore(string uid, string relPath)
		{
			if (string.IsNullOrEmpty(uid)) return "missing";
			if (VaMHas(uid)) return "have";
			VpbRegister(uid);
			if (VaMHas(uid)) { if (instance != null) instance.Logger.LogInfo("Package Hot Loader: " + uid + " registered through VPB"); return "loaded:" + uid; }
			if (string.IsNullOrEmpty(relPath)) return "missing";   // no file named by the caller: only VPB (which keeps its own index) could have found it
			string rp = relPath.Replace((char)92, '/').TrimStart('/');
			if (rp.IndexOf("..", StringComparison.Ordinal) >= 0) return "missing";
			if (!rp.StartsWith("AddonPackages/", StringComparison.OrdinalIgnoreCase) && !rp.StartsWith("AllPackages/", StringComparison.OrdinalIgnoreCase)) return "missing";
			string full = Path.Combine(vamRoot, rp.Replace('/', Path.DirectorySeparatorChar));
			if (!File.Exists(full)) return "missing";
			bool disabled = !rp.EndsWith(".var", StringComparison.OrdinalIgnoreCase);

			if (RegisterMethod == null) return "failed:this VaM has no FileManager.RegisterPackage";
			string why;
			string reg = Registrable(full, uid, disabled, out why);
			if (reg == null) return "failed:" + why;
			VarPackage stub = Stub(uid);
			if (stub != null && !stub.Enabled) return "failed:" + uid + " is switched off by a .var.disabled marker next to it (switch it on in VaM's package manager or in Qvaro)";
			FieldInfo allow = VpbAllowField();
			try
			{
				if (stub != null) FileManager.UnregisterPackage(stub);   // a placeholder for the .DISABLED archive: VaM refuses a second package with the same uid
				if (allow != null) allow.SetValue(null, true);
				RegisterMethod.Invoke(null, new object[] { reg });
			}
			catch (Exception e) { return "failed:" + (e.InnerException ?? e).Message; }
			finally { if (allow != null) { try { allow.SetValue(null, false); } catch { } } }
			if (!VaMHas(uid)) return "failed:VaM did not take " + reg;
			if (instance != null) instance.Logger.LogInfo("Package Hot Loader: registered " + uid + " from " + reg + (disabled ? " (switched-off archive)" : ""));
			return "loaded:" + uid;
		}
	}
}
