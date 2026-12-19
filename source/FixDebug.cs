using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BDArmory.Control;
using BDArmory.CounterMeasure;
using BDArmory.Targeting;
using BDArmory.UI;
using BDArmory.Weapons.Missiles;
using HarmonyLib;
using LmpClient.Systems.Lock;
using UnityEngine;
using Debug = UnityEngine.Debug;

// Logs state changes only, prefixed [BDAFixDebug]; switched by debugLog in settings.cfg.
internal class FixDebug : MonoBehaviour
{
    private static readonly Dictionary<object, string> last = new Dictionary<object, string>();
    private static readonly HashSet<string> failed = new HashSet<string>();
    private float nextFast, nextSlow;
    private Vector3 lastPivot;
    private bool pivotKnown;

    internal static void Apply(GameObject host)
    {
        var h = new Harmony("bdamultiplayerfix.debug");
        HarmonyMethod H(string n) => new HarmonyMethod(typeof(FixDebug), n);
        int n1 = 0;
        foreach (var m in AccessTools.GetDeclaredMethods(typeof(FlightCamera)))
            if (!m.IsAbstract && (m.Name == "setModeImmediate" || m.Name == "SetTarget" || m.Name == "SetTargetPart" || m.Name == "SetTargetTransform" || m.Name == "SetTargetVessel" || m.Name == "SetTargetNone"))
            { h.Patch(m, H(nameof(CameraPre))); n1++; }
        h.Patch(AccessTools.Method(typeof(ActionGroupList), "SetGroup", new[] { typeof(KSPActionGroup), typeof(bool) }), H(nameof(SasPre)));
        host.AddComponent<FixDebug>();
        Debug.Log($"[BDAFixDebug] on; camera hooks {n1}");
    }

    private static void Log(string s) => Debug.Log("[BDAFixDebug] " + s);

    private static readonly Dictionary<string, float> calls = new Dictionary<string, float>();
    private static void LogCall(string s)
    {
        if (calls.Count > 500) calls.Clear();
        bool repeat = calls.TryGetValue(s, out float at) && Time.unscaledTime - at < 5f;
        if (repeat) return;
        calls[s] = Time.unscaledTime;
        Log(s);
    }

    private static void Changed(object key, string state, string prefix)
    {
        if (last.TryGetValue(key, out var was) && was == state) return;
        last[key] = state;
        Log(prefix + state);
    }

