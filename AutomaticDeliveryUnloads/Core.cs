// Core.cs - Auto Unload Delivery Vans (Perf MVP++) - NavMesh-safe + better diagnostics
//
// Key fixes vs prior perf version:
// 1) Van access point is ALWAYS a custom point snapped to NavMesh (no trunk transform).
//    This fixes "Can't reach van" issues that prevent any route from being created.
// 2) Increased destination distance gate for huge bases (default 500m).
// 3) Added optional debug lines that explain WHY a van/destination was rejected.
//
// Behavior:
// - Server/host only.
// - Packagers opportunistically start MoveItemBehaviour jobs to move items from active DeliveryVehicle cargo to any reachable
//   accepting ITransitEntity destination with capacity.
//
// Notes:
// - No heavy per-tick global scans.
// - Vans tracked via Activate/Deactivate + a low-frequency catch-up scan.
// - Destinations are rebuilt infrequently (default 30s).

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using UnityEngine.AI;

using FishNet;

using ScheduleOne.Delivery;
using ScheduleOne.Employees;
using ScheduleOne.ItemFramework;
using ScheduleOne.Management;
using ScheduleOne.Storage;
using ScheduleOne.Vehicles;

[assembly: MelonInfo(typeof(AutoUnloadVansPerf3.AutoUnloadVansMod), "Auto Unload Delivery Vans (Perf MVP++)", "0.2.2", "You")]
[assembly: MelonGame(null, "Schedule I")]

namespace AutoUnloadVansPerf3
{
    public class AutoUnloadVansMod : MelonMod
    {
        private static HarmonyLib.Harmony _harmony = null!;

        public override void OnInitializeMelon()
        {
            _harmony = new HarmonyLib.Harmony("auto.unload.vans.perf.mvp.pp");
            _harmony.PatchAll(typeof(Patches).Assembly);
            MelonLogger.Msg("Auto Unload Delivery Vans (Perf MVP++) loaded.");
        }
    }

    internal static class Patches
    {
        // =========================
        // Tunables
        // =========================

        // In huge saves, keep destination refresh high. (This is the big scan.)
        private const float DESTINATION_REFRESH_SECONDS = 30f;

        // Catch-up scan for vans (DeliveryVehicle count should be tiny).
        private const float VAN_REFRESH_SECONDS = 5f;

        // Throttle per packager.
        private const float PER_PACKAGER_TRY_COOLDOWN_SECONDS = 1.0f;

        // Huge base friendly: allow far destinations.
        private const float MAX_DESTINATION_DISTANCE_METERS = 500f;

        // Debug logging. Turn on temporarily to troubleshoot.
        private const bool DEBUG_LOG = true;

        // =========================
        // State / caches
        // =========================

        private static readonly List<DeliveryVehicle> ActiveVans = new();
        private static float _nextVanRefreshTime = 0f;

        // VehicleId -> packager weak ref
        private static readonly Dictionary<int, WeakReference<Packager>> VanReservationsByVehicleId = new();

        // PackagerId -> next try time
        private static readonly Dictionary<int, float> PackagerNextTryTime = new();

        // Cached accepting destinations
        private static float _nextDestinationRefreshTime = 0f;
        private static readonly List<ITransitEntity> CachedDestinations = new();

        // Cached van adapters per vehicle instance id
        private static readonly Dictionary<int, VanTransitEntity> VanAdapters = new();

        // =========================
        // DeliveryVehicle hooks
        // =========================

        [HarmonyPatch(typeof(DeliveryVehicle), "Activate")]
        private static class DeliveryVehicle_Activate_Patch
        {
            private static void Postfix(DeliveryVehicle __instance)
            {
                try
                {
                    if (!InstanceFinder.IsServer) return;
                    if (__instance?.Vehicle == null) return;

                    if (!ActiveVans.Contains(__instance))
                        ActiveVans.Add(__instance);

                    // Prime adapter (ensures access point exists)
                    if (__instance.Vehicle.Storage != null)
                        GetOrCreateVanAdapter(__instance.Vehicle, __instance.Vehicle.Storage);

                    if (DEBUG_LOG)
                        MelonLogger.Msg($"[AutoUnload] DeliveryVehicle activated. ActiveVans={ActiveVans.Count}");
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"[AutoUnload] DeliveryVehicle.Activate postfix exception: {ex}");
                }
            }
        }

