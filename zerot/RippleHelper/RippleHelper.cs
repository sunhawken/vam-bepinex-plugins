using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace ZeroT.RippleHelper
{
	// Helper for pantera's RIPPLE (glute / belly soft-body ripples). It does for every Person that carries RIPPLE - including scenes
	// saved with RIPPLE.4 or older, which cannot do it themselves - what RIPPLE.5 does on its own:
	//   * switches on only what RIPPLE waits on: VaM's global soft body physics, the Person's glute soft physics (LowerPhysicsMesh and its
	//     glute soft-vertex groups, unfrozen) and post-skin morphing. Anything already on is left alone.
	//   * if RIPPLE's belly physics is on and its status says it is still waiting for the FFBelly morphs, asks VaM to ingest the package
	//     morphs again (the safe way: wait for the character thread, rebuild the mesh afterwards), at most a few times per Person.
	// It respects RIPPLE.5's "Force required settings" switch: when that is off nothing is touched on that Person.
	[BepInPlugin("com.zerot.ripple.helper", "RIPPLE Helper", "1.0.0")]
	public sealed class RippleHelperPlugin : BaseUnityPlugin
	{
		private const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

		private ConfigEntry<bool> cfgEnabled, cfgMorphs;
		private ConfigEntry<float> cfgInterval;
		private float nextCheck;
		private readonly Dictionary<string, int> morphTries = new Dictionary<string, int>();
		private readonly Dictionary<string, float> morphAt = new Dictionary<string, float>();
		private float nextLog;

		private void Awake()
		{
			cfgEnabled = Config.Bind<bool>("General", "Enabled", true, "Turn the whole helper off.");
			cfgInterval = Config.Bind<float>("General", "CheckSeconds", 1f, "How often (seconds) Persons carrying RIPPLE are checked.");
			cfgMorphs = Config.Bind<bool>("Belly", "ReingestMorphsWhenMissing", true, "When RIPPLE's belly physics waits for the FFBelly morphs, ask VaM to load the package morphs again.");
		}

		private void Update()
		{
			if (!cfgEnabled.Value || Time.realtimeSinceStartup < nextCheck) return;
			nextCheck = Time.realtimeSinceStartup + Mathf.Max(0.25f, cfgInterval.Value);
			SuperController sc = SuperController.singleton;
			if (sc == null) return;
			try
			{
				foreach (Atom atom in sc.GetAtoms())
				{
					if (atom == null || atom.type != "Person") continue;
					JSONStorable ripple = FindRipple(atom);
					if (ripple == null) continue;
					JSONStorableBool force = ripple.GetBoolJSONParam("Force required settings");
					if (force != null && !force.val) continue;
					if (!ripple.enabled) continue;
					Enforce(atom);
					if (cfgMorphs.Value) MorphsIfMissing(atom, ripple);
				}
			}
			catch (Exception e) { Log("RIPPLE Helper: " + e.Message); }
		}

		private static JSONStorable FindRipple(Atom atom)
		{
			foreach (string id in atom.GetStorableIDs())
			{
				if (!id.EndsWith("_RIPPLE", StringComparison.Ordinal)) continue;
				JSONStorable s = atom.GetStorableByID(id);
				if (s != null && s.GetBoolJSONParam("Apply area forces") != null) return s;
			}
			return null;
		}

		private void Enforce(Atom atom)
		{
			List<string> did = new List<string>();
			if (!DAZPhysicsMesh.globalEnable) { DAZPhysicsMesh.globalEnable = true; did.Add("global soft body physics"); }
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			DAZSkinV2 skin = sel == null || sel.selectedCharacter == null ? null : sel.selectedCharacter.skin;
			if (skin != null && !skin.allowPostSkinMorph) { skin.allowPostSkinMorph = true; did.Add("post-skin morphs"); }
			DAZPhysicsMesh lower = atom.GetStorableByID("LowerPhysicsMesh") as DAZPhysicsMesh;
			if (lower != null)
			{
				if (!lower.on) { lower.on = true; did.Add("glute soft physics"); }
				List<DAZPhysicsMeshSoftVerticesGroup> groups = lower.softVerticesGroups;
				if (groups != null)
					foreach (DAZPhysicsMeshSoftVerticesGroup g in groups)
					{
						if (g == null || g.name == null || g.name.ToLowerInvariant().IndexOf("glute", StringComparison.Ordinal) < 0) continue;
						if (!g.on) { g.on = true; did.Add("glute group " + g.name); }
						if (g.freeze) { g.freeze = false; did.Add("glute group " + g.name + " unfrozen"); }
					}
			}
			if (did.Count > 0) Log("RIPPLE Helper: switched on for " + atom.uid + ": " + string.Join(", ", did.ToArray()));
		}

		private void MorphsIfMissing(Atom atom, JSONStorable ripple)
		{
			JSONStorableString status = ripple.GetStringJSONParam("Belly status");
			if (status == null || status.val == null || !status.val.StartsWith("Waiting for belly morphs", StringComparison.Ordinal)) return;
			DAZCharacterSelector sel = atom.GetStorableByID("geometry") as DAZCharacterSelector;
			if (sel == null || sel.morphBank1 == null || sel.morphBank1.GetMorph("FFBellyBounce") != null) return;
			string key = atom.uid;
			int tries; morphTries.TryGetValue(key, out tries);
			float at; morphAt.TryGetValue(key, out at);
			if (tries >= 3 || Time.realtimeSinceStartup < at) return;
			morphTries[key] = tries + 1;
			morphAt[key] = Time.realtimeSinceStartup + 15f;
			Log("RIPPLE Helper: " + atom.uid + " is missing the FFBelly morphs, reloading package morphs (" + Reingest(sel) + ")");
		}

		// the same sequence VaM's own character run uses: wait for the worker thread, refresh, rebuild the mesh when the set changed
		private static string Reingest(DAZCharacterSelector sel)
		{
			try
			{
				FieldInfo rf = typeof(DAZCharacterSelector).GetField("_characterRun", AnyMember);
				object run = rf == null ? null : rf.GetValue(sel);
				if (run != null)
				{
					MethodInfo w = run.GetType().GetMethod("WaitForRunTask", AnyMember, null, Type.EmptyTypes, null);
					if (w != null) w.Invoke(run, null);
				}
				bool changed = sel.RefreshPackageMorphs();
				string mesh = "";
				if (changed && run != null)
				{
					FieldInfo sk = run.GetType().GetField("skinForThread", AnyMember);
					MethodInfo smooth = run.GetType().GetMethod("SmoothResetMorphs", AnyMember, null, Type.EmptyTypes, null);
					if (smooth != null && (sk == null || sk.GetValue(run) != null)) { smooth.Invoke(run, null); mesh = ", mesh rebuilt"; }
				}
				return "changed=" + changed + mesh;
			}
			catch (Exception e) { return "failed: " + (e.InnerException ?? e).Message; }
		}

		private void Log(string s)
		{
			if (Time.realtimeSinceStartup < nextLog) return;
			nextLog = Time.realtimeSinceStartup + 5f;
			Logger.LogInfo(s);
		}
	}
}
