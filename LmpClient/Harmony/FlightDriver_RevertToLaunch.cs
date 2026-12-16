using HarmonyLib;
using LmpClient.Events;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// This harmony patch is intended to trigger an event when reverting to launch
    /// </summary>
    [HarmonyPatch(typeof(FlightDriver))]
    [HarmonyPatch("RevertToLaunch")]
    public class FlightDriver_RevertToLaunch
    {
        [HarmonyPrefix]
        private static bool PrefixRevertToLaunch()
        {
            // LunaCoop: reverting rolls the shared world back for everyone, so it goes through a vote and the server.
            if (Systems.Coop.CoopSaveSystem.Active)
            {
                Systems.Coop.CoopSaveSystem.Singleton.RevertToLaunch(Systems.Coop.CoopSaveSystem.RevertTarget());
                return false;
            }
            RevertEvent.onRevertingToLaunch.Fire();
            return true;
        }

        [HarmonyPostfix]
        private static void PostfixRevertToLaunch()
        {
            if (Systems.Coop.CoopSaveSystem.Active) return;
            RevertEvent.onRevertedToLaunch.Fire();
        }
    }
}
