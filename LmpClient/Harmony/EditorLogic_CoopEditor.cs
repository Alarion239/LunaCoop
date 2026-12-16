using HarmonyLib;
using LmpClient.Systems.Coop;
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
}
