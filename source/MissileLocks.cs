using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BDArmory.Control;
using BDArmory.CounterMeasure;
using BDArmory.Events;
using BDArmory.Guidances;
using BDArmory.Extensions;
using BDArmory.Multiplayer;
using BDArmory.Multiplayer.Message;
using BDArmory.Radar;
using BDArmory.Targeting;
using BDArmory.UI;
using BDArmory.Utils;
using BDArmory.Weapons.Missiles;
using HarmonyLib;
using UnityEngine;

// Announce launches after separation, so other games don't mark the launching plane as a missile.
internal static class MissileLaunchFix
{
    internal static void Apply()
    {
        var h = new Harmony("bdamultiplayerfix.launch");
        HarmonyMethod H(string n) => new HarmonyMethod(typeof(MissileLaunchFix), n);
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "SendMissileFireEvent"), H(nameof(SendPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "AddTargetInfoToVessel"), null, H(nameof(LaunchPost)));
        h.Patch(AccessTools.Method("BDArmory.Multiplayer.Handler.MissileFireMessageHandler:ProcessMessage"), H(nameof(ReceivePre)));
        Debug.Log("[BDAMultiplayerFix] missile launch fix on");
    }

    private static bool SendPre(MissileBase __instance) => !(__instance is MissileLauncher) || __instance.HasFired;

    // Runs inside MissileLaunch after separation; patching MissileLaunch itself is too early.
    private static void LaunchPost(MissileBase __instance)
    {
        var v = __instance.vessel;
        if (!(__instance is MissileLauncher) || !__instance.HasFired) return;
        if (v == null || v.FindPartModuleImplementing<MissileFire>() != null) return;
        if (__instance.Team == null)
        {
            var wm = __instance.SourceVessel != null ? __instance.SourceVessel.FindPartModuleImplementing<MissileFire>() : null;
            if (wm == null) return;
            __instance.Team = wm.Team;
        }
        __instance.SendMissileFireEvent();
    }

    // Also ignores plane-wide launch messages from players still on an older version.
    private static bool ReceivePre(MissileFiredEventArgs message, ref bool __result)
    {
        if (message == null) return true;
        var v = FlightGlobals.VesselsLoaded.Find(x => x != null && x.id == message.VesselId);
        if (v == null || v.packed) return true;
        if (v.FindPartModuleImplementing<MissileFire>() != null)
        {
            Debug.Log($"[BDAMultiplayerFix] ignored launch message naming a whole craft: {v.vesselName} (sender has an older fix)");
            __result = true;
            return false;
        }
        var launcher = v.FindPartModuleImplementing<MissileLauncher>();
        if (launcher == null || launcher.SetupComplete) return true;
        if (!LunaMultiplayerSystem.missileMessagePending.Contains(message)) LunaMultiplayerSystem.missileMessagePending.Enqueue(message);
        __result = false;
        return false;
    }
}

// Missile locks as in BDArmory 1.3.4; see README.txt for what is and is not restored.
internal static class OldMissileLocks
{
    private const float CoastTime = 5f;
    private static readonly AccessTools.FieldRef<MissileBase, float> lockFail = AccessTools.FieldRefAccess<MissileBase, float>("_lockFailTimer");
    private const float AntiRadTimeout = 8f;
    private static readonly AccessTools.FieldRef<MissileBase, TargetSignatureData> heatCoast = AccessTools.FieldRefAccess<MissileBase, TargetSignatureData>("predictedHeatTarget");
    private static readonly AccessTools.FieldRef<MissileLauncher, bool> checkMiss = AccessTools.FieldRefAccess<MissileLauncher, bool>("checkMiss");

