using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ZeroT.HudDock
{
	// While the mouse is over the dock window the scene stays still: the wheel scrolls the dock's lists (not the monitor camera zoom), right / middle drag
	// does not orbit or pan, and a click is not a click on whatever is behind. VaM reads "the mouse is over the UI" from SuperController.GUIhitMouse (its own uGUI
	// raycast, blind to IMGUI windows) and ProcessMouseControl does the camera work, so both are told the mouse is on the dock.
	public static class SceneLock
	{
		public static bool Enabled = true;
		public static Rect Area;            // the dock's window in screen pixels, y down (the IMGUI space)
		public static int AreaFrame = -100; // the last frame the dock drew it
		private static bool _pressOnDock;
		private static int _checkFrame = -1;
		private static bool _result;
		private static FieldInfo _guiHit;
		public static bool Installed;
		public static string Status = "not installed";

		public static void Publish(Rect r) { Area = r; AreaFrame = Time.frameCount; }
		public static void Clear() { AreaFrame = -100; }

		public static bool Over()
		{
			if (!Enabled) return false;
			int f = Time.frameCount;
			if (f == _checkFrame) return _result;
			_checkFrame = f;
			bool over = false;
			if (f - AreaFrame <= 3)
			{
				Vector3 m = Input.mousePosition;
				float y = Screen.height - m.y;
				over = m.x >= Area.x && m.x <= Area.xMax && y >= Area.y && y <= Area.yMax;
			}
			// a press belongs to where it started: begun on the dock it stays the dock's even when dragged off; begun elsewhere it is not stolen on the way over the dock
			bool down = Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2);
			bool held = Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2);
			if (down) _pressOnDock = over;
			if (held) over = _pressOnDock; else _pressOnDock = false;
			_result = over;
			return over;
		}

		public static bool SkipWhenOver() { return !Over(); }

		public static void ProcessUiPostfix(object __instance)
		{
			try { if (_guiHit != null && Over()) _guiHit.SetValue(__instance, true); } catch { }
		}

		public static void Install(Harmony h)
		{
			if (Installed) return;
			int ok = 0;
			try
			{
				BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
				Type sc = typeof(SuperController);
				_guiHit = sc.GetField("GUIhitMouse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
				MethodInfo ui = sc.GetMethod("ProcessUI", all, null, Type.EmptyTypes, null);
				MethodInfo mc = sc.GetMethod("ProcessMouseControl", all, null, Type.EmptyTypes, null);
				MethodInfo skip = typeof(SceneLock).GetMethod("SkipWhenOver", BindingFlags.Public | BindingFlags.Static);
				if (ui != null && _guiHit != null) { h.Patch(ui, null, new HarmonyMethod(typeof(SceneLock).GetMethod("ProcessUiPostfix", BindingFlags.Public | BindingFlags.Static))); ok++; }
				if (mc != null) { h.Patch(mc, new HarmonyMethod(skip), null); ok++; }
				Type lim = typeof(LookInputModule);
				MethodInfo pm = lim.GetMethod("ProcessMouseAlt", all, null, Type.EmptyTypes, null);
				if (pm != null) { h.Patch(pm, new HarmonyMethod(skip), null); ok++; }
			}
			catch (Exception e) { Status = "failed: " + e.Message; return; }
			Installed = ok > 0;
			Status = ok + " of 3 hooks";
		}
	}
}
