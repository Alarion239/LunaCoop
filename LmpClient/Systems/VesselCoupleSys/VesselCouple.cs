using HarmonyLib;
using LmpClient.Extensions;
using LmpClient.Systems.VesselRemoveSys;
using LmpCommon.Enums;
using LmpCommon.Message.Data.Vessel;
using System;
using System.Reflection;

namespace LmpClient.Systems.VesselCoupleSys
{
    /// <summary>
    /// Class that maps a message class to a system class. This way we avoid the message caching issues
    /// </summary>
    public class VesselCouple
    {
        private static readonly MethodInfo GrappleMethod = typeof(ModuleGrappleNode).GetMethod("Grapple", AccessTools.all);
        private static readonly FieldInfo KerbalSeatField = typeof(KerbalEVA).GetField("kerbalSeat", AccessTools.all);

        #region Fields and Properties

        public double GameTime;
        public Guid VesselId;
        public Guid CoupledVesselId;
        public uint PartFlightId;
        public uint CoupledPartFlightId;
        public CoupleTrigger Trigger;

        private static bool _activeVesselIsWeakVessel;
        private static bool _activeVesselIsDominantVessel;

        private static Vessel _dominantVessel;
        private static Vessel _weakVessel;

        #endregion

        public bool ProcessCouple() => ProcessCouple(VesselId, CoupledVesselId, PartFlightId, CoupledPartFlightId, Trigger);

        public static bool ProcessCouple(VesselCoupleMsgData msgData) =>
            ProcessCouple(msgData.VesselId, msgData.CoupledVesselId, msgData.PartFlightId, msgData.CoupledPartFlightId, (CoupleTrigger)msgData.Trigger);

        private static bool ProcessCouple(Guid vesselId, Guid coupledVesselId, uint partFlightId, uint coupledPartFlightId, CoupleTrigger trigger)
        {
            if (AlreadyCoupled(vesselId, coupledPartFlightId))
            {
                LunaLog.Log($"[LMP]: Vessel {coupledVesselId} is already coupled to {vesselId} here");
                if (FlightGlobals.FindVessel(coupledVesselId) != null)
                    VesselRemoveSystem.Singleton.KillVessel(coupledVesselId, false, "Its parts are already part of the vessel it docked to");
                return true;
            }

            _dominantVessel = null;
            _weakVessel = null;
            _activeVesselIsWeakVessel = FlightGlobals.ActiveVessel && FlightGlobals.ActiveVessel.id == coupledVesselId;
            _activeVesselIsDominantVessel = FlightGlobals.ActiveVessel && FlightGlobals.ActiveVessel.id == vesselId;

            var coupleResult = ProcessCoupleInternal(vesselId, coupledVesselId, partFlightId, coupledPartFlightId, trigger);
            if (coupleResult)
                AfterCouplingEvent();
            else
                VesselRemoveSystem.Singleton.KillVessel(coupledVesselId, false, "Killing coupled vessel during a undetected coupling");

            return coupleResult;
        }

        /// <summary>
        /// Both vessels are near in this game too, so its own docking ports may have joined them before the other
        /// game's message came. Then there is nothing left to dock.
        /// </summary>
        private static bool AlreadyCoupled(Guid vesselId, uint coupledPartFlightId)
        {
            var dominant = FlightGlobals.FindVessel(vesselId);
            return dominant != null && dominant.loaded && dominant.parts.Exists(p => p != null && p.flightID == coupledPartFlightId);
        }

        private static bool ProcessCoupleInternal(Guid vesselId, Guid coupledVesselId, uint partFlightId, uint coupledPartFlightId, CoupleTrigger trigger)
        {
            //Not VesselCommon.DoVesselChecks: that refuses updates of vessels whose controls or simulation are ours, and
            //docking is done by the game that simulates the two, also when one of them is ours (see HandleMessage).
            if (VesselRemoveSystem.Singleton.VesselWillBeKilled(vesselId))
                return false;

            //If the coupling is against our OWN vessel we must FORCE the loading
            var forceLoad = FlightGlobals.ActiveVessel && (FlightGlobals.ActiveVessel.id == vesselId || FlightGlobals.ActiveVessel.id == coupledVesselId);

            _dominantVessel = FlightGlobals.FindVessel(vesselId);
            if (_dominantVessel == null) return false;
            if (!_dominantVessel.loaded && forceLoad) _dominantVessel.Load();

            _weakVessel = FlightGlobals.FindVessel(coupledVesselId);
            if (_weakVessel == null) return false;
            if (!_weakVessel.loaded && forceLoad) _weakVessel.Load();

            var protoPart = _dominantVessel.protoVessel.GetProtoPart(partFlightId);
            var coupledProtoPart = _weakVessel.protoVessel.GetProtoPart(coupledPartFlightId);
            if (protoPart != null && coupledProtoPart != null)
            {
                if (protoPart.partRef && coupledProtoPart.partRef)
                {
                    VesselCoupleSystem.Singleton.IgnoreEvents = true;

                    //Remember! The weak vessel must couple with the DOMINANT vessel and not the other way around!

                    switch (trigger)
                    {
                        case CoupleTrigger.DockingNode:
                            var weakDockingNode = coupledProtoPart.partRef.FindModuleImplementing<ModuleDockingNode>();
                            if (weakDockingNode)
                            {
                                var dominantDockingNode = protoPart.partRef.FindModuleImplementing<ModuleDockingNode>();
                                if (dominantDockingNode)
                                {
                                    weakDockingNode.DockToVessel(dominantDockingNode);
                                }
                            }
                            break;
                        case CoupleTrigger.GrappleNode:
                            var grappleModule = coupledProtoPart.partRef.FindModuleImplementing<ModuleGrappleNode>();
                            if (grappleModule)
                            {
                                GrappleMethod.Invoke(grappleModule, new object[] { coupledProtoPart, protoPart });
                            }
                            break;
                        case CoupleTrigger.Kerbal:
                            var kerbalEva = coupledProtoPart.partRef.FindModuleImplementing<KerbalEVA>();
                            if (kerbalEva)
                            {
                                var seat = KerbalSeatField.GetValue(kerbalEva) as KerbalSeat;
                                if (seat)
                                {
                                    kerbalEva.fsm.RunEvent(kerbalEva.On_seatBoard);
                                }
                            }
                            break;
                        case CoupleTrigger.Other:
                            coupledProtoPart.partRef.Couple(protoPart.partRef);
                            break;
                    }
                    VesselCoupleSystem.Singleton.IgnoreEvents = false;

                    return true;
                }
            }

            return false;
        }

        private static void AfterCouplingEvent()
        {
            if (_activeVesselIsWeakVessel)
            {
                if (_dominantVessel)
                {
                    FlightGlobals.ForceSetActiveVessel(_dominantVessel);
                    FlightInputHandler.SetNeutralControls();
                }
            }

            if (_activeVesselIsDominantVessel)
            {
                _dominantVessel.MakeActive();
                FlightInputHandler.SetNeutralControls();
            }
        }
    }
}