    internal static void Apply()
    {
        var h = new Harmony("bdamultiplayerfix.oldlocks");
        HarmonyMethod H(string n) => new HarmonyMethod(typeof(OldMissileLocks), n);
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileLauncher), "ParseModes"), H(nameof(ModesPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "UpdateRadarTarget"), H(nameof(RadarTargetPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(BDATargetManager), "GetHeatTarget"), H(nameof(HeatTargetPre)));
        foreach (var n in new[] { "RadarUpdateMissileLock", "RadarUpdateScanLock" })
            h.Patch(AccessTools.DeclaredMethod(typeof(RadarUtils), n), null, null, H(nameof(SeePacked)));
        h.Patch(AccessTools.DeclaredMethod(typeof(RadarUtils), "RadarUpdateMissileLock"), null, null, H(nameof(SeekerCurve)));
        h.Patch(AccessTools.DeclaredMethod(typeof(RadarUtils), "RadarUpdateScanLock"), H(nameof(ScanPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(RadarUtils), "GetStandoffJammingModifier"), H(nameof(JammingPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "UpdateHeatTarget"), null, H(nameof(HeatUpdatePost)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "UpdateLaserTarget"), H(nameof(LaserPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "UpdateGPSTarget"), H(nameof(GpsPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "UpdateAntiRadiationTarget"), H(nameof(AntiRadPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileBase), "ReceiveRadarPing"), H(nameof(RadarPingPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileGuidance), "GetAirToAirTarget"), H(nameof(LeadPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileGuidance), "GetAirToAirTargetModular"), H(nameof(ModularLeadPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileGuidance), "GetAirToGroundTarget"), H(nameof(GroundLeadPre)));
        h.Patch(AccessTools.DeclaredMethod(typeof(MissileLauncher), "CheckMiss"), H(nameof(MissPre)));
        Debug.Log("[BDAMultiplayerFix] old missile locks on");
    }

    private static void ModesPre(MissileLauncher __instance)
    {
        var m = __instance;
        if (m.targetingType.ToLower() == "inertial" && m.terminalGuidanceType.ToLower() == "radar") m.targetingType = "radar";
        if (m.targetingType.ToLower() == "heat") m.uncagedLock = true;
        OldSeekerValues(m, m.part != null && m.part.partInfo != null ? m.part.partInfo.name : "");
    }

    // Seeker values from the 1.3.4 part files. Speed, thrust and turn rates stay as in 1.13.1.
    private static void OldSeekerValues(MissileLauncher m, string part)
    {
        switch (part)
        {
            case "bahaAim120": case "AMRAAM.EMP": m.terminalHoming = false; m.activeRadarRange = 6000f; break;
            case "bahaAim9": m.terminalHoming = false; break;
            case "bahaAGM-114": case "HellfireEMP": m.homingType = "agm"; m.agmDescentRatio = 1.1f; m.maxOffBoresight = 180f; m.lockedSensorFOV = 7f; break;
            case "bahaAGM-65": m.agmDescentRatio = 1.85f; m.maxOffBoresight = 360f; break;
            case "bahaHarm": case "bahaAgm86B": m.maxOffBoresight = 90f; break;
            case "bahaRBS-15Cruise": case "bahaRBS-15ALCruise": m.maxOffBoresight = 180f; break;
            case "bahaHEKV1": case "bahaTowMissile": m.maxOffBoresight = 360f; break;
            case "StingRayBDATorpedo": m.maxOffBoresight = 270f; m.lockedSensorFOV = 7f; break;
        }
    }

    internal static IEnumerable<CodeInstruction> SeePacked(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        var packed = AccessTools.Field(typeof(Vessel), nameof(Vessel.packed));
        int n = 0;
        foreach (var c in code)
        {
            if (!c.LoadsField(packed)) { yield return c; continue; }
            n++;
            var pop = new CodeInstruction(OpCodes.Pop);
            pop.labels.AddRange(c.labels); pop.blocks.AddRange(c.blocks);
            yield return pop;
            yield return new CodeInstruction(OpCodes.Ldc_I4_0);
        }
        if (n != 1) Debug.LogError($"[BDAMultiplayerFix] {original.Name}: expected 1 packed check, found {n}");
    }

    // 1.3.4 read the missile radar's sensitivity curve in km, so its own radar sees almost any craft in range.
    internal static IEnumerable<CodeInstruction> SeekerCurve(IEnumerable<CodeInstruction> code)
    {
        var evaluate = AccessTools.Method(typeof(FloatCurve), nameof(FloatCurve.Evaluate), new[] { typeof(float) });
        int n = 0;
        foreach (var c in code)
        {
            if (c.Calls(evaluate))
            {
                n++;
                yield return new CodeInstruction(OpCodes.Ldc_R4, 0.001f);
                yield return new CodeInstruction(OpCodes.Mul);
            }
            yield return c;
        }
        if (n != 1) Debug.LogError($"[BDAMultiplayerFix] expected 1 seeker curve, found {n}");
    }

    private static void ScanPre(ref float elFov) => elFov = 360f;

    private static bool JammingPre(ref float __result) { __result = 1f; return false; }

    // 1.13.1 drops a heat target whose type the missile isn't set to engage, such as a landed plane.
    private static void HeatUpdatePost(MissileBase __instance)
    {
        var m = __instance;
        if (m.TargetAcquired || !m.heatTarget.exists || m.heatTarget.isDecoy || m.activeRadarRange < 0f || lockFail(m) > m.seekerTimeout) return;
        m.TargetAcquired = true;
        m.TargetPosition = m.heatTarget.position;
        m.TargetVelocity = m.heatTarget.velocity;
        m.TargetAcceleration = m.heatTarget.acceleration;
        m.targetVessel = m.heatTarget.targetInfo;
        lockFail(m) = 0f;
        heatCoast(m) = m.heatTarget;
    }

    // No timeout: without the laser the missile flies to the last point and keeps looking.
    private static void LaserPre(MissileBase __instance, bool gpsRequest)
    {
        if (!gpsRequest) lockFail(__instance) = 0f;
    }

    // Fixed coordinates, no updates in flight.
    private static void GpsPre(MissileBase __instance) => __instance.gpsUpdates = -1f;

    private static bool AntiRadPre(MissileBase __instance)
    {
        var m = __instance;
        if (m.TargetAcquired && FlightGlobals.ready) lockFail(m) = Mathf.Max(lockFail(m), 0f) + Time.fixedDeltaTime;
        if (!m.TargetAcquired || lockFail(m) > AntiRadTimeout)
        {
            m.TargetAcquired = false;
            m.guidanceActive = false;
            return false;
        }
        m.TargetPosition = VectorUtils.GetWorldSurfacePostion(m.targetGPSCoords, m.vessel.mainBody);
        return false;
    }

    // Any radar within a quarter of the missile's range of the last known point keeps it guided.
    private static bool RadarPingPre(MissileBase __instance, Vessel v, Vector3 source, RadarWarningReceiver.RWRThreatTypes type)
    {
        var m = __instance;
        if (m.TargetingMode != MissileBase.TargetingModes.AntiRad || !m.TargetAcquired || v != m.vessel || type > RadarWarningReceiver.RWRThreatTypes.TorpedoLock) return false;
        float gate = m.maxStaticLaunchRange / 4f;
        if ((source - VectorUtils.GetWorldSurfacePostion(m.targetGPSCoords, m.vessel.mainBody)).sqrMagnitude >= gate * gate
            || Vector3.Angle(source - m.transform.position, m.GetForwardTransform()) >= m.maxOffBoresight) return false;
        m.TargetPosition = source;
        m.targetGPSCoords = VectorUtils.WorldPositionToGeoCoords(source, m.vessel.mainBody);
        m.TargetVelocity = Vector3.zero;
        m.TargetAcceleration = Vector3.zero;
        lockFail(m) = 0f;
        return false;
    }

    private static float TimeToGo(Vector3 targetPosition, Vector3 targetVelocity, Vector3 from, Vector3 velocity) =>
        Vector3.Distance(targetPosition, from) / Mathf.Max((targetVelocity - velocity).magnitude, 0.01f);

    private static bool LeadPre(ref Vector3 __result, Vector3 targetPosition, Vector3 targetVelocity, Vessel missileVessel, ref float timeToImpact, float minSpeed)
    {
        Vector3 velocity = Mathf.Max((float)missileVessel.srfSpeed, minSpeed) * missileVessel.Velocity().normalized;
        timeToImpact = TimeToGo(targetPosition, targetVelocity, missileVessel.CoM, velocity);
        __result = targetPosition + targetVelocity * Mathf.Min(timeToImpact, 8f);
        return false;
    }

    private static bool ModularLeadPre(ref Vector3 __result, Vector3 targetPosition, Vector3 targetVelocity, Vessel missileVessel, ref float timeToImpact)
    {
        timeToImpact = TimeToGo(targetPosition, targetVelocity, missileVessel.CoM, missileVessel.Velocity());
        __result = timeToImpact < 10f ? targetPosition + targetVelocity * Mathf.Min(timeToImpact, 8f) : targetPosition;
        return false;
    }

    private static void GroundLeadPre(ref Vector3 targetVelocity) => targetVelocity = Vector3.zero;

    // 1.13.1 also gives up when the lock is briefly lost or the missile is slow. Only let it when 1.3.4 would have.
    private static bool MissPre(MissileLauncher __instance)
    {
        var m = __instance;
        if (m.HasMissed) return true;
        var to = m.TargetPosition - m.vessel.CoM;
        bool coasting = m.MissileState == MissileBase.MissileStates.PostThrust;
        if (to.sqrMagnitude < 160000f || coasting || (m.maxAltitude != 0f && m.vessel.altitude >= m.maxAltitude)) checkMiss(m) = true;
        if (!checkMiss(m)) return false;
        return Vector3.Dot(to, m.transform.forward) < 0f || (coasting && Vector3.Dot((Vector3)m.vessel.Velocity() - m.TargetVelocity, to) < 0f);
    }

    // Before the missile's own radar takes over it follows the launching plane's lock, and coasts 5 s when that drops.
    private static bool RadarTargetPre(MissileBase __instance)
    {
        var m = __instance;
        if (!m.radarTarget.exists || m.ActiveRadar || !m.vrd) return true;
        var to = m.radarTarget.predictedPosition - m.transform.position;
        if (to.sqrMagnitude <= m.activeRadarRange * m.activeRadarRange && Vector3.Angle(to, m.GetForwardTransform()) <= m.maxOffBoresight * 0.75f) return true;

        foreach (var t in m.vrd.GetLockedTargets())
        {
            if (!t.exists || t.vessel != m.radarTarget.vessel) continue;
            m.radarTarget = t;
            m.targetVessel = t.targetInfo;
            Steer(m, t.acceleration);
            lockFail(m) = 0f;
            return false;
        }
        if (lockFail(m) < 0f) lockFail(m) = 0f;
        if (lockFail(m) > CoastTime)
        {
            m.radarTarget = TargetSignatureData.noTarget;
            m.targetVessel = null;
            m.TargetAcquired = false;
            return false;
        }
        lockFail(m) += Time.fixedDeltaTime;
        var coast = m.radarTarget;
        coast.position = coast.predictedPosition;
        coast.timeAcquired = Time.time;
        m.radarTarget = coast;
        Steer(m, Vector3.zero);
        return false;
    }

    private static void Steer(MissileBase m, Vector3 acceleration)
    {
        var radar = m.radarTarget.lockedByRadar;
        m.TargetPosition = m.radarTarget.predictedPositionWithChaffFactor((radar != null ? radar.radarChaffClutterFactor : 1f) * m.chaffEffectivity);
        m.TargetVelocity = m.radarTarget.velocity;
        m.TargetAcceleration = acceleration;
        m.TargetAcquired = true;
    }

    private static float HeatFactor(Vector3 to, float angle, Vector3 origin) =>
        Mathf.Clamp01(15f / Mathf.Max(angle, 0.001f)) * (1960000f / Mathf.Clamp(to.sqrMagnitude, 90000f, 36000000f))
        * Mathf.Clamp(Vector3.Angle(to, -VectorUtils.GetUpDirection(origin)) / 90f, 0.5f, 1.5f);

    // The hottest craft in view wins; a flare takes over when its heat is within 90-115 % of that craft.
    private static bool HeatTargetPre(ref TargetSignatureData __result, Vessel sourceVessel, Vessel missileVessel, Ray ray, float scanRadius, float highpassThreshold, MissileFire mf, TargetInfo desiredTarget, bool IFF)
    {
        var best = TargetSignatureData.noTarget;
        float bestHeat = 0f;
        foreach (var v in BDATargetManager.LoadedVessels)
        {
            if (v == null || !v.loaded || v == sourceVessel || v == missileVessel || v.vesselType == VesselType.Debris) continue;
            if (mf != null && mf.guardMode && (desiredTarget == null || desiredTarget.Vessel != v)) continue;
            var info = v.gameObject.GetComponent<TargetInfo>();
            if (info == null)
            {
                if (mf == null) continue;
                info = v.gameObject.AddComponent<TargetInfo>();
            }
            var missile = info.isMissile ? info.MissileBaseModule : null;
            bool burning = missile != null && (missile.MissileState == MissileBase.MissileStates.Boost || missile.MissileState == MissileBase.MissileStates.Cruise);
            if (!(mf != null && burning) && v.GetTotalMass() < 0.05f) continue;
            if (mf != null && IFF && mf.Team.IsFriendly(info.Team)) continue;
            if (missile != null && missile.SourceVessel == sourceVessel) continue;
            var to = v.CoM - ray.origin;
            float angle = Vector3.Angle(to, ray.direction);
            if (angle >= scanRadius || RadarUtils.TerrainCheck(ray.origin, v.CoM, v.mainBody)
                || !OtherUtils.CheckSightLineExactDistance(ray.origin, v.CoM + (Vector3)v.Velocity(), to.magnitude, 5f, 5f)) continue;
            float heat = BDATargetManager.GetVesselHeatSignature(v, Vector3.zero).Item1 * HeatFactor(to, angle, ray.origin);
            if (v.LandedOrSplashed) heat /= 4f;
            if (heat <= bestHeat) continue;
            bestHeat = heat;
            best = new TargetSignatureData(v, heat);
        }
        __result = bestHeat < highpassThreshold ? TargetSignatureData.noTarget : best;
        var seeker = missileVessel != sourceVessel && missileVessel != null ? missileVessel.FindPartModuleImplementing<MissileBase>() : null;
        float flareEffect = seeker != null ? seeker.flareEffectivity : 1f;
        if (flareEffect <= 0f || BDArmorySetup.Flares == null) return false;
        foreach (var f in BDArmorySetup.Flares)
        {
            if (f == null) continue;
            var to = f.transform.position - ray.origin;
            float angle = Vector3.Angle(to, ray.direction);
            if (angle >= scanRadius) continue;
            float heat = f.thermal * flareEffect * HeatFactor(to, angle, ray.origin);
            if (heat > bestHeat * 0.9f && heat < bestHeat * 1.15f) __result = new TargetSignatureData(f, heat);
        }
        return false;
    }
}
