using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using BDArmory.Bullets;
using BDArmory.Control;
using BDArmory.Damage;
using BDArmory.Events;
using BDArmory.FX;
using BDArmory.Multiplayer;
using BDArmory.Multiplayer.Message;
using BDArmory.Settings;
using BDArmory.Weapons;
using BDArmory.Weapons.Missiles;
using BDArmory.UI;
using HarmonyLib;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.VesselDecoupleSys;
using LmpClient.Systems.VesselRemoveSys;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using LmpClient.Extensions;
using UnityEngine;

[assembly: KSPAssemblyDependency("BDArmory", 1, 0)]
[assembly: KSPAssembly("BDAMultiplayerFix", 2, 5)]

// BDArmory 1.13.1 multiplayer fixes for LunaMultiplayer; see README.txt.
[KSPAddon(KSPAddon.Startup.Instantly, true)]
public partial class BDAMultiplayerFix : MonoBehaviour
{
    public static bool LayerA, LayerB;
    internal static bool Receiving, SuppressPublish;
    private static Type ReceivingType;
    [ThreadStatic] private static bool sendReliable;
    private static object queueHead;
    private static float queueHeadSince;
    internal static int VisualDepth;
    // Untyped so this class still loads with the official BDArmory.dll.
    private static UnityEngine.Object lmpObj;
    internal static LunaMultiplayerSystem Lmp { get => lmpObj as LunaMultiplayerSystem; set => lmpObj = value; }

    private static readonly Dictionary<long, DamageEventArgs> PendingDamage = new Dictionary<long, DamageEventArgs>();
    private static readonly List<long> PendingOrder = new List<long>();
    private static readonly HashSet<Part> DeadSent = new HashSet<Part>();
    private static readonly HashSet<Part> Orphans = new HashSet<Part>();
    private static float nextSweep;
    private static readonly HashSet<Part> Exploding = new HashSet<Part>();
    private static readonly HashSet<Part> LocalMissiles = new HashSet<Part>();
    private static readonly HashSet<Part> RemoteMissiles = new HashSet<Part>();
    private static MethodInfo processReceived;
    private static float nextFlush, nextHullSync, nextHullFull;
    private const float FlushInterval = 0.1f, HullSyncInterval = 2f, HullFullInterval = 10f;
    private static readonly HashSet<ModuleWeapon> RemoteGuns = new HashSet<ModuleWeapon>();
    private static readonly Dictionary<HitpointTracker, float> HullSent = new Dictionary<HitpointTracker, float>();

