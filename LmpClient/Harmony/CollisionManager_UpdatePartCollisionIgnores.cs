using HarmonyLib;
using LmpClient.Systems.Coop;

// ReSharper disable All

namespace LmpClient.Harmony
{
    /// <summary>
    /// LunaCoop: KSP rewrites the collision ignores of every pair of loaded vessels here, letting colliders of
    /// different vessels touch again. Co-op keeps a vessel flown in the other game from touching ours (one game
    /// simulates each contact), so its separation is put back right after KSP's rewrite, before the physics step.
    /// </summary>
    [HarmonyPatch(typeof(CollisionManager))]
    [HarmonyPatch("UpdatePartCollisionIgnores")]
    public class CollisionManager_UpdatePartCollisionIgnores
    {
        [HarmonyPostfix]
        private static void PostfixUpdatePartCollisionIgnores()
        {
            CoopReplicaContacts.AfterKspRewroteIgnores();
        }
    }
}