    private static string Caller() => string.Join(" < ", new StackTrace(2, false).GetFrames()
        .Select(f => f.GetMethod()).Where(m => m != null)
        .Select(m => (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name).Take(6));

    private static void CameraPre(System.Reflection.MethodBase __originalMethod)
    {
        if (HighLogic.LoadedSceneIsFlight) LogCall($"camera {__originalMethod.Name} by {Caller()}");
    }

    private static void SasPre(ActionGroupList __instance, KSPActionGroup group, bool active)
    {
        var v = FlightGlobals.ActiveVessel;
        if ((group & KSPActionGroup.SAS) == 0 || v == null || v.ActionGroups != __instance || __instance[KSPActionGroup.SAS] == active) return;
        LogCall($"SAS {(active ? "on" : "off")} by {Caller()}");
    }

    private void LateUpdate()
    {
        if (!HighLogic.LoadedSceneIsFlight || !FlightGlobals.ready) { last.Clear(); pivotKnown = false; return; }
        Try("camera", Camera);
        if (Time.unscaledTime >= nextFast) { nextFast = Time.unscaledTime + 0.25f; Try("missiles", Missiles); Try("own craft", Own); }
        if (Time.unscaledTime >= nextSlow) { nextSlow = Time.unscaledTime + 1f; Try("craft", Craft); }
        if (last.Count > 2000) last.Clear();
    }

    private static void Try(string what, Action a)
    {
        try { a(); }
        catch (Exception e) { if (failed.Add(what)) Debug.LogWarning($"[BDAFixDebug] {what} logging failed: {e}"); }
    }

    private void Camera()
    {
        var c = FlightCamera.fetch; var v = FlightGlobals.ActiveVessel;
        if (c == null || v == null) return;
        Changed("camera", $"mode={c.mode} target={(c.Target != null ? c.Target.name : "none")} craft={v.vesselName}", "camera ");
        var pivot = c.GetPivot().position - v.CoM;
        if (pivotKnown && (pivot - lastPivot).magnitude > 3f) Log($"camera jumped {(pivot - lastPivot).magnitude:0.0} m in one frame; now {pivot.magnitude:0.0} m from the craft, distance {c.Distance:0}");
        lastPivot = pivot; pivotKnown = true;
    }

    private static string Hooks(Delegate d) => d == null ? "-" : string.Join(",", d.GetInvocationList().Select(x => x.Method.DeclaringType?.Name + "." + x.Method.Name));

    private static void Own()
    {
        var v = FlightGlobals.ActiveVessel;
        if (v == null) return;
        var ai = v.FindPartModulesImplementing<BDGenericAIBase>();
        var ecm = v.FindPartModulesImplementing<ModuleECMJammer>();
        Changed("own", $"{v.vesselName} AI={ai.Count(x => x.pilotEnabled)}/{ai.Count} SAS={v.ActionGroups[KSPActionGroup.SAS]} jammers on={ecm.Count(x => x.jammerEnabled)}/{ecm.Count} controllable={v.IsControllable} LMP control={LockSystem.LockQuery.GetControlLockOwner(v.id) ?? "-"}", "own craft ");
        Changed("hooks", $"pre[{Hooks(v.OnPreAutopilotUpdate)}] auto[{Hooks(v.OnAutopilotUpdate)}] post[{Hooks(v.OnPostAutopilotUpdate)}] fbw[{Hooks(v.OnFlyByWire)}]", "steering ");
        float authority = 0f; int surfaces = 0;
        foreach (var s in v.FindPartModulesImplementing<ModuleControlSurface>()) { authority += s.authorityLimiter; surfaces++; }
        Changed("surfaces", $"{surfaces} authority total={authority:0}", "control surfaces ");
    }

    private static void Craft()
    {
        foreach (var v in FlightGlobals.VesselsLoaded)
        {
            if (v == null || v.vesselType == VesselType.Debris || v.parts.Count == 0) continue;
            var info = v.GetComponent<TargetInfo>();
            bool armed = v.FindPartModuleImplementing<MissileFire>() != null;
            var rb = v.rootPart != null ? v.rootPart.rb : null;
            Changed(v.id, $"type={v.vesselType} armed={armed} packed={v.packed} kinematic={(rb != null && rb.isKinematic)} team={(info != null && info.Team != null ? info.Team.Name : "-")} marked as missile={(info != null && info.isMissile)} LMP update={LockSystem.LockQuery.GetUpdateLockOwner(v.id) ?? "-"}", $"craft {v.vesselName} ");
        }
    }

    private static void Missiles()
    {
        foreach (var w in BDATargetManager.FiredMissiles)
        {
            var m = w as MissileBase;
            if (m == null || m.vessel == null || !m.HasFired) continue;
            bool radar = m.TargetingMode == MissileBase.TargetingModes.Radar, heat = m.TargetingMode == MissileBase.TargetingModes.Heat;
            var t = radar ? m.radarTarget : heat ? m.heatTarget : TargetSignatureData.noTarget;
            var tv = t.exists && t.vessel != null ? t.vessel : m.targetVessel != null ? m.targetVessel.Vessel : null;
            string state = $"mode={m.TargetingMode} guiding={m.TargetAcquired} own radar={m.ActiveRadar} searching={m.radarLOALSearching} data link={(bool)m.vrd} seeker target={(t.exists ? t.isDecoy ? "flare" : tv != null ? tv.vesselName : "point" : "none")}";
            if (last.TryGetValue(m, out var was) && was == state) continue;
            last[m] = state;
            string where = "";
            if (tv != null)
            {
                var to = tv.CoM - m.transform.position;
                var info = tv.GetComponent<TargetInfo>();
                where = $" | {tv.vesselName} at {to.magnitude:0} m, {Vector3.Angle(to, m.GetForwardTransform()):0} deg off nose, packed={tv.packed} marked as missile={(info != null && info.isMissile)}";
            }
            Log($"missile {m.GetShortName()} {m.vessel.id.ToString().Substring(0, 8)} t={m.TimeIndex:0.0}s {state}{where}");
        }
    }
}
