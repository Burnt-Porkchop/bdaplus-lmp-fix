using System;
using System.Collections.Generic;
using BDArmory.Control;
using BDArmory.CounterMeasure;
using BDArmory.Radar;
using BDArmory.Settings;
using BDArmory.Weapons.Missiles;
using HarmonyLib;
using LmpClient.Systems.SettingsSys;
using UnityEngine;

// Countermeasures in multiplayer; see README.txt.
public partial class BDAMultiplayerFix
{
    private const string CmMod = "BDAMultiplayerFixCM";
    private static bool cmReplaying;
    private static readonly HashSet<Guid> cmThreatLogged = new HashSet<Guid>(), cmSentLogged = new HashSet<Guid>(), cmReplayLogged = new HashSet<Guid>();

    private static void ApplyCountermeasures(Harmony h)
    {
        int ok = 0, fail = 0;
        void P(Type t, string name, Type[] args, string pre = null, string post = null, string fin = null)
        {
            var m = AccessTools.DeclaredMethod(t, name, args);
            if (m == null) { fail++; Debug.LogError("[BDAMultiplayerFix] not found: " + t.Name + "." + name); return; }
            HarmonyMethod H(string n) => n == null ? null : new HarmonyMethod(typeof(BDAMultiplayerFix), n);
            h.Patch(m, H(pre), H(post), null, H(fin));
            ok++;
        }
        if (LayerB)
            P(typeof(RadarUtils), "MissileIsThreat", new[] { typeof(MissileBase), typeof(MissileFire), typeof(bool), typeof(bool) }, nameof(ThreatPre), null, nameof(ThreatFin));
        P(typeof(CMDropper), "DropCM", Type.EmptyTypes, null, nameof(DropCmPost));
        Debug.Log($"[BDAMultiplayerFix] countermeasures: patched {ok}, missing {fail}");
    }

    private void StartCountermeasures()
    {
        var e = GameEvents.FindEvent<EventData<string, byte[]>>("onModMessageReceived");
        if (e != null) { e.Add(OnCmMessage); Debug.Log("[BDAMultiplayerFix] countermeasure sync on"); }
        else Debug.LogError("[BDAMultiplayerFix] LMP mod messages missing: countermeasure sync off");
    }

    // Another player's missile is started here without its fired flag, so the threat scan ignored it.
    private static void ThreatPre(MissileBase missile, ref bool __state)
    {
        if (missile == null || missile.HasFired || missile.part == null || !RemoteMissiles.Contains(missile.part)) return;
        missile.HasFired = true;
        __state = true;
        if (missile.vessel != null && cmThreatLogged.Add(missile.vessel.id))
            Debug.Log($"[BDAMultiplayerFix] remote missile {missile.vessel.id} counted for threat scan");
    }

    private static void ThreatFin(MissileBase missile, bool __state)
    {
        if (__state && missile != null) missile.HasFired = false;
    }

    // Missiles are guided by the game that fired them, so it must see this craft's countermeasures too.
    private static void DropCmPost(CMDropper __instance, bool __result)
    {
        if (!__result || cmReplaying || !MultiplayerState.MULTIPLAYER_ACTIVE || __instance == null || __instance.isMissileCM) return;
        var v = __instance.vessel;
        if (v == null || Owner(v) != SettingsSystem.CurrentSettings.PlayerName) return;
        int index = __instance.part.Modules.IndexOf(__instance);
        if (index < 0 || index > 255) return;
        var data = new byte[21];
        Array.Copy(v.id.ToByteArray(), data, 16);
        Array.Copy(BitConverter.GetBytes(__instance.part.flightID), 0, data, 16, 4);
        data[20] = (byte)index;
        try
        {
            LmpClient.Base.System<LmpClient.Systems.ModApi.ModApiSystem>.Singleton.SendModMessage(CmMod, data, data.Length, true);
            if (cmSentLogged.Add(v.id)) Debug.Log($"[BDAMultiplayerFix] sharing countermeasures of {v.id}");
        }
        catch (Exception ex) { Debug.LogWarning("[BDAMultiplayerFix] cm send failed: " + ex.Message); }
    }

    private void OnCmMessage(string mod, byte[] data)
    {
        if (mod != CmMod || data == null || data.Length < 21 || !HighLogic.LoadedSceneIsFlight) return;
        var guidBytes = new byte[16];
        Array.Copy(data, guidBytes, 16);
        var v = FlightGlobals.FindVessel(new Guid(guidBytes));
        if (v == null || !v.loaded || v.packed || !IsRemote(v)) return;
        uint flightId = BitConverter.ToUInt32(data, 16);
        var part = v.parts.Find(p => p != null && p.flightID == flightId);
        if (part == null || data[20] >= part.Modules.Count || !(part.Modules[data[20]] is CMDropper dropper)) return;
        bool infinite = BDArmorySettings.INFINITE_COUNTERMEASURES;
        cmReplaying = true;
        BDArmorySettings.INFINITE_COUNTERMEASURES = true;
        try
        {
            if (dropper.DropCM() && cmReplayLogged.Add(v.id)) Debug.Log($"[BDAMultiplayerFix] showing countermeasures of {v.id}");
        }
        catch (Exception ex) { Debug.LogWarning("[BDAMultiplayerFix] cm replay failed: " + ex.Message); }
        finally { BDArmorySettings.INFINITE_COUNTERMEASURES = infinite; cmReplaying = false; }
    }
}
