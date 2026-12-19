using LmpClient.Extensions;
using LmpClient.Systems.Lock;
using LmpClient.Systems.VesselPositionSys;
using LmpClient.VesselUtilities;
using System;
using System.Linq;

namespace LmpClient.Systems.VesselUndockSys
{
    /// <summary>
    /// Class that maps a message class to a system class. This way we avoid the message caching issues
    /// </summary>
    public class VesselUndock
    {
        #region Fields and Properties

        public double GameTime;
        public Guid VesselId;

        public uint PartFlightId;
        public Guid NewVesselId;

        public DockedVesselInfo DockedInfo;

        #endregion

        public void ProcessUndock()
        {
            if (!VesselCommon.DoVesselChecks(VesselId))
                return;

            var vessel = FlightGlobals.FindVessel(VesselId);
            if (vessel == null) return;

            var protoPart = vessel.protoVessel.GetProtoPart(PartFlightId);
            if (protoPart != null)
            {
                if (protoPart.partRef)
                {
                    var dockingNode = protoPart.partRef.FindModulesImplementing<ModuleDockingNode>().FirstOrDefault();
                    if (dockingNode != null)
                    {
                        if (!DockingPortUtil.EnsureRecoverableForUndock(dockingNode,
                                "VesselUndock.ProcessUndock", out var failureReason))
                        {
                            LunaLog.LogWarning($"[LMP]: Skipping remote undock. {failureReason}. " +
                                $"Part: {protoPart.partRef.partName}, Vessel: {VesselId}, PartFlightId: {PartFlightId}");
                            return;
                        }
                    }

                    VesselUndockSystem.Singleton.ManuallyUndockingVesselId = protoPart.partRef.vessel.id;
                    VesselUndockSystem.Singleton.IgnoreEvents = true;

                    Coop.CoopReplicaSystem.Singleton.PlaceNow(protoPart.partRef.vessel);
                    //Which ports these are must be read before the parts come apart
                    var port = protoPart.partRef.FindModulesImplementing<ModuleDockingNode>()
                        .FirstOrDefault(n => n.otherNode != null && n.otherNode.part == protoPart.partRef.parent);
                    var otherPort = port != null ? port.otherNode : null;

                    protoPart.partRef.Undock(DockedInfo);
                    ReleasePorts(port, otherPort);

                    if (VesselLoader.AdoptSplitPiece(protoPart.partRef.vessel, NewVesselId, "Remote undock"))
                    {
                        LockSystem.Singleton.FireVesselLocksEvents(NewVesselId);

                        //Forcefully set the vessel as immortal
                        protoPart.partRef.vessel.SetImmortal(true);

                        VesselPositionSystem.Singleton.ForceUpdateVesselPosition(NewVesselId);
                    }

                    VesselUndockSystem.Singleton.IgnoreEvents = false;
                    VesselUndockSystem.Singleton.ManuallyUndockingVesselId = Guid.Empty;
                }
            }
        }

        /// <summary>
        /// The second half of KSP's ModuleDockingNode.Undock: Part.Undock only separates the parts, the ports are let
        /// go afterwards. Without it they stayed "docked" to each other here and could never dock again in this game.
        /// </summary>
        private static void ReleasePorts(ModuleDockingNode port, ModuleDockingNode otherPort)
        {
            if (port == null || otherPort == null) return;
            if (port.fsm != null && port.fsm.Started) port.fsm.RunEvent(port.on_undock);
            if (otherPort.fsm != null && otherPort.fsm.Started) otherPort.OnOtherNodeUndock();
        }
    }
}
