using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace ZeroT.StandbyListCleaner
{
	// Headless version of Wagnardsoft's "Intelligent standby list cleaner" (ISLC 1.0.3.4), running inside VaM.
	// What ISLC does (read from its own assembly): every poll interval it reads the size of the Windows standby list (the sum of the Standby Cache Normal /
	// Core / Reserve counters) and the free memory (Free & Zero Page List); when the standby list is at least "Standby list" MB AND the free memory is below
	// "Free memory" MB it empties the standby list: NtSetSystemInformation(SystemMemoryListInformation = 80, MemoryPurgeStandbyList = 4) after enabling
	// SeProfileSingleProcessPrivilege. It can also raise the system timer resolution and pause itself while listed programs run.
	// Here: the same two thresholds and the same purge, read straight from the kernel (NtQuerySystemInformation 80, no performance counters, nothing written to
	// the registry), a PDH-counter fallback for the readings, and - because the purge needs an ELEVATED process - a fallback that runs a scheduled task
	// (created once, elevated, by Setup-StandbyPurgeTask.ps1) which runs ISLC's own "-purge".
	[BepInPlugin(PluginGuid, "Standby List Cleaner", "1.0.0")]
	public sealed class StandbyListCleanerPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.zerot.standbylistcleaner";

		private ConfigEntry<bool> _active;
		private ConfigEntry<int> _standbyMb, _freeMb, _pollMs, _gapSec;
		private ConfigEntry<float> _timerMs;
		private ConfigEntry<string> _pauseWhile, _taskName;
		private ConfigEntry<bool> _deferToIslc;

		// copies the worker thread reads (the Unity thread refreshes them)
		private volatile bool _on = true, _run = true;
		private volatile int _vStandby = 1024, _vFree = 1024, _vPoll = 1000, _vGap = 3;
		private volatile string _vPause = "", _vTask = "";
		private volatile bool _vDefer = true;
		private Thread _thread;
		private float _nextCopy;
		private uint _timerSet;

		private void Awake()
		{
			_active = Config.Bind("General", "Active", true, "Master switch (the HUD Dock's ON / OFF button).");
			_standbyMb = Config.Bind("Thresholds", "StandbyListMB", 1024, "Purge when the standby list is at least this big (MB) ... (ISLC: 'Standby list')");
			_freeMb = Config.Bind("Thresholds", "FreeMemoryMB", 1024, "... AND the free memory (free + zeroed pages) is below this (MB). (ISLC: 'Free memory')");
			_pollMs = Config.Bind("Thresholds", "PollingMs", 1000, "How often the memory is looked at (ms). (ISLC: 'Polling rate')");
			_gapSec = Config.Bind("Thresholds", "MinSecondsBetweenPurges", 3, "Never purge twice within this many seconds.");
			_pauseWhile = Config.Bind("Thresholds", "PauseWhileRunning", "", "Process names (no .exe, ',' separated): while one of them runs nothing is purged. (ISLC: exclusion list)");
			_deferToIslc = Config.Bind("Thresholds", "DeferToIslcExe", true, "Do nothing while ISLC itself is running (it already does this job).");
			_timerMs = Config.Bind("Timer", "TimerResolutionMs", 0f, "Ask Windows for this timer resolution (ms, e.g. 0.5) while VaM runs; 0 = leave it alone. (ISLC: 'Custom timer')");
			_taskName = Config.Bind("Elevation", "PurgeTaskName", "VaM ISLC Purge", "Scheduled task that runs ISLC's '-purge' elevated. Used only when VaM itself is not elevated (a normal VaM is not, and then Windows refuses the purge). Create it once with Setup-StandbyPurgeTask.ps1.");
			CopyConfig();
			if (_timerMs.Value > 0f) ApplyTimer(_timerMs.Value);
			_thread = new Thread(Worker);
			_thread.IsBackground = true;
			_thread.Name = "StandbyListCleaner";
			_thread.Start();
		}

		private void CopyConfig()
		{
			_vStandby = Math.Max(0, _standbyMb.Value); _vFree = Math.Max(0, _freeMb.Value);
			_vPoll = Math.Max(250, _pollMs.Value); _vGap = Math.Max(0, _gapSec.Value);
			_vPause = _pauseWhile.Value ?? ""; _vTask = _taskName.Value ?? ""; _vDefer = _deferToIslc.Value;
			_on = _active.Value && enabled;
		}

		private void Update()
		{
			if (Time.realtimeSinceStartup < _nextCopy) return;
			_nextCopy = Time.realtimeSinceStartup + 1f;
			CopyConfig();
		}

		private void OnEnable() { _on = _active != null && _active.Value; }
		private void OnDisable() { _on = false; }
		private void OnDestroy() { _run = false; if (_timerSet != 0) { Native.SetTimer(_timerSet, false); _timerSet = 0; } }

		private void ApplyTimer(float ms)
		{
			try { _timerSet = (uint)(ms * 10000f); Native.SetTimer(_timerSet, true); Logger.LogInfo("Standby List Cleaner: timer resolution requested: " + ms + " ms"); }
			catch (Exception e) { Logger.LogWarning("Standby List Cleaner: timer resolution: " + e.Message); _timerSet = 0; }
		}

		// ------------------------------------------------------------------ the worker
		private void Worker()
		{
			Mem mem = new Mem();
			bool canPurge = Native.EnablePrivilege("SeProfileSingleProcessPrivilege");
			string how = mem.Describe();
			Logger.LogInfo("Standby List Cleaner: reading memory via " + how + "; in-process purge " + (canPurge ? "allowed (VaM is elevated)" : "NOT allowed (VaM is not elevated) - will use the '" + _vTask + "' scheduled task if it exists"));
			int taskState = -1;   // -1 unknown, 0 missing, 1 exists
			long lastPurge = 0; int count = 0; long nextProc = 0; bool paused = false, warnedNoWay = false;
			while (_run)
			{
				Thread.Sleep(_vPoll);
				try
				{
					if (!_on) continue;
					long now = Stopwatch.GetTimestamp();
					if (now >= nextProc)
					{
						nextProc = now + 5 * Stopwatch.Frequency;
						paused = AnyRunning(_vPause) || (_vDefer && AnyRunning("Intelligent standby list cleaner ISLC"));
					}
					if (paused) continue;
					long standby, free;
					if (!mem.Read(out standby, out free)) continue;
					long sMb = standby >> 20, fMb = free >> 20;
					if (sMb < _vStandby || fMb >= _vFree) continue;
					if (lastPurge != 0 && (now - lastPurge) < _vGap * Stopwatch.Frequency) continue;
					bool ok = false; string by = "";
					if (canPurge) { ok = Native.PurgeStandby(); by = "in-process"; }
					else
					{
						if (taskState < 0) taskState = RunQuiet("schtasks", "/query /tn \"" + _vTask + "\"") == 0 ? 1 : 0;
						if (taskState == 1) { ok = RunQuiet("schtasks", "/run /tn \"" + _vTask + "\"") == 0; by = "scheduled task"; }
						else if (!warnedNoWay) { warnedNoWay = true; Logger.LogWarning("Standby List Cleaner: the standby list is " + sMb + " MB with " + fMb + " MB free, but Windows only lets an elevated process purge it. Run Setup-StandbyPurgeTask.ps1 once (as administrator) or start VaM as administrator."); }
					}
					lastPurge = now;
					if (ok)
					{
						count++;
						long s2, f2; Thread.Sleep(300); mem.Read(out s2, out f2);
						Logger.LogInfo("Standby List Cleaner: purge #" + count + " (" + by + "): standby " + sMb + " MB, free " + fMb + " MB -> standby " + (s2 >> 20) + " MB, free " + (f2 >> 20) + " MB");
					}
				}
				catch (ThreadAbortException) { return; }
				catch (Exception e) { Logger.LogWarning("Standby List Cleaner: " + e.Message); Thread.Sleep(5000); }
			}
			mem.Dispose();
		}

		private static bool AnyRunning(string names)
		{
			if (string.IsNullOrEmpty(names)) return false;
			string[] a = names.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < a.Length; i++)
			{
				string n = a[i].Trim();
				if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
				if (n.Length == 0) continue;
				try { Process[] p = Process.GetProcessesByName(n); bool any = p.Length > 0; for (int k = 0; k < p.Length; k++) p[k].Dispose(); if (any) return true; } catch { }
			}
			return false;
		}

		private static int RunQuiet(string exe, string args)
		{
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo(exe, args);
				psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
				using (Process p = Process.Start(psi))
				{
					p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
					if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
					return p.ExitCode;
				}
			}
			catch { return -1; }
		}
	}

	// ---------------------------------------------------------------------- reading the memory lists
	public sealed class Mem : IDisposable
	{
		private IntPtr _buf = Marshal.AllocHGlobal(512);
		private bool _kernelOk = true;
		private IntPtr _q, _cNormal, _cCore, _cReserve, _cFree;
		private bool _pdhTried, _pdhOk;

		public string Describe() { long s, f; Read(out s, out f); return _kernelOk ? "NtQuerySystemInformation (kernel memory lists)" : (_pdhOk ? "performance counters (PDH)" : "nothing (no way to read the memory lists)"); }

		// standby = all standby pages, free = zeroed + free pages, in bytes
		public bool Read(out long standby, out long free)
		{
			standby = 0; free = 0;
			if (_kernelOk)
			{
				int ret;
				int st = Native.NtQuerySystemInformation(80, _buf, 512, out ret);
				if (st == 0)
				{
					int w = IntPtr.Size;
					long zero = ReadPtr(0), fr = ReadPtr(w);
					long pages = 0;
					for (int i = 0; i < 8; i++) pages += ReadPtr(w * 5 + w * i);
					free = (zero + fr) * 4096L; standby = pages * 4096L;
					return true;
				}
				_kernelOk = false;
			}
			if (!_pdhTried) InitPdh();
			if (!_pdhOk) return false;
			try
			{
				if (Pdh.PdhCollectQueryData(_q) != 0) return false;
				double a, b, c, d;
				if (!Fmt(_cNormal, out a) || !Fmt(_cCore, out b) || !Fmt(_cReserve, out c) || !Fmt(_cFree, out d)) return false;
				standby = (long)(a + b + c); free = (long)d;
				return true;
			}
			catch { return false; }
		}

		private long ReadPtr(int off) { return IntPtr.Size == 8 ? Marshal.ReadInt64(_buf, off) : Marshal.ReadInt32(_buf, off); }

		private void InitPdh()
		{
			_pdhTried = true;
			try
			{
				if (Pdh.PdhOpenQueryW(null, IntPtr.Zero, out _q) != 0) return;
				if (Pdh.PdhAddEnglishCounterW(_q, "\\Memory\\Standby Cache Normal Priority Bytes", IntPtr.Zero, out _cNormal) != 0) return;
				if (Pdh.PdhAddEnglishCounterW(_q, "\\Memory\\Standby Cache Core Bytes", IntPtr.Zero, out _cCore) != 0) return;
				if (Pdh.PdhAddEnglishCounterW(_q, "\\Memory\\Standby Cache Reserve Bytes", IntPtr.Zero, out _cReserve) != 0) return;
				if (Pdh.PdhAddEnglishCounterW(_q, "\\Memory\\Free & Zero Page List Bytes", IntPtr.Zero, out _cFree) != 0) return;
				Pdh.PdhCollectQueryData(_q);
				_pdhOk = true;
			}
			catch { _pdhOk = false; }
		}

		private static bool Fmt(IntPtr counter, out double v)
		{
			uint type; Pdh.FmtDouble val;
			v = 0;
			if (Pdh.PdhGetFormattedCounterValue(counter, 0x200, out type, out val) != 0 || val.CStatus != 0) return false;
			v = val.Value; return true;
		}

		public void Dispose()
		{
			if (_buf != IntPtr.Zero) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; }
			if (_q != IntPtr.Zero) { try { Pdh.PdhCloseQuery(_q); } catch { } _q = IntPtr.Zero; }
		}
	}

	internal static class Pdh
	{
		[StructLayout(LayoutKind.Explicit)]
		internal struct FmtDouble { [FieldOffset(0)] public uint CStatus; [FieldOffset(8)] public double Value; }
		[DllImport("pdh.dll", CharSet = CharSet.Unicode)] internal static extern int PdhOpenQueryW(string src, IntPtr user, out IntPtr q);
		[DllImport("pdh.dll", CharSet = CharSet.Unicode)] internal static extern int PdhAddEnglishCounterW(IntPtr q, string path, IntPtr user, out IntPtr counter);
		[DllImport("pdh.dll")] internal static extern int PdhCollectQueryData(IntPtr q);
		[DllImport("pdh.dll")] internal static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out FmtDouble value);
		[DllImport("pdh.dll")] internal static extern int PdhCloseQuery(IntPtr q);
	}

	public static class Native
	{
		[DllImport("ntdll.dll")] internal static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
		[DllImport("ntdll.dll")] internal static extern int NtSetSystemInformation(int cls, IntPtr buf, int len);
		[DllImport("ntdll.dll")] private static extern int NtSetTimerResolution(uint desired, bool set, out uint current);
		[DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
		[DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string system, string name, out long luid);
		[DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges np, int len, IntPtr prev, IntPtr retLen);
		[DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
		[DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

		[StructLayout(LayoutKind.Sequential, Pack = 1)]
		private struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

		public static void SetTimer(uint units100ns, bool set) { uint cur; NtSetTimerResolution(units100ns, set, out cur); }

		// ISLC's Win32_PrivilegeElevation.SetIncreasePrivileges: false when the token does not hold the privilege (a non-elevated process)
		public static bool EnablePrivilege(string name)
		{
			IntPtr token = IntPtr.Zero;
			try
			{
				if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) return false;
				TokenPrivileges tp = new TokenPrivileges(); tp.Count = 1; tp.Attributes = 2;
				if (!LookupPrivilegeValueW(null, name, out tp.Luid)) return false;
				AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
				return Marshal.GetLastWin32Error() == 0;   // 1300 = ERROR_NOT_ALL_ASSIGNED: the token has no such privilege
			}
			catch { return false; }
			finally { if (token != IntPtr.Zero) CloseHandle(token); }
		}

		// NtSetSystemInformation(SystemMemoryListInformation = 80, MemoryPurgeStandbyList = 4)
		public static bool PurgeStandby()
		{
			IntPtr p = Marshal.AllocHGlobal(4);
			try { Marshal.WriteInt32(p, 4); return NtSetSystemInformation(80, p, 4) == 0; }
			finally { Marshal.FreeHGlobal(p); }
		}
	}
}
