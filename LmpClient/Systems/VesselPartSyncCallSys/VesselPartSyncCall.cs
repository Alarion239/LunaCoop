using HarmonyLib;
using LmpClient.Events;
using LmpClient.Extensions;
using LmpClient.VesselUtilities;
using System;

namespace LmpClient.Systems.VesselPartSyncCallSys
{
    /// <summary>
    /// Class that maps a message class to a system class. This way we avoid the message caching issues
    /// </summary>
    public class VesselPartSyncCall
    {
        #region Fields and Properties

        public double GameTime;
        public Guid VesselId;

        public uint PartFlightId;
        public string ModuleName;
        public string MethodName;

        #endregion

        public void ProcessPartMethodCallSync()
        {
            var vessel = FlightGlobals.FindVessel(VesselId);
            if (vessel == null || !vessel.loaded) return;

            if (!VesselCommon.DoVesselChecks(VesselId) && !Coop.CoopPartActions.AcceptForOwnVessel(MethodName))
                return;

            var part = vessel.protoVessel.GetProtoPart(PartFlightId);
            if (part != null)
            {
                var module = part.FindProtoPartModuleInProtoPart(ModuleName);
                if (module != null)
                {
                    if (module.moduleRef != null)
                    {
                        var method = module.moduleRef.GetType().GetMethod(MethodName, AccessTools.all, null, System.Type.EmptyTypes, null);
                        if (MethodName == Coop.CoopPartActions.ResetMethod)
                        {
                            Coop.CoopPartActions.Apply(() => method?.Invoke(module.moduleRef, null));
                            LunaLog.Log($"[Coop] Reset {part.partInfo?.title} on {vessel.vesselName} as the other player did");
                        }
                        else
                        {
                            method?.Invoke(module.moduleRef, null);
                        }
                        PartModuleEvent.onPartModuleMethodProcessed.Fire(module, MethodName);
                    }
                }
            }
        }
    }
}
