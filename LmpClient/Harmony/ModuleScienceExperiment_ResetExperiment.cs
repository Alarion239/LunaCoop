using HarmonyLib;
using LmpClient.Events;
using System.Collections;
// ReSharper disable All

namespace LmpClient.ModuleStore.Harmony
{
    /// <summary>
    /// resetExperiment is a coroutine: calling it only creates the iterator, and the experiment is reset at its end,
    /// after the closing animation. The event therefore fires when the coroutine finishes, so whoever sends the
    /// vessel on this event sends the experiment as reset, not as it was.
    /// </summary>
    [HarmonyPatch(typeof(ModuleScienceExperiment))]
    [HarmonyPatch("resetExperiment")]
    public class ModuleScienceExperiment_ResetExperiment
    {
        [HarmonyPostfix]
        private static void PostfixResetExperiment(ModuleScienceExperiment __instance, ref IEnumerator __result)
        {
            __result = FireWhenDone(__instance, __result);
        }

        private static IEnumerator FireWhenDone(ModuleScienceExperiment experiment, IEnumerator reset)
        {
            while (reset.MoveNext())
                yield return reset.Current;
            if (experiment != null && experiment.vessel != null)
                ExperimentEvent.onExperimentReset.Fire(experiment.vessel);
        }
    }
}
