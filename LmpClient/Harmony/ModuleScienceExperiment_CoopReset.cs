using HarmonyLib;
using LmpClient.Systems.Coop;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: every way of resetting an experiment (a scientist cleaning the goo or the Science Jr. on EVA, the
    /// reset button, an action group) ends in this coroutine. Tell the other game to reset the same experiment,
    /// so both can run it again.
    /// </summary>
    [HarmonyPatch(typeof(ModuleScienceExperiment))]
    [HarmonyPatch("resetExperiment")]
    public class ModuleScienceExperiment_CoopReset
    {
        [HarmonyPrefix]
        private static void PrefixResetExperiment(ModuleScienceExperiment __instance)
        {
            CoopPartActions.OnExperimentReset(__instance);
        }
    }
}
