using System;
using System.Collections.Generic;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

using FishNet;

using ScheduleOne.Delivery;
using ScheduleOne.ItemFramework;
using ScheduleOne.Vehicles;

[assembly: MelonInfo(typeof(LoadingDockRouteFix.LoadingDockRouteFixMod), "Loading Dock Route Fix", "0.1.0", "You")]
[assembly: MelonGame(null, "Schedule I")]

namespace LoadingDockRouteFix
{
    public class LoadingDockRouteFixMod : MelonMod
    {
        private static HarmonyLib.Harmony _harmony = null!;

        public override void OnInitializeMelon()
        {
            _harmony = new HarmonyLib.Harmony("schedule1.loadingdock.routefix");
            _harmony.PatchAll(typeof(Patches).Assembly);
            MelonLogger.Msg("Loading Dock Route Fix loaded.");
        }
    }

    internal static class Patches
    {
        // Optional: set true temporarily if you want to confirm it’s firing.
        private const bool DEBUG_LOG = false;

        /// <summary>
        /// DeliveryVehicle.Activate calls instance.LoadingDock.SetStaticOccupant(vehicle).
        /// Vanilla LoadingDock only populates OutputSlots from DynamicOccupant (VehicleDetector).
        /// This patch ensures StaticOccupant immediately exposes OutputSlots so routes work reliably.
        /// </summary>
        [HarmonyPatch(typeof(LoadingDock), "SetStaticOccupant")]
        private static class LoadingDock_SetStaticOccupant_Patch
        {
            private static void Postfix(LoadingDock __instance, LandVehicle vehicle)
            {
                try
                {
                    if (!InstanceFinder.IsServer)
                        return;

                    if (__instance == null)
                        return;

                    // Always clear and repopulate. (Safe because LoadingDock already does this for dynamic occupant.)
                    __instance.InputSlots ??= new List<ItemSlot>();
                    __instance.OutputSlots ??= new List<ItemSlot>();

                    __instance.InputSlots.Clear();
                    __instance.OutputSlots.Clear();

                    if (vehicle != null && vehicle.Storage != null && vehicle.Storage.ItemSlots != null)
                    {
                        __instance.OutputSlots.AddRange(vehicle.Storage.ItemSlots);

                        // Also update the first access point to a sensible spot behind the vehicle,
                        // similar to RefreshOccupant() logic.
                        if (__instance.accessPoints != null && __instance.accessPoints.Length > 0 && __instance.accessPoints[0] != null)
                        {
                            Vector3 pos = vehicle.transform.position - vehicle.transform.forward * (vehicle.BoundingBoxDimensions.z / 2f + 0.6f);
                            __instance.accessPoints[0].position = pos;
                            __instance.accessPoints[0].rotation = Quaternion.LookRotation(vehicle.transform.forward, Vector3.up);

                            // Keep it level
                            var lp = __instance.accessPoints[0].localPosition;
                            __instance.accessPoints[0].localPosition = new Vector3(lp.x, 0f, lp.z);
                        }

                        if (DEBUG_LOG)
                            MelonLogger.Msg($"[DockFix] Dock '{__instance.Name}' now exposes {__instance.OutputSlots.Count} output slots from StaticOccupant.");
                    }
                    else
                    {
                        if (DEBUG_LOG)
                            MelonLogger.Msg($"[DockFix] Dock '{__instance.Name}' StaticOccupant cleared (no vehicle).");
                    }

                    // Loading docks are a source, so generally not accepting items.
                    __instance.IsAcceptingItems = false;
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"[DockFix] SetStaticOccupant postfix exception: {ex}");
                }
            }
        }

        /// <summary>
        /// Optional: When the dock detects a dynamic occupant (VehicleDetector), it already sets OutputSlots.
        /// We just make sure it doesn't accidentally behave like a destination.
        /// </summary>
        [HarmonyPatch(typeof(LoadingDock), "Awake")]
        private static class LoadingDock_Awake_Patch
        {
            private static void Postfix(LoadingDock __instance)
            {
                try
                {
                    if (__instance == null) return;
                    __instance.IsAcceptingItems = false;
                }
                catch { }
            }
        }
    }
}
