using HarmonyLib;
using LmpClient.Systems.SafetyBubble;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// This harmony patch is intended to avoid loading a vessel if it's in safety bubble
    /// </summary>
    [HarmonyPatch(typeof(Vessel))]
    [HarmonyPatch("Load")]
    public class Vessel_Load
    {
        [HarmonyPrefix]
        private static bool PrefixLoad(Vessel __instance)
        {
            // LunaCoop: in co-op you want to see your crewmate at the launch site (their rocket, a kerbal on EVA next
            // to yours), so the safety bubble does not hide vessels. KSP's launch-site-clear check still stops you
            // launching onto a vessel that is already there.
            if (LmpClient.Systems.Warp.SharedWarpController.Active)
                return true;

            if (FlightGlobals.ActiveVessel != null && FlightGlobals.ActiveVessel.loaded && FlightGlobals.ActiveVessel.id != __instance.id)
            {
                return !SafetyBubbleSystem.Singleton.IsInSafetyBubble(__instance);
            }

            return true;
        }
    }
}