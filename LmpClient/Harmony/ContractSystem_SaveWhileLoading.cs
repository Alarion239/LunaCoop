using Contracts;
using HarmonyLib;
using System.Runtime.CompilerServices;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// <c>ContractSystem.OnLoad</c> only starts a coroutine; the contracts are read several frames later, and
    /// <c>ContractSystem.loaded</c> turns true at its end. <c>OnSave</c> writes whatever list it holds, so a save in
    /// between (a scene change, LMP's scenario upload every 30 s, a shared save) writes no contracts at all, and
    /// that empty list then replaces the real one in the game and on the server.
    ///
    /// Until it has loaded, a ContractSystem saves exactly the data it was given to load.
    /// </summary>
    [HarmonyPatch(typeof(ContractSystem))]
    public class ContractSystem_SaveWhileLoading
    {
        private static readonly ConditionalWeakTable<ContractSystem, ConfigNode> Given = new ConditionalWeakTable<ContractSystem, ConfigNode>();

        [HarmonyPrefix]
        [HarmonyPatch("OnLoad")]
        private static void PrefixOnLoad(ContractSystem __instance, ConfigNode gameNode)
        {
            Given.Remove(__instance);
            if (gameNode != null) Given.Add(__instance, gameNode.CreateCopy());
        }

        [HarmonyPrefix]
        [HarmonyPatch("OnSave")]
        private static bool PrefixOnSave(ContractSystem __instance, ConfigNode gameNode)
        {
            if (ContractSystem.loaded || gameNode == null || !Given.TryGetValue(__instance, out var given)) return true;

            foreach (ConfigNode.Value value in given.values)
                if (value.name != "name" && value.name != "scene") gameNode.AddValue(value.name, value.value);
            foreach (ConfigNode node in given.nodes)
                gameNode.AddNode(node.CreateCopy());
            var count = given.GetNode("CONTRACTS")?.CountNodes ?? 0;
            LunaLog.Log($"[LMP]: Contracts are still loading: saved the {count} contract(s) they were loaded from");
            return false;
        }
    }
}
