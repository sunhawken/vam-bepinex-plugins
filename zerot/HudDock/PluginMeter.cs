using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace ZeroT.HudDock
{
	// Counts how often each loaded BepInEx plugin's per-frame hooks run (Update / FixedUpdate / LateUpdate / OnGUI) and how much time they take.
	// A hook is any method of that name declared by a MonoBehaviour type inside the plugin's own assembly (so a plugin's helper components count too),
	// found by reflection and wrapped with a tiny Harmony prefix / postfix. While the meter is off (the Plugins tab is not showing) the prefix returns at once.
	// Not counted: coroutines, Harmony patches a plugin installed on the game, background threads, and the 'Awake' / 'Start' one-shots.
	public sealed class PluginMeter
	{
		public sealed class Counter
		{
			public string Name = "";
			public Assembly Asm;
			public int HookMask;                                        // bit k set = the assembly has a hook of kind k
			public readonly long[] Calls = new long[4];                 // Update, FixedUpdate, LateUpdate, OnGUI
			public long Ticks;
			public readonly long[] LastCalls = new long[4];
			public long LastTicks;
			public readonly float[] Rate = new float[4];
			public float Ms;                                            // milliseconds spent in all hooks per second
			public readonly string[] Txt = new string[] { "-", "-", "-", "-", "-" };   // U, F, L, G, ms as shown
			public volatile bool Capped;                                // the rate caps apply to this plugin's Update / LateUpdate
			public long Skipped;                                        // calls the caps left out
			public readonly Dictionary<int, Bucket> Buckets = new Dictionary<int, Bucket>();
		}
		public sealed class Bucket { public float Tokens = 1f; public long Last; }

		// Rate caps: a plugin's Update / LateUpdate run at most CapU / CapL times per second (token bucket per behaviour, 0 = off).
		// FixedUpdate (the physics clock) and OnGUI (a skipped Repaint is an invisible window, a skipped input event a lost click) are never capped,
		// and a frame with a key / mouse press is never skipped.
		public static volatile float CapU, CapL;
		private static int _inputFrame = -1; private static bool _inputNow;
		private static bool InputThisFrame()
		{
			int f = UnityEngine.Time.frameCount;
			if (f != _inputFrame)
			{
				_inputFrame = f;
				_inputNow = UnityEngine.Input.anyKeyDown || UnityEngine.Input.GetMouseButtonUp(0) || UnityEngine.Input.GetMouseButtonUp(1) || UnityEngine.Input.GetMouseButtonUp(2);
			}
			return _inputNow;
		}
		private static bool Allow(Counter c, object inst, int kind)
		{
			float cap = kind == 0 ? CapU : CapL;
			if (cap <= 0f || !c.Capped || inst == null) return true;
			if (InputThisFrame()) return true;
			int key = unchecked(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(inst) * 4 + kind);
			Bucket b;
			long now = Stopwatch.GetTimestamp();
			if (!c.Buckets.TryGetValue(key, out b)) { b = new Bucket(); b.Last = now; c.Buckets[key] = b; return true; }
			float dt = (float)((now - b.Last) / (double)Stopwatch.Frequency);
			b.Last = now;
			b.Tokens = Math.Min(1.5f, b.Tokens + dt * cap);
			if (b.Tokens >= 1f) { b.Tokens -= 1f; return true; }
			c.Skipped++;
			return false;
		}

		public static volatile bool On;
		private static readonly Dictionary<Assembly, Counter> Map = new Dictionary<Assembly, Counter>();
		private static readonly string[] Hooks = new string[] { "Update", "FixedUpdate", "LateUpdate", "OnGUI" };

		private readonly Harmony _harmony = new Harmony("com.zerot.huddock.meter");
		private readonly Queue<Assembly> _todo = new Queue<Assembly>();
		private readonly HashSet<Assembly> _queued = new HashSet<Assembly>();
		private float _lastSample = -1f, _nextDiscover;
		public int Patched, Failed;
		public readonly List<Counter> All = new List<Counter>();

		public Counter Of(Assembly a)
		{
			Counter c; return a != null && Map.TryGetValue(a, out c) ? c : null;
		}

		// new plugins are noticed every few seconds; at most a few assemblies are patched per call so switching the tab on never stalls a frame
		public void Step(float now)
		{
			if (!On) _lastSample = -1f;
			if (!On && CapU <= 0f && CapL <= 0f) return;
			if (now >= _nextDiscover)
			{
				_nextDiscover = now + 3f;
				try
				{
					foreach (KeyValuePair<string, PluginInfo> kv in Chainloader.PluginInfos)
					{
						if (kv.Value == null || kv.Value.Instance == null) continue;
						Assembly a = kv.Value.Instance.GetType().Assembly;
						if (_queued.Add(a)) _todo.Enqueue(a);
						Counter c = Of(a);
						if (c == null) { c = new Counter(); c.Asm = a; c.Name = kv.Value.Metadata != null ? kv.Value.Metadata.Name : kv.Value.Instance.GetType().Name; Map[a] = c; All.Add(c); }
					}
				}
				catch (Exception e) { UnityEngine.Debug.LogWarning("HUD Dock meter: " + e.Message); }
			}
			for (int n = 0; n < 3 && _todo.Count > 0; n++) PatchAssembly(_todo.Dequeue());
			if (!On) return;
			if (_lastSample < 0f) { _lastSample = now; Snapshot(); return; }
			float dt = now - _lastSample;
			if (dt < 1f) return;
			_lastSample = now;
			double toMs = 1000.0 / Stopwatch.Frequency;
			for (int i = 0; i < All.Count; i++)
			{
				Counter c = All[i];
				for (int k = 0; k < 4; k++)
				{
					long d = c.Calls[k] - c.LastCalls[k]; c.LastCalls[k] = c.Calls[k];
					c.Rate[k] = c.Rate[k] * 0.4f + (d / dt) * 0.6f;
				}
				long dt2 = c.Ticks - c.LastTicks; c.LastTicks = c.Ticks;
				c.Ms = c.Ms * 0.4f + (float)(dt2 * toMs / dt) * 0.6f;
				for (int k = 0; k < 4; k++) c.Txt[k] = (c.HookMask & (1 << k)) == 0 ? "-" : (c.Rate[k] < 0.5f ? "0" : c.Rate[k].ToString("0"));
				c.Txt[4] = c.HookMask == 0 ? "-" : (c.Ms < 10f ? c.Ms.ToString("0.0") : c.Ms.ToString("0"));
			}
		}

		private void Snapshot()
		{
			for (int i = 0; i < All.Count; i++) { Counter c = All[i]; for (int k = 0; k < 4; k++) c.LastCalls[k] = c.Calls[k]; c.LastTicks = c.Ticks; }
		}

		private void PatchAssembly(Assembly a)
		{
			Counter c = Of(a);
			if (c == null) return;
			Type[] types;
			try { types = a.GetTypes(); }
			catch (ReflectionTypeLoadException e) { types = e.Types; }
			catch { return; }
			for (int i = 0; i < types.Length; i++)
			{
				Type t = types[i];
				if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || t.ContainsGenericParameters || !typeof(MonoBehaviour).IsAssignableFrom(t)) continue;
				for (int k = 0; k < 4; k++)
				{
					try
					{
						MethodInfo m = t.GetMethod(Hooks[k], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
						if (m == null || m.IsAbstract || m.IsGenericMethod || m.ReturnType != typeof(void) || m.GetMethodBody() == null) continue;
						_harmony.Patch(m, new HarmonyMethod(typeof(PluginMeter).GetMethod("Pre" + k, BindingFlags.Public | BindingFlags.Static)),
							new HarmonyMethod(typeof(PluginMeter).GetMethod("Post", BindingFlags.Public | BindingFlags.Static)));
						c.HookMask |= 1 << k; Patched++;
					}
					catch (Exception e) { Failed++; UnityEngine.Debug.LogWarning("HUD Dock meter: could not wrap " + t.FullName + "." + Hooks[k] + ": " + e.Message); }
				}
			}
		}

		// ---- the wrappers (public static: Harmony finds them by name)
		private static bool Enter(MethodBase m, object inst, int kind, out long state)
		{
			state = 0;
			bool capKind = (kind == 0 && CapU > 0f) || (kind == 2 && CapL > 0f);
			if (!On && !capKind) return true;
			Counter c;
			if (!Map.TryGetValue(m.DeclaringType.Assembly, out c)) return true;
			if (capKind && !Allow(c, inst, kind)) return false;
			if (!On) return true;
			c.Calls[kind]++;
			state = Stopwatch.GetTimestamp();
			return true;
		}
		public static bool Pre0(MethodBase __originalMethod, object __instance, out long __state) { return Enter(__originalMethod, __instance, 0, out __state); }
		public static bool Pre1(MethodBase __originalMethod, object __instance, out long __state) { return Enter(__originalMethod, __instance, 1, out __state); }
		public static bool Pre2(MethodBase __originalMethod, object __instance, out long __state) { return Enter(__originalMethod, __instance, 2, out __state); }
		public static bool Pre3(MethodBase __originalMethod, object __instance, out long __state) { return Enter(__originalMethod, __instance, 3, out __state); }
		public static void Post(MethodBase __originalMethod, long __state)
		{
			if (__state == 0) return;
			Counter c;
			if (Map.TryGetValue(__originalMethod.DeclaringType.Assembly, out c)) c.Ticks += Stopwatch.GetTimestamp() - __state;
		}
	}
}
