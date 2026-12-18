using LmpClient.Base;
using LmpClient.Localization;
using LmpClient.Network;
using LmpClient.Systems.CoopDev;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Warp;
using LmpClient.Utilities;
using LmpClient.VesselUtilities;
using LmpCommon.Coop;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections.Concurrent;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: hand the controls of a shared vessel between players.
    /// "Take control" asks the pilot, whose game answers at once with its exact current state; the copilot then takes
    /// the control lock and continues the flight from that state (projected to the present), keeping the throttle.
    /// "Release control" offers the controls to whoever is watching the vessel. If the pilot's game doesn't answer
    /// within <see cref="RequestTimeout"/> seconds the copilot takes the controls anyway.
    /// </summary>
    public class CoopControlSystem : System<CoopControlSystem>
    {
        public override string SystemName { get; } = nameof(CoopControlSystem);

        public const float RequestTimeout = 1.5f;

        private class ControlMsg
        {
            public Guid VesselId;
            public double GameTime;
            public CoopControlKind Kind;
            public string From, To;
            public bool HasSnapshot;
            public int BodyIndex;
            public Snapshot Snapshot;
            public float Throttle;
        }

        private class PendingTake
        {
            public Guid VesselId;
            public float Since;
            public bool LockRequested;
            public ControlMsg Handover;
        }

        private readonly ConcurrentQueue<ControlMsg> _incoming = new ConcurrentQueue<ControlMsg>();
        private PendingTake _pending;

        /// <summary>After a take-over while coasting: physics steps since, for matching the previous pilot's orbit.</summary>
        private Guid _settleVesselId = Guid.Empty;
        private int _settleSteps;

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        public CoopControlSystem()
        {
            CoopDevCommands.Handlers += DevCommand;
        }

        protected override void OnEnabled()
        {
            base.OnEnabled();
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, ProcessIncoming));
            TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, FixedHandover);
        }

        protected override void OnDisabled()
        {
            base.OnDisabled();
            TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, FixedHandover);
            _pending = null;
            while (_incoming.TryDequeue(out _)) { }
        }

        #region Public API (used by the co-op window)

        /// <summary>Who flies the vessel right now (control lock owner), or empty.</summary>
        public static string PilotOf(Vessel v) => v == null ? string.Empty : LockSystem.LockQuery.GetControlLockOwner(v.id) ?? string.Empty;

        public static bool IAmPilot(Vessel v) => v != null && PilotOf(v) == Me;

        public bool TakePending => _pending != null;

        /// <summary>Ask for the controls of our active vessel (we must be watching it).</summary>
        public void TakeControl()
        {
            var v = FlightGlobals.ActiveVessel;
            if (v == null || !CoopReplicaSystem.CoopActive) return;
            var pilot = PilotOf(v);
            if (pilot == Me) return;

            _pending = new PendingTake { VesselId = v.id, Since = Time.realtimeSinceStartup };
            // Nobody flies it: ask the game that simulates it, which hands it over the same way a pilot does (and may
            // keep simulating it, if its own vessel touches it: CoopHold).
            var asked = string.IsNullOrEmpty(pilot) ? LockSystem.LockQuery.GetUpdateLockOwner(v.id) : pilot;
            if (string.IsNullOrEmpty(asked) || asked == Me)
            {
                RequestLock(_pending);
                return;
            }
            Send(new ControlMsg { VesselId = v.id, Kind = CoopControlKind.Request, From = Me, To = asked });
            LunaScreenMsg.PostScreenMessage($"Asking {asked} for the controls...", 2f, ScreenMessageStyle.UPPER_CENTER);
        }

        /// <summary>
        /// LMP gave us the controls of a vessel on its own (its pilot left it, e.g. for an EVA) and another game
        /// simulates it: ask that game for it as a take-over does, rather than taking the simulation outright. It
        /// answers with a hand-over and may keep simulating it (CoopHold). False when there is no one to ask.
        /// </summary>
        public bool AskForSimulation(Guid vesselId)
        {
            if (!Enabled || !CoopReplicaSystem.CoopActive) return false;
            var owner = LockSystem.LockQuery.GetUpdateLockOwner(vesselId);
            if (string.IsNullOrEmpty(owner) || owner == Me) return false;
            if (_pending != null && _pending.VesselId == vesselId) return true;
            _pending = new PendingTake { VesselId = vesselId, Since = Time.realtimeSinceStartup };
            Send(new ControlMsg { VesselId = vesselId, Kind = CoopControlKind.Request, From = Me, To = owner });
            LunaLog.Log($"[Coop] Have the controls of {FlightGlobals.FindVessel(vesselId)?.vesselName ?? vesselId.ToString()}; asking {owner}'s game, which simulates it, to hand it over");
            return true;
        }

        /// <summary>Offer the controls of our active vessel to whoever is watching it.</summary>
        public void ReleaseControl()
        {
            var v = FlightGlobals.ActiveVessel;
            if (v == null || !CoopReplicaSystem.CoopActive || !IAmPilot(v)) return;
            SendHandover(v, string.Empty);
            LunaScreenMsg.PostScreenMessage("Controls offered to your copilot", 2f, ScreenMessageStyle.UPPER_CENTER);
        }

        #endregion

        #region Network

        public void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (!(msg.Data is VesselCoopControlMsgData d)) return;
                var c = new ControlMsg
                {
                    VesselId = d.VesselId,
                    GameTime = d.GameTime,
                    Kind = (CoopControlKind)d.Kind,
                    From = d.FromPlayer,
                    To = d.ToPlayer,
                    HasSnapshot = d.HasSnapshot,
                    BodyIndex = d.BodyIndex,
                    Throttle = d.MainThrottle
                };
                if (d.HasSnapshot)
                {
                    c.Snapshot = new Snapshot
                    {
                        Ut = d.GameTime,
                        Pos = new Vec3d(d.Pos[0], d.Pos[1], d.Pos[2]),
                        Vel = new Vec3d(d.Vel[0], d.Vel[1], d.Vel[2]),
                        Rot = new Quatd(d.Rot[0], d.Rot[1], d.Rot[2], d.Rot[3]),
                        AngVel = new Vec3d(d.AngVel[0], d.AngVel[1], d.AngVel[2])
                    };
                }
                _incoming.Enqueue(c);
            }
            finally
            {
                msg.Recycle();
            }
        }

        private void Send(ControlMsg c)
        {
            var d = MessageFactory.CreateNewMessageData<VesselCoopControlMsgData>();
            d.VesselId = c.VesselId;
            d.GameTime = c.HasSnapshot ? c.Snapshot.Ut : Planetarium.GetUniversalTime();
            d.Kind = (int)c.Kind;
            d.FromPlayer = c.From ?? string.Empty;
            d.ToPlayer = c.To ?? string.Empty;
            d.HasSnapshot = c.HasSnapshot;
            if (c.HasSnapshot)
            {
                d.BodyIndex = c.BodyIndex;
                d.Pos[0] = c.Snapshot.Pos.X; d.Pos[1] = c.Snapshot.Pos.Y; d.Pos[2] = c.Snapshot.Pos.Z;
                d.Vel[0] = c.Snapshot.Vel.X; d.Vel[1] = c.Snapshot.Vel.Y; d.Vel[2] = c.Snapshot.Vel.Z;
                d.Rot[0] = (float)c.Snapshot.Rot.X; d.Rot[1] = (float)c.Snapshot.Rot.Y; d.Rot[2] = (float)c.Snapshot.Rot.Z; d.Rot[3] = (float)c.Snapshot.Rot.W;
                d.AngVel[0] = (float)c.Snapshot.AngVel.X; d.AngVel[1] = (float)c.Snapshot.AngVel.Y; d.AngVel[2] = (float)c.Snapshot.AngVel.Z;
                d.MainThrottle = c.Throttle;
            }
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(d));
        }

        private void SendHandover(Vessel v, string to, bool keepSimulating = false)
        {
            var now = Planetarium.GetUniversalTime();
            Send(new ControlMsg
            {
                VesselId = v.id,
                Kind = keepSimulating ? CoopControlKind.ReleaseKeepingSimulation : CoopControlKind.Release,
                From = Me,
                To = to,
                HasSnapshot = v.loaded && !v.packed,
                BodyIndex = v.mainBody.flightGlobalsIndex,
                Snapshot = v.loaded && !v.packed ? CoopFrames.Capture(v, now) : default(Snapshot),
                Throttle = v.ctrlState.mainThrottle
            });
        }

        /// <summary>
        /// This game held the other player's vessel while its own vessel touched it (<see cref="CoopHold"/>) and has
        /// let go: ask the pilot's game to simulate it again. Until it does, this game carries on simulating it.
        /// </summary>
        public void SendReturn(Vessel v, string pilot) =>
            Send(new ControlMsg { VesselId = v.id, Kind = CoopControlKind.Return, From = Me, To = pilot });

        #endregion

        #region Unity thread

        private void ProcessIncoming()
        {
            while (_incoming.TryDequeue(out var c))
            {
                var v = FlightGlobals.FindVessel(c.VesselId);
                switch (c.Kind)
                {
                    case CoopControlKind.Request:
                        // Someone asks for the controls of a vessel we fly, or that nobody flies and we simulate: hand
                        // them over right away.
                        if (c.To == Me && v != null && (IAmPilot(v) || (LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, Me) &&
                            (string.IsNullOrEmpty(PilotOf(v)) || PilotOf(v) == c.From))))
                        {
                            SendHandover(v, c.From, CoopHold.KeepsWhenHandingOver(v));
                            LunaScreenMsg.PostScreenMessage($"{c.From} took the controls", 3f, ScreenMessageStyle.UPPER_CENTER);
                            LunaLog.Log($"[Coop] Handing {v.vesselName} to {c.From}");
                        }
                        break;
                    case CoopControlKind.Release:
                    case CoopControlKind.ReleaseKeepingSimulation:
                        // Controls offered to us (or to anyone watching): take them if we watch that vessel.
                        if (c.From == Me) break;
                        var forUs = c.To == Me || (string.IsNullOrEmpty(c.To) && v != null && v == FlightGlobals.ActiveVessel && VesselCommon.IsSpectating);
                        if (!forUs || v == null || v != FlightGlobals.ActiveVessel) break;
                        if (_pending == null || _pending.VesselId != c.VesselId)
                            _pending = new PendingTake { VesselId = c.VesselId, Since = Time.realtimeSinceStartup };
                        _pending.Handover = c;
                        RequestLock(_pending);
                        break;
                    case CoopControlKind.Return:
                        // The other game simulated the vessel we fly while their vessel touched it, and has let go.
                        // Taking its simulation back is what LMP does when a pilot takes a vessel: it continues from
                        // where this game was drawing it (CoopReplicaSystem), and the other game draws it from ours.
                        if (c.To != Me || v == null || !IAmPilot(v) || LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, Me)) break;
                        VesselCommon.RemoveVesselFromSystems(v.id);
                        LockSystem.Singleton.AcquireUpdateLock(v.id, true, true);
                        LunaLog.Log($"[Coop] {c.From} let go of {v.vesselName}: simulating it here again");
                        break;
                }
            }

            if (_pending != null)
            {
                var v = FlightGlobals.FindVessel(_pending.VesselId);
                if (v == null || v != FlightGlobals.ActiveVessel)
                {
                    _pending = null;
                }
                else if (!_pending.LockRequested && Time.realtimeSinceStartup - _pending.Since > RequestTimeout)
                {
                    LunaLog.Log("[Coop] Pilot did not answer; taking the controls anyway");
                    RequestLock(_pending);
                }
                else if (_pending.LockRequested && Time.realtimeSinceStartup - _pending.Since > 10)
                {
                    LunaScreenMsg.PostScreenMessage("Could not take the controls", 3f, ScreenMessageStyle.UPPER_CENTER);
                    _pending = null;
                }
            }
        }

        private static void RequestLock(PendingTake p)
        {
            if (p.LockRequested) return;
            p.LockRequested = true;
            if (p.Handover != null && p.Handover.Kind == CoopControlKind.ReleaseKeepingSimulation)
            {
                // The game that simulates it keeps doing so while its vessel touches it: the controls only. This game
                // goes on drawing it, and its controls reach it over the cockpit stream (CoopHold).
                CoopHold.ControlsCameWithoutSimulation(p.VesselId);
                LockSystem.Singleton.AcquireControlLock(p.VesselId, true, true);
                VesselCommon.RemoveVesselFromSystems(p.VesselId);
                return;
            }
            // Both at once: flying a vessel means simulating it (LMP takes the update lock too, but only once the
            // server has confirmed the control lock, and holds it a round trip later still). Until then this game
            // had the controls of a vessel the other game simulated, which is a different state (CoopHold: the
            // other game holds it while its vessel touches it) and was shown as one.
            LockSystem.Singleton.AcquireControlLock(p.VesselId, true, true);
            LockSystem.Singleton.AcquireUpdateLock(p.VesselId, true, true);
            // And at once, as LMP does when the server confirms the controls: what its sync had queued for the vessel
            // from the previous pilot (positions, flight states, part changes) is not to be replayed on it any more.
            // This game simulates it from the next physics step; left until the confirmation, LMP put the vessel back
            // on the previous pilot's last reported position in the meantime.
            VesselCommon.RemoveVesselFromSystems(p.VesselId);
        }

        /// <summary>Once the controls are ours, continue the flight from the pilot's handover state.</summary>
        private void FixedHandover()
        {
            FixedSettleOrbit();
            var p = _pending;
            if (p == null || !p.LockRequested) return;
            var v = FlightGlobals.FindVessel(p.VesselId);
            if (v == null) return;
            if (!LockSystem.LockQuery.ControlLockBelongsToPlayer(v.id, Me)) return;
            var h = p.Handover;
            if (CoopHold.SimulationKeptElsewhere(v.id))
            {
                // The controls without the simulation: nothing to place, the other game carries on with the ship.
                FlightInputHandler.state.mainThrottle = h?.Throttle ?? 0f;
                var keeper = LockSystem.LockQuery.GetUpdateLockOwner(v.id);
                LunaScreenMsg.PostScreenMessage($"You have the controls. {keeper}'s game simulates {v.vesselName} while they touch it", 4f, ScreenMessageStyle.UPPER_CENTER);
                LunaLog.Log($"[Coop] Took the controls of {v.vesselName}; {keeper}'s game keeps simulating it while their vessel touches it");
                _pending = null;
                return;
            }
            if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, Me)) return;

            var replica = CoopReplicaSystem.Singleton.GetReplica(v.id);
            // If this game was drawing the vessel from the pilot's stream until a moment ago, its physics state is
            // already the pilot's (to within centimetres) and moving: just carry on from it, so the controls change
            // hands with no step at all. The handover snapshot is only for when we were not watching closely.
            var continuing = replica != null && Time.realtimeSinceStartup - replica.LastPhysicsDriveRealtime < 0.3f;
            if (!continuing && h != null && h.HasSnapshot && v.loaded && !v.packed && h.BodyIndex >= 0 && h.BodyIndex < FlightGlobals.Bodies.Count)
            {
                var now = Planetarium.GetUniversalTime();
                var body = FlightGlobals.Bodies[h.BodyIndex];
                var pose = SnapshotBuffer.Extrapolate(h.Snapshot, Math.Max(0, Math.Min(1.0, now - h.Snapshot.Ut)));
                pose.Pos = GroundMatch.Raise(pose.Pos, replica?.GroundOffset ?? 0);
                CoopFrames.Apply(v, body, CoopFrames.BeforePhysicsStep(body, pose, TimeWarp.fixedDeltaTime), true);
            }

            // Continuing from the stream: CoopReplicaSystem places the vessel where the replay had it in the physics step
            // in which it stops drawing it, however the controls arrived (this button, or LMP's locks at an EVA).

            var throttle = h?.Throttle ?? CoopReplicaSystem.Singleton.GetReplica(v.id)?.Cockpit?.MainThrottle ?? 0f;
            FlightInputHandler.state.mainThrottle = throttle;
            v.ctrlState.mainThrottle = throttle;
            LunaScreenMsg.PostScreenMessage("You have the controls", 3f, ScreenMessageStyle.UPPER_CENTER);
            LunaLog.Log($"[Coop] Took the controls of {v.vesselName} ({(continuing ? "continuing from the stream" : h != null && h.HasSnapshot ? "from the handover snapshot" : "as is")})");
            _pending = null;
            if (throttle < 0.001f)
            {
                _settleVesselId = v.id;
                _settleSteps = 0;
            }
        }

        #endregion

        /// <summary>
        /// A few physics steps after taking the controls while coasting, put the vessel exactly on the previous
        /// pilot's orbit (twice, the second pass catching what the first left). Near an encounter a 0.01 m/s
        /// difference moves the periapsis there by kilometres; this keeps a round trip of the controls from
        /// changing the orbit at all.
        /// </summary>
        private void FixedSettleOrbit()
        {
            if (_settleVesselId == Guid.Empty) return;
            var v = FlightGlobals.ActiveVessel;
            if (v == null || v.id != _settleVesselId || !v.loaded || v.packed || v.isEVA ||
                !LockSystem.LockQuery.ControlLockBelongsToPlayer(v.id, Me) ||
                !LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, Me) ||
                v.ctrlState.mainThrottle > 0.001f ||
                Math.Abs(v.ctrlState.X) + Math.Abs(v.ctrlState.Y) + Math.Abs(v.ctrlState.Z) > 0.001f)
            {
                _settleVesselId = Guid.Empty;
                return;
            }

            _settleSteps++;
            if (_settleSteps != 3 && _settleSteps != 6) return;
            if (CoopOrbitSync.MatchOrbit(v, out var posError, out var velError, out var phase))
                LunaLog.Log($"[Coop] Matched the previous pilot's orbit after the take-over (pass {_settleSteps / 3}: {posError:F2} m, {velError:F4} m/s, {phase * 1000:F0} ms along the track left as is)");
            else
                LunaLog.Log($"[Coop] Did not match the previous pilot's orbit after the take-over (pass {_settleSteps / 3}: {posError:F2} m, {velError:F4} m/s, {phase * 1000:F0} ms along the track)");
            if (_settleSteps >= 6) _settleVesselId = Guid.Empty;
        }

        private bool DevCommand(string verb, string arg, out string result)
        {
            result = null;
            switch (verb)
            {
                case "takecontrol":
                    TakeControl();
                    result = "take requested";
                    return true;
                case "releasecontrol":
                    ReleaseControl();
                    result = "release sent";
                    return true;
            }
            return false;
        }
    }
}
