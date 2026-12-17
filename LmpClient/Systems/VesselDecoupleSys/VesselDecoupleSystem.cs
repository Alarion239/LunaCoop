using LmpClient.Base;
using LmpClient.Events;
using LmpClient.Systems.TimeSync;
using System;
using System.Collections.Concurrent;

namespace LmpClient.Systems.VesselDecoupleSys
{
    /// <summary>
    /// This class syncs the decouples between players
    /// </summary>
    public class VesselDecoupleSystem : MessageSystem<VesselDecoupleSystem, VesselDecoupleMessageSender, VesselDecoupleMessageHandler>
    {
        #region Fields & properties

        public ConcurrentDictionary<Guid, VesselDecoupleQueue> VesselDecouples { get; } = new ConcurrentDictionary<Guid, VesselDecoupleQueue>();
        private VesselDecoupleEvents VesselDecoupleEvents { get; } = new VesselDecoupleEvents();
        public bool IgnoreEvents { get; set; }
        public Guid ManuallyDecouplingVesselId { get; set; }

        /// <summary>
        /// Test harness only: replay other games' decouples this many seconds late, and let the separated piece's ship
        /// data load before that (as when the decouple message itself arrives late). 0 = normal.
        /// </summary>
        public static double TestLateSeconds { get; set; }

        #endregion

        #region Base overrides        

        protected override bool ProcessMessagesInUnityThread => false;

        public override string SystemName { get; } = nameof(VesselDecoupleSystem);

        protected override void OnEnabled()
        {
            base.OnEnabled();
            PartEvent.onPartDecoupling.Add(VesselDecoupleEvents.DecoupleStart);
            PartEvent.onPartDecoupled.Add(VesselDecoupleEvents.DecoupleComplete);

            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, ProcessVesselDecouples));
        }

        protected override void OnDisabled()
        {
            base.OnDisabled();
            PartEvent.onPartDecoupling.Remove(VesselDecoupleEvents.DecoupleStart);
            PartEvent.onPartDecoupled.Remove(VesselDecoupleEvents.DecoupleComplete);

            VesselDecouples.Clear();
        }

        #endregion

        #region Update routines

        private void ProcessVesselDecouples()
        {
            foreach (var keyVal in VesselDecouples)
            {
                while (keyVal.Value.TryPeek(out var update) && update.GameTime + TestLateSeconds <= TimeSyncSystem.UniversalTime)
                {
                    keyVal.Value.TryDequeue(out update);
                    update.ProcessDecouple();
                    keyVal.Value.Recycle(update);
                }
            }
        }

        #endregion

        #region Public methods

        /// <summary>
        /// True while another game's decouple of this vessel, or one that creates it, waits here to be replayed.
        /// </summary>
        public bool IsPending(Guid vesselId)
        {
            foreach (var keyVal in VesselDecouples)
            {
                if (keyVal.Key == vesselId && !keyVal.Value.IsEmpty) return true;
                if (TestLateSeconds <= 0 && keyVal.Value.Any(d => d.NewVesselId == vesselId)) return true;
            }
            return false;
        }

        /// <summary>
        /// Removes a vessel from the system
        /// </summary>
        public void RemoveVessel(Guid vesselId)
        {
            VesselDecouples.TryRemove(vesselId, out _);
        }

        #endregion
    }
}