        [HarmonyPatch(typeof(DeliveryVehicle), "Deactivate")]
        private static class DeliveryVehicle_Deactivate_Patch
        {
            private static void Prefix(DeliveryVehicle __instance)
            {
                try
                {
                    if (__instance == null) return;

                    ActiveVans.Remove(__instance);

                    var veh = __instance.Vehicle;
                    if (veh != null)
                    {
                        int key = veh.GetInstanceID();
                        VanReservationsByVehicleId.Remove(key);
                        VanAdapters.Remove(key);
                    }

                    if (DEBUG_LOG)
                        MelonLogger.Msg($"[AutoUnload] DeliveryVehicle deactivated. ActiveVans={ActiveVans.Count}");
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"[AutoUnload] DeliveryVehicle.Deactivate prefix exception: {ex}");
                }
            }
        }

        // =========================
        // Packager hook (postfix, throttled)
        // =========================

        [HarmonyPatch(typeof(Packager), "UpdateBehaviour")]
        private static class Packager_UpdateBehaviour_Patch
        {
            private static void Postfix(Packager __instance)
            {
                try
                {
                    if (!InstanceFinder.IsServer) return;
                    if (__instance == null) return;

                    // Already working? don't interfere.
                    if (__instance.PackagingBehaviour != null && __instance.PackagingBehaviour.Active) return;
                    if (__instance.MoveItemBehaviour != null && __instance.MoveItemBehaviour.Active) return;
                    if (__instance.Fired) return;

                    // Ensure vans tracked even if they existed before mod loaded.
                    RefreshActiveVansIfNeeded();

                    if (ActiveVans.Count == 0)
                        return;

                    // Throttle per packager
                    int pid = __instance.GetInstanceID();
                    float now = Time.time;
                    if (PackagerNextTryTime.TryGetValue(pid, out float nextTry) && now < nextTry)
                        return;
                    PackagerNextTryTime[pid] = now + PER_PACKAGER_TRY_COOLDOWN_SECONDS;

                    TryStartUnloadJob(__instance);
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"[AutoUnload] Packager.UpdateBehaviour postfix exception: {ex}");
                }
            }
        }

        // =========================
        // Catch-up scan for vans
        // =========================

        private static void RefreshActiveVansIfNeeded()
        {
            float now = Time.time;
            if (now < _nextVanRefreshTime) return;
            _nextVanRefreshTime = now + VAN_REFRESH_SECONDS;

            var vans = UnityEngine.Object.FindObjectsOfType<DeliveryVehicle>();

            ActiveVans.RemoveAll(v => v == null);

            for (int i = 0; i < vans.Length; i++)
            {
                var dv = vans[i];
                if (dv?.Vehicle == null) continue;
                if (!ActiveVans.Contains(dv))
                    ActiveVans.Add(dv);
            }

            if (DEBUG_LOG)
                MelonLogger.Msg($"[AutoUnload] Refreshed vans: {ActiveVans.Count}");
        }

        // =========================
        // Core logic
        // =========================

        private static bool TryStartUnloadJob(Packager packager)
        {
            if (!TryBuildUnloadRoute(packager, out AdvancedTransitRoute route, out ItemInstance item, out string reason))
            {
                if (DEBUG_LOG && !string.IsNullOrEmpty(reason))
                    MelonLogger.Msg($"[AutoUnload] No unload job for {packager.name}: {reason}");
                return false;
            }

            try
            {
                packager.MoveItemBehaviour.Initialize(route, item, item.Quantity, false);
                packager.MoveItemBehaviour.Enable_Networked();

                if (DEBUG_LOG)
                    MelonLogger.Msg($"[AutoUnload] START: {packager.name} unloading {item.Quantity}x {item.ID} from {route.Source.Name} -> {route.Destination.Name}");

                return true;
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[AutoUnload] Failed to start unload job: {ex}");
                return false;
            }
        }

        private static bool TryBuildUnloadRoute(
            Packager packager,
            out AdvancedTransitRoute route,
            out ItemInstance item,
            out string reason)
        {
            route = null!;
            item = null!;
            reason = string.Empty;

            CleanupReservations();
            RefreshDestinationCacheIfNeeded();

            if (CachedDestinations.Count == 0)
            {
                reason = "No accepting ITransitEntity destinations found (CachedDestinations=0).";
                return false;
            }

            // Iterate active vans (usually a tiny list)
            for (int i = 0; i < ActiveVans.Count; i++)
            {
                var dv = ActiveVans[i];
                if (dv == null) continue;

                var vehicle = dv.Vehicle;
                if (vehicle == null) continue;

                var storage = vehicle.Storage;
                if (storage == null) continue;

                if (!vehicle.IsVisible) continue;
                if (storage.ItemCount <= 0) continue;

                int vehicleId = vehicle.GetInstanceID();

                if (IsReservedByOtherPackager(vehicleId, packager))
                    continue;

                var vanTransit = GetOrCreateVanAdapter(vehicle, storage);
                if (vanTransit == null)
                    continue;

                // Pick an item from van quickly
                ItemInstance? sourceItem = null;
                var outputSlots = vanTransit.OutputSlots;
                if (outputSlots != null)
                {
                    for (int s = 0; s < outputSlots.Count; s++)
                    {
                        var slot = outputSlots[s];
                        if (slot?.ItemInstance != null && slot.ItemInstance.Quantity > 0)
                        {
                            sourceItem = slot.ItemInstance;
                            break;
                        }
                    }
                }
                if (sourceItem == null)
                    continue;

                // Reachability to van is a common failure
                if (!packager.Movement.CanGetTo(vanTransit, 1f))
                {
                    if (DEBUG_LOG)
                    {
                        var ap = vanTransit.AccessPoints != null && vanTransit.AccessPoints.Length > 0 ? vanTransit.AccessPoints[0] : null;
                        MelonLogger.Msg($"[AutoUnload] Reject van: packager can't reach van access point. Van={vehicle.VehicleName} Item={sourceItem.ID} AP={(ap != null ? ap.position.ToString() : "null")}");
                    }
                    continue;
                }

                if (!TryFindDestination(packager, vanTransit, sourceItem, out ITransitEntity dest, out ItemInstance toMove))
                {
                    if (DEBUG_LOG)
                        MelonLogger.Msg($"[AutoUnload] Reject van: no destination for item {sourceItem.ID} (qty {sourceItem.Quantity}).");
                    continue;
                }

                route = new AdvancedTransitRoute(vanTransit, dest);
                item = toMove;

                ReserveVan(vehicleId, packager);
                return true;
            }

            reason = "No eligible vans with reachable destinations found.";
            return false;
        }

        private static bool TryFindDestination(
            Packager packager,
            ITransitEntity source,
            ItemInstance sourceItem,
            out ITransitEntity destination,
            out ItemInstance toMove)
        {
            destination = null!;
            toMove = null!;

            float maxDistSqr = MAX_DESTINATION_DISTANCE_METERS * MAX_DESTINATION_DISTANCE_METERS;
            Vector3 pPos = packager.transform.position;

            for (int i = 0; i < CachedDestinations.Count; i++)
            {
                var te = CachedDestinations[i];
                if (te == null) continue;
                if (ReferenceEquals(te, source)) continue;
                if (te.IsDestroyed) continue;
                if (!te.IsAcceptingItems) continue;

                var aps = te.AccessPoints;
                if (aps == null || aps.Length == 0) continue;

                var ap = aps[0];
                if (ap == null) continue;

                // distance gate
                if ((ap.position - pPos).sqrMagnitude > maxDistSqr)
                    continue;

                // capacity gate
                int cap = te.GetInputCapacityForItem(sourceItem, null, true);
                if (cap <= 0) continue;

                int moveQty = Math.Min(cap, sourceItem.Quantity);
                var copy = sourceItem.GetCopy(moveQty);

                // inventory capacity gate
                if (packager.Inventory.GetCapacityForItem(copy) <= 0)
                    continue;

                // navmesh reachability last (expensive)
                if (!packager.Movement.CanGetTo(te, 1f))
                    continue;

                destination = te;
                toMove = copy;
                return true;
            }

            return false;
        }

        private static void RefreshDestinationCacheIfNeeded()
        {
            float now = Time.time;
            if (now < _nextDestinationRefreshTime && CachedDestinations.Count > 0)
                return;

            _nextDestinationRefreshTime = now + DESTINATION_REFRESH_SECONDS;

            var monos = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>();

            CachedDestinations.Clear();
            for (int i = 0; i < monos.Length; i++)
            {
                var m = monos[i];
                if (m == null) continue;
                if (m is not ITransitEntity te) continue;

                if (te.IsDestroyed) continue;
                if (!te.IsAcceptingItems) continue;

                var aps = te.AccessPoints;
                if (aps == null || aps.Length == 0) continue;

                CachedDestinations.Add(te);
            }

            if (DEBUG_LOG)
                MelonLogger.Msg($"[AutoUnload] Refreshed destinations: {CachedDestinations.Count}");
        }

        private static VanTransitEntity GetOrCreateVanAdapter(LandVehicle vehicle, StorageEntity storage)
        {
            int key = vehicle.GetInstanceID();

            if (VanAdapters.TryGetValue(key, out var existing) && existing != null)
            {
                existing.Bind(vehicle, storage);
                return existing;
            }

            var adapter = vehicle.GetComponent<VanTransitEntity>();
            if (adapter == null)
                adapter = vehicle.gameObject.AddComponent<VanTransitEntity>();

            adapter.Bind(vehicle, storage);
            VanAdapters[key] = adapter;
            return adapter;
        }

        // =========================
        // Reservations
        // =========================

        private static bool IsReservedByOtherPackager(int vehicleId, Packager requester)
        {
            if (!VanReservationsByVehicleId.TryGetValue(vehicleId, out var wr))
                return false;

            if (!wr.TryGetTarget(out var other) || other == null)
            {
                VanReservationsByVehicleId.Remove(vehicleId);
                return false;
            }

            if (ReferenceEquals(other, requester))
                return false;

            if (other.MoveItemBehaviour != null && other.MoveItemBehaviour.Active)
                return true;

            VanReservationsByVehicleId.Remove(vehicleId);
            return false;
        }

        private static void ReserveVan(int vehicleId, Packager packager)
        {
            VanReservationsByVehicleId[vehicleId] = new WeakReference<Packager>(packager);
        }

        private static void CleanupReservations()
        {
            if (VanReservationsByVehicleId.Count == 0) return;

            var deadKeys = new List<int>();
            foreach (var kv in VanReservationsByVehicleId)
            {
                if (!kv.Value.TryGetTarget(out var p) || p == null)
                    deadKeys.Add(kv.Key);
            }
            for (int i = 0; i < deadKeys.Count; i++)
                VanReservationsByVehicleId.Remove(deadKeys[i]);
        }
    }

    /// <summary>
    /// Adapter: makes a LandVehicle's StorageEntity look like an ITransitEntity (SOURCE-only).
    /// The critical part is AccessPoints: we provide a point snapped to NavMesh.
    /// </summary>
    public class VanTransitEntity : MonoBehaviour, ITransitEntity
    {
        private LandVehicle _vehicle = null!;
        private StorageEntity _storage = null!;
        private Transform _accessPoint = null!;
        private Guid _guid = Guid.Empty;

        public Guid GUID => _guid;
        public string Name => $"Delivery Van ({_vehicle?.VehicleName ?? "Vehicle"})";

        public List<ItemSlot> InputSlots { get; set; } = new List<ItemSlot>();
        public List<ItemSlot> OutputSlots { get; set; } = new List<ItemSlot>();

        public Transform LinkOrigin => _vehicle != null ? _vehicle.transform : this.transform;
        public Transform[] AccessPoints => _accessPoint != null ? new[] { _accessPoint } : Array.Empty<Transform>();

        public bool Selectable => false;
        public bool IsAcceptingItems => false;
        public bool IsDestroyed => this == null || gameObject == null;

        public void Bind(LandVehicle vehicle, StorageEntity storage)
        {
            _vehicle = vehicle;
            _storage = storage;

            OutputSlots = _storage?.ItemSlots ?? new List<ItemSlot>();
            InputSlots = new List<ItemSlot>();

            EnsureAccessPoint_NavMeshSnapped();
            EnsureGuid();
        }

        private void EnsureAccessPoint_NavMeshSnapped()
        {
            // Always rebuild if missing; if already present, keep it.
            if (_accessPoint != null) return;

            var go = new GameObject("VanTransitAccessPoint");
            go.transform.SetParent(transform, false);

            // Desired spot: behind vehicle near ground
            Vector3 desired = transform.position - transform.forward * 2.0f + Vector3.up * 0.25f;

            // Snap to navmesh so CanGetTo succeeds
            if (NavMesh.SamplePosition(desired, out NavMeshHit hit, 5f, NavMesh.AllAreas))
            {
                go.transform.position = hit.position;
            }
            else
            {
                go.transform.position = desired;
            }

            go.transform.rotation = transform.rotation;
            _accessPoint = go.transform;
        }

        private void EnsureGuid()
        {
            if (_guid != Guid.Empty) return;

            var src = (_vehicle != null && _vehicle.GUID != Guid.Empty) ? _vehicle.GUID : Guid.NewGuid();
            var bytes = src.ToByteArray();
            bytes[0] ^= 0xA5;
            bytes[1] ^= 0x5A;
            bytes[2] ^= 0xC3;
            bytes[3] ^= 0x3C;
            _guid = new Guid(bytes);
        }

        public void ShowOutline(Color color) { }
        public void HideOutline() { }
    }
}