    private static readonly HashSet<string> AllowedTypes = new HashSet<string>
    {
        typeof(BdaMessage).FullName, typeof(DamageEventArgs).FullName, typeof(DamageOperation).FullName,
        typeof(ExplosionEventArgs).FullName, typeof(ForceEventArgs).FullName, typeof(MissileFiredEventArgs).FullName,
        typeof(RequestTeamEventArgs).FullName, typeof(TurretAimEventArgs).FullName, typeof(VesselTeamChangeEventArgs).FullName,
        typeof(WeaponFireEventArgs).FullName, "System.Guid", "System.EventArgs", "System.UnitySerializationHolder", "UnityEngine.ForceMode"
    };

    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        bool a = true, b = true, oldLocks = true, debug = true, expansions = true;
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(typeof(BDAMultiplayerFix).Assembly.Location), "../settings.cfg");
            var node = File.Exists(path) ? ConfigNode.Load(path)?.GetNode("BDAMultiplayerFix") : null;
            if (node != null) { node.TryGetValue("layerA", ref a); node.TryGetValue("layerB", ref b); node.TryGetValue("oldMissileLocks", ref oldLocks); node.TryGetValue("debugLog", ref debug); node.TryGetValue("expansionCompat", ref expansions); }
        }
        catch (Exception e) { Debug.LogWarning("[BDAMultiplayerFix] settings.cfg unreadable, using defaults: " + e.Message); }
        if (!MultiplayerBdaPresent()) { enabled = false; return; }
        Guarded("missile launch fix", MissileLaunchFix.Apply);
        Apply(a, b);
        KeepVesselType();
        StartCoroutine(ApplyAtMainMenu(oldLocks, debug, expansions));
        Guarded("battle damage defaults", DamageDefaults.Apply);
    }

    // Waits for LMP's message event and KSP's interface skin.
    private System.Collections.IEnumerator ApplyAtMainMenu(bool oldLocks, bool debug, bool expansions)
    {
        while (HighLogic.LoadedScene != GameScenes.MAINMENU) yield return null;
        Guarded("countermeasure sync", StartCountermeasures);
        Guarded("vessel switcher styles", KeepSwitcherStyles);
        Guarded("radar measurement restore", RadarSnapshot.Apply);
        if (oldLocks) Guarded("old missile locks", OldMissileLocks.Apply); else Debug.Log("[BDAMultiplayerFix] old missile locks off");
        if (debug) Guarded("debug log", () => FixDebug.Apply(gameObject));
        if (expansions) StartCoroutine(ExpansionCompat.Run()); else Debug.Log("[BDAMultiplayerFix] expansion support off");
    }

    // Redo the vessel switcher's style setup once its window exists.
    private static void KeepSwitcherStyles() => new Harmony("bdamultiplayerfix.styles").Patch(
        AccessTools.DeclaredMethod(typeof(LoadedVesselSwitcher), "Awake"), new HarmonyMethod(typeof(BDAMultiplayerFix), nameof(SwitcherAwakePre)));

    private static void SwitcherAwakePre()
    {
        if (BDArmorySetup.ButtonStyle == null) return;
        foreach (var f in new[] { "redLight", "yellowLight", "greenLight", "blueLight", "ItVessel" })
            AccessTools.Field(typeof(LoadedVesselSwitcher), f).SetValue(null, new GUIStyle(BDArmorySetup.ButtonStyle));
        AccessTools.Field(typeof(LoadedVesselSwitcher), "ItVesselSelected").SetValue(null, new GUIStyle(BDArmorySetup.SelectedButtonStyle));
        LoadedVesselSwitcher.VSPUISkin = HighLogic.Skin;
    }

    private static void Guarded(string what, Action apply)
    {
        try { apply(); }
        catch (Exception e) { Debug.LogError($"[BDAMultiplayerFix] {what} FAILED: {e}"); }
    }

    // Keep the craft's own type instead of BDArmory's "Base"; debris and unknown types unchanged.
    private static readonly HashSet<VesselType> keptTypes = new HashSet<VesselType>
        { VesselType.Plane, VesselType.Ship, VesselType.Rover, VesselType.Lander, VesselType.Probe, VesselType.Relay, VesselType.Station };
    private static void KeepVesselType()
    {
        var m = AccessTools.Method("BDArmory.Utils.ActiveController:UpdateVesselType");
        if (m == null) { Debug.LogWarning("[BDAMultiplayerFix] vessel type keep off: BDArmory method not found"); return; }
        new Harmony("bdamultiplayerfix.vesseltype").Patch(m, new HarmonyMethod(typeof(BDAMultiplayerFix), nameof(TypePre)), new HarmonyMethod(typeof(BDAMultiplayerFix), nameof(TypePost)));
        Debug.Log("[BDAMultiplayerFix] vessel type keep on");
    }
    private static void TypePre(VesselModule __instance, out VesselType __state) => __state = __instance.Vessel != null ? __instance.Vessel.vesselType : VesselType.Unknown;
    private static void TypePost(VesselModule __instance, VesselType __state)
    {
        var v = __instance.Vessel;
        if (v != null && v.vesselType == VesselType.Base && keptTypes.Contains(__state)) v.vesselType = __state;
    }

    // Disables itself if the official BDArmory.dll or two copies are installed.
    private static bool MultiplayerBdaPresent()
    {
        var copies = AssemblyLoader.loadedAssemblies.Where(x => x.name == "BDArmory").Select(x => x.path).ToList();
        if (copies.Count > 1)
            Debug.LogError("[BDAMultiplayerFix] " + copies.Count + " BDArmory.dll files are installed; keep only GameData/BDArmory/Plugins/BDArmory.dll. Found: " + string.Join(" | ", copies));
        if (Type.GetType("BDArmory.Multiplayer.LunaMultiplayerSystem, BDArmory") != null && Type.GetType("BDArmory.Events.MissileFiredEventArgs, BDArmory") != null) return true;
        Debug.LogError("[BDAMultiplayerFix] the loaded BDArmory.dll has no multiplayer sync (official build?). Fix is OFF. Install the patch's BDArmory.dll and remove every other BDArmory.dll from GameData.");
        return false;
    }

    public static void Apply(bool layerA, bool layerB)
    {
        LayerA = layerA; LayerB = layerB;
        var h = new Harmony("bdamultiplayerfix");
        int ok = 0, fail = 0;
        void P(Type t, string name, string pre = null, string fin = null, Type[] args = null, string post = null)
        {
            var m = t == null ? null : args == null ? AccessTools.DeclaredMethod(t, name) : AccessTools.DeclaredMethod(t, name, args);
            if (m == null) { fail++; Debug.LogError("[BDAMultiplayerFix] not found: " + t?.Name + "." + name); return; }
            HarmonyMethod H(string n) => n == null ? null : new HarmonyMethod(typeof(BDAMultiplayerFix), n);
            h.Patch(m, H(pre), H(post), null, H(fin));
            ok++;
        }
        var lmp = typeof(LunaMultiplayerSystem);
        var dmg = AccessTools.TypeByName("BDArmory.Damage.ModuleDamageService");
        P(lmp, "OnDestroy", null, null, null, nameof(LmpDestroyPost));
        P(lmp, "SendMessage", nameof(SendKindPre), null, new[] { typeof(EventArgs) });
        P(typeof(LmpClient.Systems.ModApi.ModApiSystem), "SendModMessage", nameof(SendModPre), null, new[] { typeof(string), typeof(byte[]), typeof(int), typeof(bool) });
        if (layerA || layerB)
            P(lmp, "OnActionExecuted", nameof(OnActionPre));
        if (layerA)
        {
            processReceived = AccessTools.DeclaredMethod(lmp, "ProcessReceivedMessage");
            P(lmp, "HandlerFunction", nameof(HandlerPre));
            P(lmp, "ProcessDelayedMessages", nameof(ReceivePre), nameof(ReceiveFin));
            P(dmg, "AddHealthToPart_svc", nameof(SuppressPre), nameof(SuppressFin));
            P(typeof(HitpointTracker), "ReduceArmor", nameof(ReduceArmorPre));
            P(typeof(HitpointTracker), "DestroyPart", nameof(DestroyPartPre));
            P(typeof(MissileFire), "SetTeam", nameof(SetTeamPre), null, new[] { typeof(BDArmory.Competition.BDTeam), typeof(bool) });
        }
        if (layerB)
        {
            foreach (var n in new[] { "ReduceArmor_svc", "SetDamageToPart_svc", "AddDamageToPart_svc", "AddDamageToKerbal_svc", "DestroyPart_svc" })
                P(dmg, n, nameof(SkipIfVisual));
            P(typeof(ExplosionFx), "CreateExplosion", nameof(ExplosionPre));
            P(typeof(NukeFX), "CreateExplosion", nameof(NukePre));
            P(typeof(PooledBullet), "FireBullet", nameof(FireBulletPre));
            foreach (var n in new[] { "Update", "PreCollisions", "DoCollisions", "PostCollisions", "BeehiveDetonation" })
                P(typeof(PooledBullet), n, nameof(BulletCtxPre), nameof(CtxFin));
            var routine = AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(PooledBullet), "DelayedDetonationRoutine"));
            if (routine != null) { h.Patch(routine, new HarmonyMethod(typeof(BDAMultiplayerFix), nameof(BulletRoutinePre)), null, null, new HarmonyMethod(typeof(BDAMultiplayerFix), nameof(CtxFin))); ok++; }
            else { fail++; Debug.LogError("[BDAMultiplayerFix] not found: PooledBullet.DelayedDetonationRoutine"); }
            foreach (var n in new[] { "FixedUpdate", "Update", "BeehiveDetonation" })
                P(typeof(PooledRocket), n, nameof(RocketCtxPre), nameof(CtxFin));
            P(typeof(ModuleWeapon), "FireLaser", nameof(WeaponCtxPre), nameof(CtxFin));
            P(typeof(ModuleWeapon), "FixedUpdate", nameof(RemoteGunPre));
            P(typeof(Vessel), "get_IsControllable", null, null, null, nameof(RemoteGunControllablePost));
            P(typeof(MissileFire), "GuardMode", nameof(SkipIfRemoteModule));
            foreach (var t in new[] { typeof(MissileLauncher), typeof(BDModularGuidance) })
            {
                P(t, "FireMissile", nameof(SkipIfRemoteModule), null, null, nameof(LocalLaunchPost));
                P(t, "ActivateMissileMultiplayer", null, null, null, nameof(RemoteLaunchPost));
            }
        }
        Debug.Log($"[BDAMultiplayerFix] layerA={(layerA ? "on" : "off")} layerB={(layerB ? "on" : "off")}; patched {ok}, missing {fail}");
        P(typeof(VesselRemoveMessageHandler), "HandleMessage", post: nameof(RemovedPost));
        P(typeof(VesselDecouple), "ProcessDecouple", nameof(SplitPre), post: nameof(SplitPost));
        P(typeof(LmpClient.Systems.VesselPositionSys.VesselPositionSystem), "SendSecondaryVesselPositionUpdates", nameof(WreckPositionsPre));
        P(typeof(VesselRemoveMessageSender), "SendVesselRemove", null, null, new[] { typeof(Guid), typeof(bool), typeof(string) }, nameof(OwnRemovePost));
        P(typeof(LmpClient.Systems.VesselProtoSys.VesselProtoMessageSender), "SendVesselMessage", nameof(StaleProtoPre), null, new[] { typeof(Vessel), typeof(bool), typeof(string) });
        Debug.Log($"[BDAMultiplayerFix] including LMP split cleanup: patched {ok}, missing {fail}");
        ApplyCountermeasures(h);
    }

    // Keep sending a player's wreck pieces after their own craft is destroyed, so they don't freeze for others.
    private static readonly MethodInfo updatesQueued = AccessTools.Method(typeof(LmpClient.Systems.VesselPositionSys.VesselPositionSystem), "VesselHavePositionUpdatesQueued");
    private static void WreckPositionsPre(LmpClient.Systems.VesselPositionSys.VesselPositionSystem __instance)
    {
        var active = FlightGlobals.ActiveVessel;
        if (__instance.PositionUpdateSystemReady || !HighLogic.LoadedSceneIsFlight || !FlightGlobals.ready || active == null) return;
        if (active.state != Vessel.State.DEAD && active.parts.Count > 0) return;
        if (LmpClient.VesselUtilities.VesselCommon.IsSpectating) return;
        foreach (var v in LmpClient.VesselUtilities.VesselCommon.GetSecondaryVessels().ToArray())
        {
            if (v == null || !v.loaded || v.packed || v.parts.Count == 0) continue;
            if (updatesQueued != null && (bool)updatesQueued.Invoke(__instance, new object[] { v.id })) continue;
            __instance.MessageSender.SendVesselPositionUpdate(v);
        }
    }

    // Drop updates for 30 s after reporting a craft destroyed, so others don't rebuild it as a ghost.
    private static readonly Dictionary<Guid, float> ownDestroyed = new Dictionary<Guid, float>();
    private static void OwnRemovePost(Guid vesselId, string reason)
    {
        if (reason == "Destroyed" && vesselId != Guid.Empty) ownDestroyed[vesselId] = Time.realtimeSinceStartup + 30f;
    }
    private static bool StaleProtoPre(Vessel vessel)
    {
        if (vessel == null || !ownDestroyed.TryGetValue(vessel.id, out var until)) return true;
        if (Time.realtimeSinceStartup >= until) { ownDestroyed.Remove(vessel.id); return true; }
        Debug.Log($"[BDAMultiplayerFix] dropped update for destroyed craft {vessel.id}");
        return false;
    }

    // Remove a remote piece frozen in the air for 10 s; LMP resends it if it still exists. Piloted craft are skipped.
    private static readonly Dictionary<Guid, (Vessel v, double lat, double lon, double alt, float since)> still = new Dictionary<Guid, (Vessel, double, double, double, float)>();
    private static readonly List<Guid> frozenIds = new List<Guid>();
    private static void SweepFrozen()
    {
        if (!MultiplayerState.MULTIPLAYER_ACTIVE || !HighLogic.LoadedSceneIsFlight || !FlightGlobals.ready) { still.Clear(); return; }
        string me = SettingsSystem.CurrentSettings.PlayerName;
        float now = Time.realtimeSinceStartup;
        frozenIds.Clear();
        foreach (var id in still.Keys) frozenIds.Add(id);
        foreach (var v in FlightGlobals.VesselsLoaded)
        {
            if (v == null || v.packed || v.parts.Count == 0 || v == FlightGlobals.ActiveVessel || v.situation != Vessel.Situations.FLYING
                || LockSystem.LockQuery.ControlLockExists(v.id) || LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me)) continue;
            frozenIds.Remove(v.id);
            if (!still.TryGetValue(v.id, out var s) || s.v != v || Moved(v, s.lat, s.lon, s.alt) > 2.0)
            {
                still[v.id] = (v, v.latitude, v.longitude, v.altitude, now);
                continue;
            }
            if (now - s.since < 10f) continue;
            still.Remove(v.id);
            Debug.Log($"[BDAMultiplayerFix] removed frozen piece {v.id} parts={v.parts.Count} alt={v.altitude:0} owner={LockSystem.LockQuery.GetUpdateLockOwner(v.id) ?? "-"}");
            LmpClient.Base.System<VesselRemoveSystem>.Singleton.KillVessel(v.id, true, "frozen piece with no updates");
        }
        foreach (var id in frozenIds) still.Remove(id);
    }

    private static double Moved(Vessel v, double lat, double lon, double alt) =>
        (v.mainBody.GetWorldSurfacePosition(lat, lon, alt) - v.mainBody.GetWorldSurfacePosition(v.latitude, v.longitude, v.altitude)).magnitude;

    private static readonly Dictionary<Guid, (double ut, float until)> destroyed = new Dictionary<Guid, (double, float)>();
    private static readonly List<Guid> expired = new List<Guid>();
    private static readonly List<(Vessel vessel, Guid id, double split)> lateChildren = new List<(Vessel, Guid, double)>();

    private static void RemovedPost(IServerMessageBase msg)
    {
        if (!(msg.Data is VesselRemoveMsgData r) || r.VesselId == Guid.Empty) return;
        if (!r.AddToKillList || r.Reason != "Destroyed")
        {
            destroyed.Remove(r.VesselId);
            return;
        }
        if (LmpClient.Base.System<VesselRemoveSystem>.Singleton.VesselWillBeKilled(r.VesselId))
            destroyed[r.VesselId] = (r.GameTime, Time.realtimeSinceStartup + 60f);
    }

    // LMP queues splits under the parent. Removing the child does not cancel that work.
    private static void SplitPre(VesselDecouple __instance, out Part __state)
    {
        __state = null;
        var id = __instance.NewVesselId;
        if (id == Guid.Empty || id == __instance.VesselId || !destroyed.TryGetValue(id, out var death)
            || !(death.ut >= __instance.GameTime) || Time.realtimeSinceStartup >= death.until
            || FlightGlobals.FindVessel(id) != null) return;
        var parent = FlightGlobals.FindVessel(__instance.VesselId);
        if (parent == null || parent.protoVessel == null) return;
        var part = parent.protoVessel.GetProtoPart(__instance.PartFlightId)?.partRef;
        if (part != null && part.vessel == parent && part != parent.rootPart) __state = part;
    }

    private static void SplitPost(VesselDecouple __instance, Part __state)
    {
        if (__state == null) return;
        var child = __state.vessel;
        var id = __instance.NewVesselId;
        if (child == null || child.id != id || child == FlightGlobals.ActiveVessel
            || child == FlightGlobals.FindVessel(__instance.VesselId) || child.rootPart != __state
            || LockSystem.LockQuery.ControlLockExists(id)) return;
        lateChildren.Add((child, id, __instance.GameTime));
    }


    // Undo local-only splits of a remote craft; its owner sends the real pieces.
    private static readonly List<(Vessel vessel, Guid id)> localSplits = new List<(Vessel, Guid)>();
    private static void OnLocalSplit(Vessel original, Vessel created)
    {
        if (!MultiplayerState.MULTIPLAYER_ACTIVE || !HighLogic.LoadedSceneIsFlight || original == null || created == null) return;
        if (LmpClient.Base.System<VesselDecoupleSystem>.Singleton.IgnoreEvents || !IsRemote(original)) return;
        localSplits.Add((created, created.id));
    }

    private static void RemoveLocalSplits()
    {
        foreach (var (v, id) in localSplits)
        {
            if (v == null || v.id != id || v == FlightGlobals.ActiveVessel || LockSystem.LockQuery.ControlLockExists(id)
                || LockSystem.LockQuery.UpdateLockExists(id)) continue;
            Debug.Log($"[BDAMultiplayerFix] removed local split {id} parts={v.parts.Count}");
            LmpClient.Base.System<VesselRemoveSystem>.Singleton.KillVessel(id, true, "local split of a remote craft");
        }
        localSplits.Clear();
    }

    // Let LMP finish all due splits before detaching a removed child's remaining parts.
    private void LateUpdate()
    {
        if (localSplits.Count > 0) RemoveLocalSplits();
        if (lateChildren.Count == 0) return;
        try
        {
            foreach (var item in lateChildren)
            {
                var child = item.vessel;
                var id = item.id;
                if (child == null || child.id != id || child == FlightGlobals.ActiveVessel
                    || !HighLogic.LoadedSceneIsFlight || !destroyed.TryGetValue(id, out var death)
                    || !(death.ut >= item.split) || LockSystem.LockQuery.ControlLockExists(id)) continue;
                if (FlightGlobals.FindVessel(id) != child)
                {
                    Debug.LogWarning($"[BDAMultiplayerFix] split lookup mismatch {id}");
                    continue;
                }
                Debug.Log($"[BDAMultiplayerFix] late split {id} parts={child.parts.Count} splitUT={item.split:R} removedUT={death.ut:R}");
                LmpClient.Base.System<VesselRemoveSystem>.Singleton.KillVessel(id, true, "late split after server destruction");
            }
        }
        finally { lateChildren.Clear(); }
    }


    private static void ExpireSplits()
    {
        if (!HighLogic.LoadedSceneIsFlight || !MultiplayerState.MULTIPLAYER_ACTIVE) { destroyed.Clear(); return; }
        expired.Clear();
        foreach (var entry in destroyed)
            if (Time.realtimeSinceStartup >= entry.Value.until) expired.Add(entry.Key);
        foreach (var id in expired) destroyed.Remove(id);
    }

    private void Update()
    {
        if (Time.unscaledTime >= nextFlush) { nextFlush = Time.unscaledTime + FlushInterval; FlushAll(); }
        if (LayerB && Time.unscaledTime >= nextHullSync)
        {
            bool full = Time.unscaledTime >= nextHullFull;
            nextHullSync = Time.unscaledTime + HullSyncInterval;
            if (full) nextHullFull = Time.unscaledTime + HullFullInterval;
            SyncHulls(full);
        }
        if (Time.unscaledTime >= nextSweep) { nextSweep = Time.unscaledTime + 1f; ExpireSplits(); SweepOrphanParts(); ExpireMissileQueueHead(); SweepFrozen(); }
        if (RemoteGuns.Count > 64) RemoteGuns.RemoveWhere(w => w == null);
        if (Exploding.Count > 256) Exploding.RemoveWhere(p => p == null);
        if (DeadSent.Count > 256) DeadSent.RemoveWhere(p => p == null);
        if (LocalMissiles.Count > 256) LocalMissiles.RemoveWhere(p => p == null);
        if (RemoteMissiles.Count > 256) RemoteMissiles.RemoveWhere(p => p == null);
    }

    // Remove parts still holding a destroyed vessel on two sweeps in a row; their modules throw every frame.
    private static void SweepOrphanParts()
    {
        if (!MultiplayerState.MULTIPLAYER_ACTIVE || !HighLogic.LoadedSceneIsFlight) { Orphans.Clear(); return; }
        var seen = new HashSet<Part>();
        var removed = new List<string>();
        foreach (var p in FindObjectsByType<Part>(FindObjectsSortMode.None))
        {
            if (ReferenceEquals(p.vessel, null) || p.vessel != null) continue;
            if (Orphans.Contains(p)) { removed.Add(p.partInfo != null ? p.partInfo.name : p.name); Destroy(p.gameObject); }
            else seen.Add(p);
        }
        Orphans.Clear();
        Orphans.UnionWith(seen);
        if (removed.Count > 0) Debug.Log($"[BDAMultiplayerFix] removed {removed.Count} orphaned part(s) of destroyed vessels: {string.Join(", ", removed)}");
    }

    private static readonly Type[] Services =
    {
        typeof(DamageService), typeof(ExplosionEventService), typeof(VesselTeamChangeEventService), typeof(ForceEventService),
        typeof(TurretAimEventService), typeof(WeaponFireEventService), typeof(MissileFiredEventService), typeof(RequestTeamEventService)
    };

    // Unhook each flight scene's old LunaMultiplayerSystem, or every event is sent once per earlier scene.
    private static void LmpDestroyPost(LunaMultiplayerSystem __instance)
    {
        lateChildren.Clear();
        destroyed.Clear();
        int n = 0;
        try
        {
            GameEvents.onVesselLoaded.Remove((EventData<Vessel>.OnEvent)Delegate.CreateDelegate(typeof(EventData<Vessel>.OnEvent), __instance, "OnVesselLoad"));
            var get = AccessTools.Method(typeof(BDArmory.Initialization.Dependencies), "Get");
            var handler = AccessTools.Method(typeof(LunaMultiplayerSystem), "OnActionExecuted");
            foreach (var st in Services)
            {
                var service = get.MakeGenericMethod(st).Invoke(null, null);
                var ev = service?.GetType().GetEvent("OnActionExecuted");
                if (ev == null) continue;
                ev.RemoveEventHandler(service, Delegate.CreateDelegate(ev.EventHandlerType, __instance, handler));
                n++;
            }
        }
        catch (Exception e) { Debug.LogWarning("[BDAMultiplayerFix] unhooking old multiplayer system failed: " + e.Message); }
        Debug.Log($"[BDAMultiplayerFix] unhooked old multiplayer system ({n} services)");
    }

    // Owner = pilot (control lock), else the player simulating it (update lock), else nobody.
    public static string Owner(Vessel v)
    {
        try
        {
            var q = LockSystem.LockQuery;
            if (q.ControlLockExists(v.id)) return q.GetControlLockOwner(v.id);
            if (q.UpdateLockExists(v.id)) return q.GetUpdateLockOwner(v.id);
        }
        catch { }
        return null;
    }

    // A vessel with no owner counts as local on every client, so its damage is never dropped.
    public static bool IsRemote(Vessel v)
    {
        if (!MultiplayerState.MULTIPLAYER_ACTIVE || v == null) return false;
        var owner = Owner(v);
        return owner != null && owner != SettingsSystem.CurrentSettings.PlayerName;
    }

    // ---------- layer A: receive ----------
    private sealed class Binder : SerializationBinder
    {
        public override Type BindToType(string assemblyName, string typeName)
        {
            bool bda = assemblyName.StartsWith("BDArmory,");
            bool sys = assemblyName.StartsWith("mscorlib,") || assemblyName.StartsWith("UnityEngine");
            if (!AllowedTypes.Contains(typeName) || (typeName.StartsWith("BDArmory.") ? !bda : !sys))
                throw new SerializationException("blocked type " + typeName);
            return null;
        }
    }

    private static bool HandlerPre(LunaMultiplayerSystem __instance, byte[] messageData)
    {
        Lmp = __instance;
        BdaMessage msg;
        try
        {
            using (var ms = new MemoryStream(messageData))
                msg = (BdaMessage)new BinaryFormatter { Binder = new Binder() }.Deserialize(ms);
        }
        catch (Exception e) { Debug.LogWarning("[BDAMultiplayerFix] dropped bad message: " + e.Message); return false; }
        if (msg?.Content == null || !AllowedTypes.Contains(msg.Content.GetType().FullName)) return false;
        Receiving = true; ReceivingType = msg.Content.GetType();
        try { processReceived.Invoke(__instance, new object[] { msg }); }
        catch (Exception e) { Debug.LogWarning("[BDAMultiplayerFix] message failed: " + (e.InnerException ?? e).Message); }
        finally { Receiving = false; ReceivingType = null; }
        return false;
    }

    private static void ReceivePre() => Receiving = true;
    private static Exception ReceiveFin(Exception __exception) { Receiving = false; return __exception; }

    // ---------- send ----------
    private static bool OnActionPre(LunaMultiplayerSystem __instance, EventArgs eventArgs)
    {
        Lmp = __instance;
        if (!MultiplayerState.MULTIPLAYER_ACTIVE) return false;
        if (LayerA && (Receiving || SuppressPublish) && !IsTeamReply(eventArgs)) return false;
        if (!LayerB) return true;
        if (VisualDepth > 0) return false;
        switch (eventArgs)
        {
            case WeaponFireEventArgs w: return !IsRemoteId(w.VesselId);
            case TurretAimEventArgs t: return !IsRemoteId(t.VesselId);
            case VesselTeamChangeEventArgs c: return !IsRemoteId(c.VesselId);
            case DamageEventArgs d:
                // A remote part already sent at 0 hitpoints stays alive here until LMP removes it; more hits on it are wasted.
                var hit = RemotePart(d);
                if (hit != null)
                {
                    if ((hit.FindModuleImplementing<HitpointTracker>()?.Hitpoints ?? 1f) > 0f) DeadSent.Remove(hit);
                    else if (!DeadSent.Add(hit)) return false;
                }
                long key = Key(d);
                if (d.Operation == DamageOperation.Add && d.Armor <= 0f && d.Damage > 0f)
                {
                    if (PendingDamage.TryGetValue(key, out var p)) p.Damage += d.Damage;
                    else { PendingDamage[key] = (DamageEventArgs)CloneArgs.Invoke(d, null); PendingOrder.Add(key); }
                    return false;
                }
                Flush(key);
                return true;
        }
        return true;
    }

    private static readonly MethodInfo CloneArgs = AccessTools.Method(typeof(object), "MemberwiseClone");

    // The owner's answer to a team request is published while the request is being received; let only that through.
    private static bool IsTeamReply(EventArgs e) =>
        Receiving && ReceivingType == typeof(RequestTeamEventArgs) && e is VesselTeamChangeEventArgs c &&
        MultiplayerState.MULTIPLAYER_VESSELS_OWNED.Contains(c.VesselId) && !IsRemoteId(c.VesselId);

    // Send reliably, except turret aim where only the latest value matters.
    private static void SendKindPre(EventArgs message) => sendReliable = !(message is TurretAimEventArgs);

    private static bool SendModPre(LmpClient.Systems.ModApi.ModApiSystem __instance, string modName, byte[] messageData, int numBytes, bool relay)
    {
        bool cm = modName == CmMod;
        if (messageData == null || (!cm && (modName != "BDArmory" || !sendReliable))) return true;
        if (!cm) sendReliable = false;
        var data = LmpClient.Network.NetworkMain.CliMsgFactory.CreateNewMessageData<LmpCommon.Message.Data.ModMsgData>();
        if (data.Data.Length < numBytes) data.Data = new byte[numBytes];
        Array.Copy(messageData, data.Data, numBytes);
        data.NumBytes = numBytes; data.Relay = relay; data.ModName = modName; data.Reliable = true;
        __instance.MessageSender.SendMessage(data);
        return false;
    }

    // Drop a deferred launch stuck 15 s at the head of the queue so later ones go.
    private static void ExpireMissileQueueHead()
    {
        var q = LunaMultiplayerSystem.missileMessagePending;
        if (q == null || q.Count == 0) { queueHead = null; return; }
        var head = q.Peek();
        if (!ReferenceEquals(head, queueHead)) { queueHead = head; queueHeadSince = Time.unscaledTime; return; }
        if (Time.unscaledTime - queueHeadSince < 15f) return;
        q.Dequeue(); queueHead = null;
        Debug.Log($"[BDAMultiplayerFix] dropped a missile launch that waited 15 s for vessel {head.VesselId}");
    }

    private static bool IsRemoteId(Guid id) => IsRemote(FlightGlobals.FindVessel(id));

    private static Part RemotePart(DamageEventArgs d)
    {
        var v = FlightGlobals.FindVessel(d.VesselGuid);
        if (v == null || !IsRemote(v)) return null;
        for (int i = 0; i < v.parts.Count; i++) if (v.parts[i].flightID == d.PartFlightId) return v.parts[i];
        return null;
    }

    private static long Key(DamageEventArgs d) => ((long)d.VesselGuid.GetHashCode() << 32) ^ d.PartFlightId;

    private static void Flush(long key)
    {
        if (!PendingDamage.TryGetValue(key, out var d)) return;
        PendingDamage.Remove(key);
        PendingOrder.Remove(key);
        if (Lmp == null || !MultiplayerState.MULTIPLAYER_ACTIVE) return;
        try { Lmp.SendMessage(d); } catch (Exception ex) { Debug.LogWarning("[BDAMultiplayerFix] send failed: " + ex.Message); }
    }

    private static void FlushAll()
    {
        if (PendingOrder.Count == 0) return;
        foreach (var k in PendingOrder.ToArray()) Flush(k);
    }

    // Healing was sent as damage; keep it local.
    private static void SuppressPre() => SuppressPublish = true;
    private static Exception SuppressFin(Exception __exception) { SuppressPublish = false; return __exception; }

    // No vessel in the editor.
    private static void SetTeamPre(MissileFire __instance, ref bool publish)
    {
        if (__instance.vessel == null) publish = false;
    }

    // Armour panel: destroy once.
    private static bool ReduceArmorPre(HitpointTracker __instance) => !Exploding.Contains(__instance.part);
    private static bool DestroyPartPre(HitpointTracker __instance) => Exploding.Add(__instance.part);

    // ---------- layer B: authority ----------
    private static bool SkipIfVisual() => VisualDepth == 0;

    // Missiles keep the side decided at launch, even if locks change in flight.
    private static void ExplosionPre(Part explosivePart, ref bool isfx)
    {
        if (VisualDepth > 0) { isfx = true; return; }
        if (explosivePart == null || LocalMissiles.Contains(explosivePart)) return;
        if (RemoteMissiles.Contains(explosivePart) || IsRemote(explosivePart.vessel)) isfx = true;
    }

    private static bool NukePre(Part nukePart)
    {
        if (VisualDepth > 0) return false;
        if (nukePart == null || LocalMissiles.Contains(nukePart)) return true;
        return !RemoteMissiles.Contains(nukePart) && !IsRemote(nukePart.vessel);
    }

    // Each bullet keeps the side decided when it was fired.
    private static void FireBulletPre(PooledBullet.SourceInfo sourceInfo, ref bool isVisualOnly)
    {
        if (sourceInfo != null && IsRemote(sourceInfo.vessel)) isVisualOnly = true;
    }

    private static void BulletCtxPre(PooledBullet __instance, ref bool __state)
    {
        __state = __instance.OnlyVisual;
        if (__state) VisualDepth++;
    }

    private static void BulletRoutinePre(object __instance, ref bool __state)
    {
        __state = Traverse.Create(__instance).Field("<>4__this").GetValue() is PooledBullet b && b.OnlyVisual;
        if (__state) VisualDepth++;
    }

    private static void RocketCtxPre(PooledRocket __instance, ref bool __state)
    {
        __state = IsRemote(__instance.sourceVessel);
        if (__state) VisualDepth++;
    }

    private static void WeaponCtxPre(ModuleWeapon __instance, ref bool __state)
    {
        __state = IsRemote(__instance.vessel);
        if (__state) VisualDepth++;
    }

    private static Exception CtxFin(bool __state, Exception __exception)
    {
        if (__state && VisualDepth > 0) VisualDepth--;
        return __exception;
    }

    // Another player's gun: switch our copy on while their fire flag is set, so their shots show here (visual only).
    private static void RemoteGunPre(ModuleWeapon __instance)
    {
        var v = __instance.vessel;
        if (v == null || v.packed) return;
        bool tracked = RemoteGuns.Contains(__instance);
        if (!__instance.MultiplayerFire && !tracked) return;
        if (!IsRemote(v)) { if (tracked) RemoteGuns.Remove(__instance); return; }
        if (__instance.MultiplayerFire)
        {
            RemoteGuns.Add(__instance);
            if (__instance.weaponState != ModuleWeapon.WeaponStates.Enabled) __instance.weaponState = ModuleWeapon.WeaponStates.Enabled;
        }
        else if (tracked)
        {
            RemoteGuns.Remove(__instance);
            __instance.weaponState = ModuleWeapon.WeaponStates.Disabled;
        }
    }

    // A remote copy can read as uncontrollable here, which would switch its firing gun off again.
    private static void RemoteGunControllablePost(Vessel __instance, ref bool __result)
    {
        if (__result || RemoteGuns.Count == 0) return;
        foreach (var w in RemoteGuns) if (w != null && w.vessel == __instance) { __result = true; return; }
    }

    // The owner re-sends hitpoints of its own damaged parts, so copies that LMP reloaded or that missed hits catch up.
    private static void SyncHulls(bool full)
    {
        if (!MultiplayerState.MULTIPLAYER_ACTIVE || !HighLogic.LoadedSceneIsFlight) return;
        if (Lmp == null) Lmp = FindObjectOfType<LunaMultiplayerSystem>();
        if (Lmp == null) return;
        if (HullSent.Count > 4096) { var dead = new List<HitpointTracker>(); foreach (var k in HullSent.Keys) if (k == null) dead.Add(k); foreach (var k in dead) HullSent.Remove(k); }
        string me = SettingsSystem.CurrentSettings.PlayerName;
        foreach (var v in FlightGlobals.VesselsLoaded)
        {
            if (v == null || v.packed || Owner(v) != me) continue;
            foreach (var p in v.parts)
            {
                var t = p.FindModuleImplementing<HitpointTracker>();
                if (t == null || t.Hitpoints <= 0f) continue;
                bool known = HullSent.TryGetValue(t, out float last);
                if (!known) { HullSent[t] = t.Hitpoints; if (t.Hitpoints >= t.GetMaxHitpoints()) continue; }
                else if (Mathf.Approximately(last, t.Hitpoints) && !(full && t.Hitpoints < t.GetMaxHitpoints())) continue;
                HullSent[t] = t.Hitpoints;
                try
                {
                    Lmp.SendMessage(new DamageEventArgs
                    {
                        VesselId = v.GetInstanceID(), PartId = p.GetInstanceID(), VesselGuid = v.id,
                        PartFlightId = p.flightID, PartCraftId = p.craftID, Damage = t.Hitpoints, Operation = DamageOperation.Set
                    });
                }
                catch (Exception e) { Debug.LogWarning("[BDAMultiplayerFix] hull sync failed: " + e.Message); return; }
            }
        }
    }

    private static bool SkipIfRemoteModule(PartModule __instance) => !IsRemote(__instance.vessel);

    private static void LocalLaunchPost(MissileBase __instance)
    {
        if (__instance.HasFired && __instance.vessel != null) foreach (var p in __instance.vessel.parts) LocalMissiles.Add(p);
    }

    private static void RemoteLaunchPost(MissileBase __instance)
    {
        if (__instance.vessel != null) foreach (var p in __instance.vessel.parts) { LocalMissiles.Remove(p); RemoteMissiles.Add(p); }
    }
}
