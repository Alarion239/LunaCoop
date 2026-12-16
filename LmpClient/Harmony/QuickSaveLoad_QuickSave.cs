using HarmonyLib;
using LmpClient.Systems.Coop;
// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: F5 saves the shared world on the server for everyone (Alt+F5 makes a named save).
    /// </summary>
    [HarmonyPatch(typeof(QuickSaveLoad))]
    [HarmonyPatch("quickSave")]
    public class QuickSaveLoad_QuickSave
    {
        [HarmonyPrefix]
        private static bool PrefixQuickSave(bool saveAs)
        {
            if (!CoopSaveSystem.Active) return true;
            if (saveAs) CoopSaveSystem.Singleton.NamedSave();
            else CoopSaveSystem.Singleton.Quicksave();
            return false;
        }
    }
}
