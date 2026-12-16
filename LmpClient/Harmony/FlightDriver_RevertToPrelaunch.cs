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
            // LunaCoop: the whole shared world goes back to the launch, without the ship, once everyone agrees.
            if (Systems.Coop.CoopSaveSystem.Active)
            {
                var id = Systems.Coop.CoopSaveSystem.RevertTarget();
                if (Systems.Coop.CoopSaveSystem.LaunchSaveFor(id) != null)
                    Systems.Coop.CoopSaveSystem.Singleton.RevertToEditor(id, facility);
                else
                    LunaScreenMsg.PostScreenMessage("This ship has no shared launch save, so it can't be reverted.", 6f, ScreenMessageStyle.UPPER_CENTER);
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
