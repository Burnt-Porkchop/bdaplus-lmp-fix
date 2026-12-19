using System.Collections.Generic;
using BDArmory.Radar;
using HarmonyLib;
using UnityEngine;

// Restore every part and body after BDArmory's radar-signature measurement moves the real craft.
internal static class RadarSnapshot
{
    internal struct Pose { public Part Part; public Vector3 Position; public Quaternion Rotation; }
    internal struct Body { public Rigidbody Rb; public Vector3 Position; public Quaternion Rotation; public RigidbodyInterpolation Smoothing; }
    internal class Saved { public Pose[] Poses; public List<Body> Bodies = new List<Body>(); }

    internal static void Apply()
    {
        new Harmony("bdamultiplayerfix.radarsnapshot").Patch(AccessTools.DeclaredMethod(typeof(RadarUtils), "RenderVesselRadarSnapshot"),
            new HarmonyMethod(typeof(RadarSnapshot), nameof(Pre)), finalizer: new HarmonyMethod(typeof(RadarSnapshot), nameof(Fin)));
        Debug.Log("[BDAMultiplayerFix] radar measurement restore on");
    }

    private static void Pre(Vessel v, out Saved __state)
    {
        __state = null;
        if (!HighLogic.LoadedSceneIsFlight || v == null || !v.loaded) return;
        __state = new Saved { Poses = new Pose[v.parts.Count] };
        for (int i = 0; i < __state.Poses.Length; i++)
        {
            var t = v.parts[i].partTransform;
            __state.Poses[i] = new Pose { Part = v.parts[i], Position = t.localPosition, Rotation = t.localRotation };
            Save(v.parts[i].rb, __state.Bodies);
            Save(v.parts[i].servoRb, __state.Bodies);
        }
        // Stops interpolation drawing the craft at the measuring spot for a frame.
        foreach (var b in __state.Bodies) b.Rb.interpolation = RigidbodyInterpolation.None;
    }

    private static void Save(Rigidbody rb, List<Body> bodies)
    {
        if (rb != null) bodies.Add(new Body { Rb = rb, Position = rb.position, Rotation = rb.rotation, Smoothing = rb.interpolation });
    }

    private static void Fin(Vessel v, Saved __state)
    {
        if (__state == null) return;
        float shift = 0f, turn = 0f;
        foreach (var p in __state.Poses)
        {
            if (p.Part == null) continue;
            var t = p.Part.partTransform;
            shift = Mathf.Max(shift, (t.localPosition - p.Position).magnitude);
            turn = Mathf.Max(turn, Quaternion.Angle(t.localRotation, p.Rotation));
            t.localPosition = p.Position;
            t.localRotation = p.Rotation;
        }
        // Sync first: a pending transform change would overwrite the body positions set below.
        Physics.SyncTransforms();
        foreach (var b in __state.Bodies)
        {
            if (b.Rb == null) continue;
            b.Rb.position = b.Position;
            b.Rb.rotation = b.Rotation;
            b.Rb.interpolation = b.Smoothing;
        }
        if (v == FlightGlobals.ActiveVessel)
            Debug.Log($"[BDAMultiplayerFix] radar measurement of {v.vesselName}: undid up to {shift:0.000} m, {turn:0.00} deg");
    }
}
