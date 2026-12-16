using HarmonyLib;
using LmpClient.Events;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// This harmony patch is intended to trigger an event when reverting to prelaunch (reverting to editor)
    /// </summary>
    [HarmonyPatch(typeof(FlightDriver))]
    [HarmonyPatch("RevertToPrelaunch")]
    public class FlightDriver_RevertToPrelaunch
    {
        [HarmonyPrefix]
        private static bool PrefixRevertToPrelaunch(EditorFacility facility)
        {
            // LunaCoop: the shared world can only go back to a launch as a whole. Revert to Launch, then recover.
            if (Systems.Coop.CoopSaveSystem.Active)
            {
                LunaScreenMsg.PostScreenMessage("In co-op, use Revert to Launch, then recover the ship to get back to the editor.", 6f, ScreenMessageStyle.UPPER_CENTER);
                return false;
            }
            RevertEvent.onReturningToEditor.Fire(facility);
            return true;
        }

        [HarmonyPostfix]
        private static void PostfixRevertToPrelaunch(EditorFacility facility)
        {
            if (Systems.Coop.CoopSaveSystem.Active) return;
            RevertEvent.onReturnedToEditor.Fire(facility);
        }
    }
}
