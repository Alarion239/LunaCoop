using HarmonyLib;
using LmpClient.Systems.Coop;
using LmpClient.Systems.Warp;
using LmpCommon.Enums;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: other players' vessels at the launch site are visible and solid, so refuse to spawn a new launch
    /// into one of them and say why.
    /// </summary>
    [HarmonyPatch(typeof(FlightDriver))]
    [HarmonyPatch("StartWithNewLaunch")]
    public class FlightDriver_StartWithNewLaunch
    {
        /// <summary>Why the last launch was refused (null if it went ahead); read by the dev harness.</summary>
        public static string LastRefusal;

        [HarmonyPrefix]
        private static bool PrefixStartWithNewLaunch(string launchSiteName)
        {
            LastRefusal = null;
            if (MainSystem.NetworkState < ClientState.Running || !SharedWarpController.Active) return true;

            var blocker = CoopLaunchSite.OtherPlayersVesselAt(launchSiteName);
            if (blocker == null) return true;

            LastRefusal = $"{blocker} is on the launch site. Wait until it has left, or launch from another site.";
            LunaLog.Log($"[Coop] Launch refused: {LastRefusal}");
            ScreenMessages.PostScreenMessage($"Can't launch: {LastRefusal}", 8f, ScreenMessageStyle.UPPER_CENTER);
            return false;
        }
    }
}
