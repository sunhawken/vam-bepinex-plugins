using System.Collections.Generic;

// stands in for the internal VPB.VamOnDemandLoader of the real VPB.dll: the one lookup the AppearanceLoader helper asks (found by name through reflection)
namespace VPB
{
	internal static class VamOnDemandLoader
	{
		public static readonly HashSet<string> Disabled = new HashSet<string>();
		// what the Qvaro Appearance Bridge asks: register a switched-off package, flush, refresh
		public static readonly List<string> Registered = new List<string>();
		public static int Flushes, Refreshes;
		public static string TryRegisterPackageOnDemand(string uid, bool persistUidOverride = false) { if (!Disabled.Contains(uid)) return null; Registered.Add(uid); return "AddonPackages/" + uid + ".var"; }
		public static int FlushPendingRegistrationsNow(int maxEntries = 4096) { Flushes++; return 0; }
		public static bool ForceRunPendingCoalescedVamRefresh(string reasonOverride = null) { Refreshes++; return true; }
		internal static bool IsKnownDisabledPackageUid(string uid) { return uid != null && Disabled.Contains(uid); }
	}
}
