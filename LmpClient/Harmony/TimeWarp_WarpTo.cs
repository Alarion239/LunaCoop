using HarmonyLib;
using LmpClient.Systems.Warp;
using LmpCommon.Enums;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: with a shared clock, "warp to" (next morning, a maneuver node, an apoapsis...) is driven through the
    /// server by SharedWarpController instead of KSP's local warp-to.
    /// </summary>
    [HarmonyPatch(typeof(TimeWarp))]
    [HarmonyPatch("WarpTo")]
    [HarmonyPatch(new[] { typeof(double), typeof(double), typeof(double) })]
    public class TimeWarp_WarpTo
    {
        [HarmonyPrefix]
        private static bool PrefixWarpTo(double UT)
        {
            if (MainSystem.NetworkState < ClientState.Connected || !SharedWarpController.Active) return true;
            WarpSystem.Singleton.Shared.StartWarpTo(UT);
            return false;
        }
    }

    /// <summary>LunaCoop: cancelling a warp-to (pressing the button again, the stop key...) stops the shared one.</summary>
    [HarmonyPatch(typeof(TimeWarp))]
    [HarmonyPatch("CancelAutoWarp")]
    public class TimeWarp_CancelAutoWarp
    {
        [HarmonyPrefix]
        private static bool PrefixCancelAutoWarp(ref bool __result)
        {
            if (MainSystem.NetworkState < ClientState.Connected || !SharedWarpController.Active) return true;
            if (!WarpSystem.Singleton.Shared.CancelWarpTo()) return true;
            __result = true;
            return false;
        }
    }
}
