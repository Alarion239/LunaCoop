using LmpClient.Systems.VesselPartSyncCallSys;
using System;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: part actions one player takes on a ship that both games show. LMP only shares part changes of
    /// ships the sending game flies itself, so a copilot resetting an experiment on the pilot's ship (or the pilot
    /// on a ship the copilot flies) stayed in that one game: the other could not run the experiment again.
    /// </summary>
    public static class CoopPartActions
    {
        public const string ResetMethod = "ResetExperiment";

        /// <summary>True while this game carries out a reset the other game asked for (not to be sent back).</summary>
        private static bool _applying;

        public static void OnExperimentReset(ModuleScienceExperiment module)
        {
            if (_applying || !CoopReplicaSystem.CoopActive) return;
            var part = module?.part;
            var vessel = part?.vessel;
            if (vessel == null || !vessel.loaded) return;
            try
            {
                VesselPartSyncCallSystem.Singleton.MessageSender.SendVesselPartSyncCallMsg(vessel, part, module.moduleName, ResetMethod);
                LunaLog.Log($"[Coop] Sent the reset of {part.partInfo?.title} on {vessel.vesselName}");
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[Coop] Could not send an experiment reset: {e}");
            }
        }

        /// <summary>
        /// Whether a part call for a vessel this game controls should still be carried out: in co-op the other
        /// player may act on the ship this game flies (only explicit actions like a reset are sent for it).
        /// </summary>
        public static bool AcceptForOwnVessel(string methodName) => CoopReplicaSystem.CoopActive && methodName == ResetMethod;

        /// <summary>Runs a received reset without sending it back.</summary>
        public static void Apply(Action invoke)
        {
            _applying = true;
            try { invoke(); }
            finally { _applying = false; }
        }
    }
}
