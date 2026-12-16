using HarmonyLib;
using LmpClient.Systems.Coop;
using System.Collections.Generic;
using System.Reflection;
// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop building together: parts another player is holding can't be picked up here.
    /// </summary>
    [HarmonyPatch(typeof(EditorLogic))]
    [HarmonyPatch("pickPart")]
    public class EditorLogic_PickPart
    {
        [HarmonyPostfix]
        private static void PostfixPickPart(ref Part __result)
        {
            if (__result == null || !CoopEditorSystem.Active) return;
            var holder = CoopEditorSystem.Singleton.HeldByOther(__result);
            if (holder == null) return;
            __result = null;
            LunaScreenMsg.PostScreenMessage($"{holder} is holding that", 2f, ScreenMessageStyle.UPPER_CENTER);
        }
    }

    /// <summary>
    /// LunaCoop building together: nothing attaches to parts another player is holding.
    /// </summary>
    [HarmonyPatch(typeof(EditorLogic))]
    [HarmonyPatch("checkAttach")]
    public class EditorLogic_CheckAttach
    {
        private static FieldInfo _possible;
        private static FieldInfo _parent;

        [HarmonyPostfix]
        private static void PostfixCheckAttach(object __result)
        {
            if (__result == null || !CoopEditorSystem.Active) return;
            if (_possible == null)
            {
                _possible = AccessTools.Field(__result.GetType(), "possible");
                _parent = AccessTools.Field(__result.GetType(), "potentialParent");
            }
            if (!(bool)_possible.GetValue(__result)) return;
            if (CoopEditorSystem.Singleton.HeldByOther(_parent.GetValue(__result) as Part) != null)
                _possible.SetValue(__result, false);
        }
    }

    /// <summary>
    /// LunaCoop building together: undo, redo and our own rebuilds load the craft again, and KSP gives the parts
    /// (and the part in hand) new ids. Give them their ids back, as the backup recorded them.
    /// </summary>
    [HarmonyPatch(typeof(EditorLogic))]
    [HarmonyPatch("RestoreState")]
    public class EditorLogic_RestoreState
    {
        [HarmonyPrefix]
        private static void PrefixRestoreState(out List<KeyValuePair<Part, uint>> __state)
        {
            __state = null;
            if (!CoopEditorSystem.Active) return;
            var held = CoopEditorParts.SelectedPart;
            if (held == null) return;
            __state = new List<KeyValuePair<Part, uint>>();
            foreach (var p in CoopEditorParts.Subtree(held))
                __state.Add(new KeyValuePair<Part, uint>(p, p.persistentId));
        }

        [HarmonyPostfix]
        private static void PostfixRestoreState(EditorLogic __instance, List<KeyValuePair<Part, uint>> __state)
        {
            if (!CoopEditorSystem.Active) return;
            var level = CoopEditorParts.UndoLevel;
            var backups = ShipConstruction.backups;
            if (__instance.ship != null && level >= 1 && level <= backups.Count)
                CoopEditorParts.KeepIds(__instance.ship.parts, CoopEditorParts.CraftIds(backups[level - 1]));
            if (__state != null)
                foreach (var kv in __state)
                    CoopEditorParts.KeepId(kv.Key, kv.Value);
        }
    }
}
