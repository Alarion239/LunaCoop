using HarmonyLib;
using LmpClient.Systems.Warp;
using LmpCommon.Enums;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: the warp keys (and KSP's own warp-to) call TimeWarp's private setRate directly, not the public
    /// SetRate, so with a shared clock they have to be turned into requests here too. Otherwise the key press is
    /// applied locally and undone a frame later, and nothing reaches the server.
    /// </summary>
    [HarmonyPatch(typeof(TimeWarp))]
    [HarmonyPatch("setRate")]
    [HarmonyPatch(new[] { typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
    public class TimeWarp_setRateInternal
    {
        [HarmonyPrefix]
        private static bool PrefixSetRate(int rateIdx, ref bool __result)
        {
            if (MainSystem.NetworkState < ClientState.Connected || !SharedWarpController.Active) return true;
            if (WarpSystem.Singleton.Shared.InterceptSetRate(rateIdx)) return true;
            __result = false;
            return false;
        }
    }
}
