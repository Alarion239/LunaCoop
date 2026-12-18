using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.VesselImmortalSys;
using LmpClient.Systems.Warp;
using LmpClient.VesselUtilities;
using LmpCommon.Coop;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: one game simulates each vessel (the holder of its update lock) and streams its motion and cockpit.
    /// Every other game shows that vessel as a smooth replica: snapshots are interpolated a little in the past
    /// (to absorb network jitter) and then projected forward to the present, so ships flying together line up.
    /// Only active with shared time (WarpMode=Shared); otherwise LMP's normal position sync is used.
    /// </summary>
    public class CoopReplicaSystem : System<CoopReplicaSystem>
    {
        public override string SystemName { get; } = nameof(CoopReplicaSystem);

        /// <summary>Real seconds between motion samples of one vessel (25 Hz).</summary>
        public const float MotionInterval = 0.04f;
        /// <summary>Real seconds between cockpit keep-alives when nothing changes.</summary>
        public const float CockpitKeepAlive = 0.25f;
        /// <summary>Real seconds between cockpit samples when something changes.</summary>
        public const float CockpitMinInterval = 0.05f;
        /// <summary>Replica playback stops (falls back to LMP) when no motion arrived for this many real seconds.</summary>
        public const float StaleAfter = 1.5f;

        private struct IncomingMotion
        {
            public Guid VesselId;
            public int BodyIndex;
            public Snapshot Snapshot;
            public double Ground;
        }

        public class Replica
        {
            public Guid VesselId;
            public int BodyIndex = -1;
            public readonly SnapshotBuffer Buffer = new SnapshotBuffer();
            public readonly DelayEstimator Delay = new DelayEstimator { SendInterval = MotionInterval };
            public float LastReceiveRealtime;
            public CoopCockpit Cockpit;
            public bool Driving;
            /// <summary>
            /// Correction still being blended out after replay started (where the vessel was minus where the stream
            /// put it), so switching to replay never shows a jump.
            /// </summary>
            public Vec3d BlendPos;
            /// <summary>The pose shown last (after smoothing), for easing toward each new prediction.</summary>
            public Snapshot Shown;
            /// <summary>Body-fixed position last placed (diagnostics: how far something else moved it since).</summary>
            public Vec3d LastAppliedPos;
            public bool LoggedPackedCoM;
            public bool HasShown;
            public Quatd BlendRot = Quatd.Identity;
            public float BlendStartRealtime = -1f;
            /// <summary>The samples are this game's own (it was flying the vessel), not yet the other player's.</summary>
            public bool OwnHistory;
            /// <summary>
            /// Stopped being drawn because this game now flies it: at the next physics step it is placed once more where
            /// the replay had it, and physics carries on from there.
            /// </summary>
            public Vessel ContinueVessel;
            /// <summary>When this game last streamed the vessel as its pilot.</summary>
            public float OwnSentRealtime = -1f;
            /// <summary>Realtime of the last physics frame this game placed the vessel from the stream.</summary>
            public float LastPhysicsDriveRealtime = -1f;
            public SampleKind LastKind;
            /// <summary>Diagnostics: samples that arrived after a newer one (reordered by the network).</summary>
            public int LateInserts;
            public int LastInsertFrame = -1;
            /// <summary>
            /// What besides gravity is accelerating the pilot's ship (engines, RCS, drag, the ground), measured from
            /// the velocities it reports; zero while it coasts.
            /// </summary>
            public Vec3d Extra;
            /// <summary>
            /// How much higher this game's ground is than the pilot's under the vessel (metres; see
            /// <see cref="GroundMatch"/>). The vessel is drawn that much higher, so it stands on this game's ground.
            /// Zero for this game's own samples.
            /// </summary>
            public double GroundOffset;
            /// <summary>This game handed the vessel over and simulates it until the new pilot's stream starts (see SettleHandover).</summary>
            public bool HandingOver;
            public FlightInputCallback FlyByWire;
            public Vessel FlyByWireVessel;
        }

        private readonly ConcurrentQueue<IncomingMotion> _incomingMotion = new ConcurrentQueue<IncomingMotion>();
        private readonly ConcurrentQueue<CoopCockpit> _incomingCockpit = new ConcurrentQueue<CoopCockpit>();
        public readonly Dictionary<Guid, Replica> Replicas = new Dictionary<Guid, Replica>();

        private readonly Dictionary<Guid, float> _lastMotionSent = new Dictionary<Guid, float>();
        private readonly Dictionary<Guid, double> _lastMotionUt = new Dictionary<Guid, double>();
        private readonly Dictionary<Guid, float> _lastCockpitSent = new Dictionary<Guid, float>();
        private readonly Dictionary<Guid, CoopCockpit> _lastCockpit = new Dictionary<Guid, CoopCockpit>();
        private readonly List<Guid> _toRemove = new List<Guid>();

        public static bool CoopActive => SharedWarpController.Active && MainSystem.NetworkState >= LmpCommon.Enums.ClientState.Running;

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        #region Lifecycle

        protected override void OnEnabled()
        {
            base.OnEnabled();
            TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, FixedDrive);
            TimingManager.LateUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, LateDrive);
            TimingManager.LateUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, SendStreams);
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, Drain));
            SetupRoutine(new RoutineDefinition(1000, RoutineExecution.Update, PublishDebug));
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, CoopManeuverSync.ManeuverTick));
        }

        protected override void OnDisabled()
        {
            base.OnDisabled();
            TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, FixedDrive);
            TimingManager.LateUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, LateDrive);
            TimingManager.LateUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, SendStreams);
            foreach (var r in Replicas.Values) StopDriving(r);
            CoopReplicaContacts.ReleaseAll();
            Replicas.Clear();
            _lastMotionSent.Clear();
            _lastMotionUt.Clear();
            _lastCockpitSent.Clear();
            _lastCockpit.Clear();
            while (_incomingMotion.TryDequeue(out _)) { }
            while (_incomingCockpit.TryDequeue(out _)) { }
            CoopManeuverSync.Reset();
            CoopOrbitSync.Reset();
            CoopShape.Reset();
        }

        #endregion

        #region Public queries

        /// <summary>True when this game is drawing the vessel from the co-op stream (LMP must not move it).</summary>
        public bool IsDriving(Guid vesselId)
        {
            if (!Enabled || !Replicas.TryGetValue(vesselId, out var r)) return false;
            // Re-check right away (not just once per frame) so that the moment the controls pass to another player,
            // LMP's own position sync never gets a frame to move the vessel.
            if (!r.Driving && MainSystem.IsUnityThread) UpdateDrivingState(r);
            return r.Driving;
        }

        /// <summary>
        /// This game handed the vessel to the other player and still simulates it while their stream starts (see
        /// <see cref="ShouldDrive"/>). Until then it is still this game's vessel in physics: LMP's own sync must not
        /// move it and the game clock must not jump under it.
        /// </summary>
        public bool InHandover(Guid vesselId)
        {
            if (!Enabled || !Replicas.TryGetValue(vesselId, out var r) || r.Driving || !r.OwnHistory) return false;
            if (Time.realtimeSinceStartup - r.OwnSentRealtime >= HandoverWait) return false;
            return !LockSystem.LockQuery.UpdateLockBelongsToPlayer(vesselId, Me);
        }

        /// <summary>
        /// This game has just taken the controls of a vessel it was drawing, and its physics has yet to start the
        /// vessel from the stream's state (<see cref="ContinueTakenOver"/>, at the next physics step). Until then its
        /// rigidbodies only show the stream: each physics step this game ran on them from a placement they did not
        /// reach themselves (gravity for one step, this game's ground, the joints holding the pilot's shape), so they
        /// are no measurement of the vessel's motion. Read as one, they became the start of the take-over and the
        /// first state sent to the other game: a ship parked on the pad left at 0.2 m/s and bounced.
        /// </summary>
        public bool TakingOver(Guid vesselId) => Enabled && Replicas.TryGetValue(vesselId, out var r) && r.ContinueVessel != null;

        /// <summary>Co-op places this vessel (drawing it, or finishing a hand-over): LMP's position sync keeps off.</summary>
        public bool PlacesVessel(Guid vesselId) => IsDriving(vesselId) || InHandover(vesselId);

        public Replica GetReplica(Guid vesselId) => Replicas.TryGetValue(vesselId, out var r) ? r : null;

        /// <summary>
        /// Puts a replica's parts, transforms and rigidbodies, exactly where the stream says they are at the current
        /// game time. Call it right before replaying a structural change (decouple, undock) on the replica: between
        /// our end-of-frame placements the rigidbodies sit wherever the last physics step moved them, and the new
        /// vessel would start from there and keep the error until its own stream takes over.
        /// </summary>
        public void PlaceNow(Vessel vessel)
        {
            if (vessel == null || !vessel.loaded || vessel.packed) return;
            var r = GetReplica(vessel.id);
            if (r == null || !r.Driving || r.FlyByWireVessel != vessel) return;
            if (!TryGetPresentPose(r, out var pose, out _)) return;
            ApplyBlend(r, ref pose);
            var body = FlightGlobals.Bodies[r.BodyIndex];
            var before = CoopFrames.Capture(vessel, pose.Ut);
            CoopFrames.NormalizeLayout(vessel);
            CoopFrames.Apply(vessel, body, pose, true);
            LunaLog.Log($"[Coop] Placed {vessel.vesselName} on the stream before a structural change (was {(before.Pos - pose.Pos).Length:F2} m off, speed {pose.Vel.Length:F0} m/s)");
        }

        #endregion

        #region Network thread

        /// <summary>Called from the network thread for co-op motion and cockpit messages. Recycles the message.</summary>
        public void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                switch (msg.Data)
                {
                    case VesselCoopMotionMsgData m:
                        _incomingMotion.Enqueue(new IncomingMotion
                        {
                            VesselId = m.VesselId,
                            BodyIndex = m.BodyIndex,
                            Snapshot = new Snapshot
                            {
                                Ut = m.GameTime,
                                Pos = new Vec3d(m.Pos[0], m.Pos[1], m.Pos[2]),
                                Vel = new Vec3d(m.Vel[0], m.Vel[1], m.Vel[2]),
                                Rot = new Quatd(m.Rot[0], m.Rot[1], m.Rot[2], m.Rot[3]),
                                AngVel = new Vec3d(m.AngVel[0], m.AngVel[1], m.AngVel[2])
                            },
                            Ground = m.Ground
                        });
                        break;
                    case VesselCoopCockpitMsgData c:
                        _incomingCockpit.Enqueue(CoopCockpit.From(c));
                        break;
                }
            }
            finally
            {
                msg.Recycle();
            }
        }

        #endregion

        #region Receive / drive (Unity thread)

        private void Drain()
        {
            var now = Planetarium.GetUniversalTime();
            var rate = Math.Max(1f, TimeWarp.CurrentRate);

            while (_incomingMotion.TryDequeue(out var m))
            {
                var r = GetOrCreate(m.VesselId);
                if (r.BodyIndex != m.BodyIndex)
                {
                    r.Buffer.Clear();
                    r.BodyIndex = m.BodyIndex;
                    r.GroundOffset = 0;
                }
                var late = r.Buffer.Count > 0 && m.Snapshot.Ut < r.Buffer.Newest.Ut;
                if (r.Buffer.Add(m.Snapshot))
                {
                    if (!late) MatchGround(r, m.Snapshot.Pos, m.Ground);
                    // The other player's own samples from here on (this game may have been flying it until now).
                    r.OwnHistory = false;
                    r.Delay.AddSample((now - m.Snapshot.Ut) / rate);
                    if (late)
                    {
                        r.LateInserts++;
                        r.LastInsertFrame = Time.frameCount;
                    }
                }
                r.LastReceiveRealtime = Time.realtimeSinceStartup;
            }

            CoopShape.Drain();

            while (_incomingCockpit.TryDequeue(out var c))
            {
                var r = GetOrCreate(c.VesselId);
                if (r.Cockpit == null || c.GameTime >= r.Cockpit.GameTime)
                    r.Cockpit = c;
            }

            _toRemove.Clear();
            foreach (var r in Replicas.Values)
            {
                r.Delay.Update(Time.unscaledDeltaTime);
                UpdateDrivingState(r);
                if (r.Driving) ApplyCockpit(r);
                if (Time.realtimeSinceStartup - r.LastReceiveRealtime > 30) _toRemove.Add(r.VesselId);
            }
            foreach (var id in _toRemove)
            {
                StopDriving(Replicas[id]);
                Replicas.Remove(id);
            }
        }

        private Replica GetOrCreate(Guid id)
        {
            if (!Replicas.TryGetValue(id, out var r))
            {
                r = new Replica { VesselId = id };
                Replicas[id] = r;
            }
            return r;
        }

        private void UpdateDrivingState(Replica r)
        {
            var should = ShouldDrive(r, out var vessel);
            if (should && !r.Driving)
            {
                r.Driving = true;
                r.FlyByWireVessel = vessel;
                r.FlyByWire = st => { if (r.Driving && r.Cockpit != null) r.Cockpit.ApplyTo(st); };
                vessel.OnFlyByWire += r.FlyByWire;
                r.HasShown = false;
                BeginBlend(r, vessel);
                LunaLog.Log($"[Coop] Now drawing {vessel.vesselName} from the co-op stream");
            }
            else if (!should && r.Driving)
            {
                var drawn = r.FlyByWireVessel;
                StopDriving(r);
                // The controls came to this game (the Take control button, or LMP passing them on when the pilot left
                // the ship): fly on from exactly where the replay had the vessel, whichever way the lock arrived.
                if (drawn != null && drawn.loaded && !drawn.packed && LockSystem.LockQuery.UpdateLockBelongsToPlayer(r.VesselId, Me))
                    r.ContinueVessel = drawn;
            }
        }

        /// <summary>
        /// LMP makes a vessel immortal as soon as its controls belong to someone else, and immortal also switches off
        /// the vessel's FlightIntegrator, the part of KSP that applies gravity to it. Through a hand-over this game still
        /// simulates the vessel (make before break), so <see cref="VesselImmortalSystem"/> keeps it mortal meanwhile:
        /// made immortal there, a ship standing on the pad lost its weight and the pad threw it up by centimetres just as
        /// the other game took it over. When the hand-over ends (the vessel is drawn from the new pilot's stream, or the
        /// wait ran out) LMP's own rule applies again.
        /// </summary>
        private void SettleHandover(Replica r)
        {
            var handing = InHandover(r.VesselId);
            if (r.HandingOver && !handing && VesselImmortalSystem.Singleton.Enabled)
            {
                var vessel = FlightGlobals.FindVessel(r.VesselId);
                if (vessel != null && vessel.loaded) VesselImmortalSystem.Singleton.SetImmortalStateBasedOnLock(vessel);
            }
            r.HandingOver = handing;
        }

        private static void StopDriving(Replica r)
        {
            if (r.FlyByWireVessel != null && r.FlyByWire != null)
                r.FlyByWireVessel.OnFlyByWire -= r.FlyByWire;
            r.FlyByWireVessel = null;
            r.FlyByWire = null;
            if (r.Driving) LunaLog.Log($"[Coop] Stopped drawing {r.VesselId} from the co-op stream");
            r.Driving = false;
        }

        private bool ShouldDrive(Replica r, out Vessel vessel)
        {
            vessel = null;
            if (!CoopActive || !HighLogic.LoadedSceneIsFlight) return false;
            if (r.Buffer.Count == 0 || r.BodyIndex < 0 || r.BodyIndex >= FlightGlobals.Bodies.Count) return false;
            if (Time.realtimeSinceStartup - r.LastReceiveRealtime > StaleAfter) return false;
            if (LockSystem.LockQuery.UpdateLockBelongsToPlayer(r.VesselId, Me)) return false;
            // Make before break: this game was flying the vessel and has handed it over. Its physics keeps the vessel
            // moving as it was until the new pilot's first sample arrives; drawing it from this game's own last
            // sample instead would freeze it mid-motion (and the game clock often catches up with the shared one at
            // this moment, which makes that sample stale at once) and then snap it across.
            if (!r.Driving && r.OwnHistory && Time.realtimeSinceStartup - r.OwnSentRealtime < HandoverWait) return false;
            vessel = FlightGlobals.FindVessel(r.VesselId);
            if (vessel == null || !vessel.loaded) return false;
            if (vessel.packed && !CanDrivePacked(vessel)) return false;
            // Bound to another object: let go, and the next check binds to this one. ReferenceEquals, because Unity's
            // == says a destroyed vessel (one LMP just reloaded from new ship data) equals null, and the replica would
            // keep "driving" the dead object while the new copy flew on its own.
            if (r.Driving && !ReferenceEquals(r.FlyByWireVessel, vessel)) return false;
            return true;
        }

        /// <summary>
        /// A loaded vessel that is packed (on rails) while flying at normal speed, e.g. a stage that just separated on
        /// the other player's game and has not started its physics here yet. It is placed from the stream through its
        /// orbit, so it appears where it really is and unpacks with the right velocity. On rails warp both games
        /// propagate the same orbit, and landed vessels stay put, so those are left alone.
        /// </summary>
        /// <summary>The longest a game that handed a vessel over keeps simulating it while the new pilot's stream starts.</summary>
        private const float HandoverWait = 2f;

        private static bool CanDrivePacked(Vessel vessel) =>
            !vessel.LandedOrSplashed && (TimeWarp.CurrentRateIndex == 0 || TimeWarp.WarpMode == TimeWarp.Modes.LOW);

        /// <summary>Pose a replica should have at the current game time.</summary>
        /// <summary>
        /// Where the pilot's ship is at this game's present moment: its newest reported state (position, velocity,
        /// attitude, spin) carried forward by the physics it follows (the body's gravity and rotation exactly, plus
        /// what its engines or anything else were measured doing). One continuous prediction that the ship's
        /// position, its velocity, its orbit line and the maneuver readouts all come from.
        /// </summary>
        public bool TryGetPresentPose(Replica r, out Snapshot pose, out SampleKind kind)
        {
            pose = default(Snapshot);
            kind = SampleKind.None;
            if (r.Buffer.Count == 0 || r.BodyIndex < 0 || r.BodyIndex >= FlightGlobals.Bodies.Count) return false;
            var body = FlightGlobals.Bodies[r.BodyIndex];
            var now = Planetarium.GetUniversalTime();
            var rate = Math.Max(1f, TimeWarp.CurrentRate);
            var newest = r.Buffer.Newest;
            var ahead = now - newest.Ut;
            kind = ahead <= 0 ? SampleKind.Interpolated : ahead <= SnapshotBuffer.MaxExtrapolation * rate ? SampleKind.Extrapolated : SampleKind.Held;

            var spin = BodySpin(body);
            var extra = Vec3d.Zero;
            var horizon = double.PositiveInfinity;
            if (!Coasting(r))
            {
                extra = Ballistic.ExtraAcceleration(r.Buffer.AtOrBefore(newest.Ut - 0.1 * rate), newest, body.gravParameter, spin);
                horizon = HoldAfter * rate;
            }
            r.Extra = extra;
            pose = Ballistic.Predict(newest, now, body.gravParameter, spin, extra, horizon);
            pose.Pos = GroundMatch.Raise(pose.Pos, r.GroundOffset);
            r.Buffer.Trim(newest.Ut - 2.0 * rate);
            return true;
        }

        /// <summary>
        /// The pilot measured its ground under <paramref name="pos"/>; measure this game's ground under the same point
        /// and keep the difference (see <see cref="GroundMatch"/>). Where either game found no ground in reach (high
        /// up, or the spot is not loaded here) the last difference stands: it only matters near the ground, and
        /// keeping it avoids a step when the ground comes into reach again.
        /// </summary>
        private static void MatchGround(Replica r, Vec3d pos, double pilotGround)
        {
            if (double.IsNaN(pilotGround) || !HighLogic.LoadedSceneIsFlight || r.BodyIndex < 0 || r.BodyIndex >= FlightGlobals.Bodies.Count) return;
            var body = FlightGlobals.Bodies[r.BodyIndex];
            var ours = CoopFrames.GroundBelow(body, CoopFrames.BodyToWorldPos(body, CoopFrames.ToD(pos)));
            if (!GroundMatch.TryOffset(pilotGround, ours, out var offset)) return;
            if (Math.Abs(offset - r.GroundOffset) > 0.01)
                LunaLog.Log($"[Coop] The ground under {FlightGlobals.FindVessel(r.VesselId)?.vesselName ?? r.VesselId.ToString()} is " +
                            $"{Math.Abs(offset) * 100:F1} cm {(offset >= 0 ? "higher" : "lower")} here than in the other game: drawing it on this game's ground");
            r.GroundOffset = offset;
        }

        /// <summary>
        /// How far past its newest sample a ship that is not coasting is predicted before it waits for the stream
        /// (a hand-over to the other game stalls the stream for most of a second).
        /// </summary>
        private const double HoldAfter = 0.5;

        /// <summary>The body's rotation (rad/s) in body-fixed axes, as KSP turns its surface.</summary>
        public static Vec3d BodySpin(CelestialBody body) => CoopFrames.FromD(CoopFrames.WorldToBodyDir(body, body.angularVelocity));

        /// <summary>
        /// Nothing but gravity acts on the pilot's ship: no throttle, no RCS translation, above the atmosphere, not
        /// on the ground, not a kerbal. Then the prediction is the exact orbit and the orbit line holds perfectly still.
        /// </summary>
        private static bool Coasting(Replica r)
        {
            if (r.Cockpit == null) return false;
            if (r.Cockpit.MainThrottle > 0.001f || Math.Abs(r.Cockpit.X) + Math.Abs(r.Cockpit.Y) + Math.Abs(r.Cockpit.Z) > 0.001f) return false;
            var v = r.FlyByWireVessel ?? FlightGlobals.FindVessel(r.VesselId);
            if (v == null || v.isEVA || !AboveAtmosphere(v)) return false;
            return v.situation != Vessel.Situations.LANDED && v.situation != Vessel.Situations.SPLASHED &&
                   v.situation != Vessel.Situations.PRELAUNCH;
        }

        private void FixedDrive()
        {
            Drive(true);
            if (!Enabled || !HighLogic.LoadedSceneIsFlight) return;
            try { CoopReplicaContacts.Tick(); }
            catch (Exception e) { LunaLog.LogError($"[Coop] Error separating replica kerbals: {e}"); }
        }

        private void LateDrive() => Drive(false);

        /// <summary>
        /// A vessel this game was drawing and now flies: inside the physics step, put its rigidbodies once more exactly
        /// where the replay puts them, with the replay's velocities, so that its own physics continues the motion with
        /// no step. (Between physics steps the replay also moves the rendered transforms; starting from those, or from
        /// rigidbodies a frame old, the vessel lurched as physics took over.)
        /// </summary>
        private void ContinueTakenOver(Replica r)
        {
            var v = r.ContinueVessel;
            r.ContinueVessel = null;
            if (r.Driving || !v.loaded || v.packed || !ReferenceEquals(FlightGlobals.FindVessel(r.VesselId), v)) return;
            if (r.BodyIndex < 0 || r.BodyIndex >= FlightGlobals.Bodies.Count || !TryGetPresentPose(r, out var pose, out var kind)) return;
            var body = FlightGlobals.Bodies[r.BodyIndex];
            ApplyBlend(r, ref pose);
            var before = CoopFrames.Capture(v, pose.Ut);
            var step = CoopFrames.BeforePhysicsStep(body, pose, TimeWarp.fixedDeltaTime, r.Extra);
            CoopFrames.Apply(v, body, step, true);
            r.BlendStartRealtime = -1f;
            LunaLog.Log($"[Coop] Flying {v.vesselName} on from where the stream had it ({kind}, gap {(before.Pos - pose.Pos).Length:F3} m, " +
                        $"velocity {pose.Vel.Length:F2} m/s (was {before.Vel.Length:F2}), spin {pose.AngVel.Length * 57.3:F1} deg/s " +
                        $"(was {before.AngVel.Length * 57.3:F1}), extra {r.Extra.Length:F2} m/s2, fixed={Time.inFixedTimeStep}, " +
                        $"newest sample {(Planetarium.GetUniversalTime() - r.Buffer.Newest.Ut) * 1000:F0} ms old)");
        }

        private void Drive(bool physics)
        {
            if (!Enabled || !HighLogic.LoadedSceneIsFlight) return;
            foreach (var r in Replicas.Values)
            {
                // Decide here too: the frame the controls pass to another player must already be drawn from the stream.
                if (!r.Driving) UpdateDrivingState(r);
                SettleHandover(r);
                // Taken over (here, or since the last physics step): continue it within this step.
                if (physics && r.ContinueVessel != null) ContinueTakenOver(r);
                if (!r.Driving || r.FlyByWireVessel == null) continue;
                var vessel = r.FlyByWireVessel;
                if (!vessel.loaded) continue;
                if (!TryGetPresentPose(r, out var pose, out var kind)) continue;
                r.LastKind = kind;
                try
                {
                    var body = FlightGlobals.Bodies[r.BodyIndex];
                    // On rails the pilot sends no motion, only its orbit: place the vessel on that.
                    if (vessel.packed && CoopOrbitSync.TryOrbitPose(vessel, body, Planetarium.GetUniversalTime(), pose, out var onOrbit))
                        pose = onOrbit;
                    var predicted = pose;
                    Smooth(r, ref pose);
                    ApplyBlend(r, ref pose);
                    var stale = CoopFrames.NormalizeLayout(vessel);
                    if (stale > 0)
                        LunaLog.Log($"[Coop] Re-based the part layout of {vessel.vesselName} on its root (root was {stale:F2} m off, packed={vessel.packed})");
                    if (vessel.packed)
                    {
                        CoopFrames.ApplyPacked(vessel, body, pose);
                        r.LastAppliedPos = pose.Pos;
                        if (!r.LoggedPackedCoM)
                        {
                            r.LoggedPackedCoM = true;
                            LunaLog.Log($"[Coop] Placing packed {vessel.vesselName} through its orbit (parts={vessel.parts.Count} localCoM={vessel.localCoM} root={vessel.rootPart?.partInfo?.name})");
                        }
                        continue;
                    }
                    if (physics)
                    {
                        // KSP advances the clock at the start of a physics step and simulates after all scripts ran:
                        // place the rigidbodies so that this step's simulation carries them to the present.
                        CoopFrames.Apply(vessel, body, CoopFrames.BeforePhysicsStep(body, pose, TimeWarp.fixedDeltaTime, r.Extra), true);
                    }
                    else
                    {
                        CoopFrames.Apply(vessel, body, pose, false);
                    }
                    r.LastAppliedPos = pose.Pos;
                    if (physics) r.LastPhysicsDriveRealtime = Time.realtimeSinceStartup;
                    // The orbit (the map line, the maneuver readouts) comes from the same prediction as the ship.
                    CoopFrames.SetOrbitFromStream(vessel, body, predicted);
                }
                catch (Exception e)
                {
                    LunaLog.LogError($"[Coop] Error placing replica {r.VesselId}: {e}");
                    StopDriving(r);
                }
            }
        }

        private static bool AboveAtmosphere(Vessel v) =>
            v.mainBody != null && (!v.mainBody.atmosphere || v.altitude > v.mainBody.atmosphereDepth);

        /// <summary>Eases the shown pose toward the newest prediction (see <see cref="PoseSmoother"/>).</summary>
        private static void Smooth(Replica r, ref Snapshot pose)
        {
            pose = r.HasShown ? PoseSmoother.Step(r.Shown, pose) : pose;
            r.Shown = pose;
            r.HasShown = true;
        }

        private const float BlendTime = 0.2f;

        private static void ApplyBlend(Replica r, ref Snapshot pose)
        {
            if (r.BlendStartRealtime < 0) return;
            var age = Time.realtimeSinceStartup - r.BlendStartRealtime;
            if (age > 5 * BlendTime)
            {
                r.BlendStartRealtime = -1f;
                return;
            }
            var k = Math.Exp(-age / BlendTime);
            pose.Pos = pose.Pos + r.BlendPos * k;
            pose.Rot = (Quatd.Slerp(Quatd.Identity, r.BlendRot, k) * pose.Rot).Normalized;
        }

        /// <summary>
        /// When a vessel that was already moving on screen switches to replay (we just handed its controls to the
        /// other player), remember how far the stream's pose is from where it is now and blend that out.
        /// A vessel that only just appeared is simply placed.
        /// </summary>
        private void BeginBlend(Replica r, Vessel vessel)
        {
            r.BlendStartRealtime = -1f;
            if (vessel.packed || vessel.mainBody.flightGlobalsIndex != r.BodyIndex) return;
            if (!TryGetPresentPose(r, out var target, out var kind)) return;
            var current = CoopFrames.Capture(vessel, target.Ut);
            // Inside a physics step the rigidbodies have yet to make this step's own motion (the game clock and the
            // planets have already moved on; see CoopFrames.BeforePhysicsStep): add it before measuring the gap.
            if (Time.inFixedTimeStep)
            {
                var dt = TimeWarp.fixedDeltaTime;
                current = SnapshotBuffer.Extrapolate(current, dt);
                current.Pos = current.Pos - CoopFrames.FromD(CoopFrames.WorldToBodyDir(vessel.mainBody, Krakensbane.GetFrameVelocity())) * dt;
            }
            var offset = current.Pos - target.Pos;
            var newest = r.Buffer.Newest;
            var detail = $"gap {offset.Length:F2} m, speed {current.Vel.Length:F0} m/s, {kind} from {r.Buffer.Count} samples " +
                         $"(oldest {target.Ut - r.Buffer.Oldest.Ut:F3}s ago, newest {target.Ut - newest.Ut:F3}s ago), " +
                         $"stream speed {newest.Vel.Length:F0} m/s, fixed={Time.inFixedTimeStep}";
            if (offset.Length > 30)
            {
                LunaLog.Log($"[Coop] Placing {vessel.vesselName} straight on the stream ({detail})");
                return;
            }
            LunaLog.Log($"[Coop] Blending {vessel.vesselName} into the stream over {BlendTime}s ({detail})");
            r.BlendPos = offset;
            r.BlendRot = (current.Rot * target.Rot.Conjugate).Normalized;
            r.BlendStartRealtime = Time.realtimeSinceStartup;
        }

        private static void ApplyCockpit(Replica r)
        {
            var c = r.Cockpit;
            var v = r.FlyByWireVessel;
            if (c == null || v == null) return;

            if (v.ActionGroups[KSPActionGroup.SAS] != c.Sas) v.ActionGroups.SetGroup(KSPActionGroup.SAS, c.Sas);
            if (v.ActionGroups[KSPActionGroup.RCS] != c.Rcs) v.ActionGroups.SetGroup(KSPActionGroup.RCS, c.Rcs);
            if (c.Sas && v.Autopilot != null && (int)v.Autopilot.Mode != c.SasMode)
            {
                var mode = (VesselAutopilot.AutopilotMode)c.SasMode;
                if (v.Autopilot.CanSetMode(mode)) v.Autopilot.SetMode(mode);
            }

            // Engines: match ignition so the flames and sounds are the pilot's.
            var engineIndex = 0;
            for (var i = 0; i < v.parts.Count && engineIndex < c.EngineIds.Count; i++)
            {
                var p = v.parts[i];
                for (var m = 0; m < p.Modules.Count; m++)
                {
                    if (!(p.Modules[m] is ModuleEngines e)) continue;
                    var idx = FindEngine(c, p.flightID, engineIndex);
                    if (idx < 0) continue;
                    engineIndex = idx + 1;
                    var ignited = c.EngineIgnited[idx];
                    if (ignited && !e.EngineIgnited) e.Activate();
                    else if (!ignited && e.EngineIgnited) e.Shutdown();
                }
            }

            if (v == FlightGlobals.ActiveVessel && VesselCommon.IsSpectating)
            {
                // The copilot's throttle gauge and navball read the input handler state.
                FlightInputHandler.state.mainThrottle = c.MainThrottle;
                v.currentStage = c.CurrentStage;
            }
        }

        private static int FindEngine(CoopCockpit c, uint flightId, int from)
        {
            for (var i = from; i < c.EngineIds.Count; i++)
                if (c.EngineIds[i] == flightId) return i;
            for (var i = 0; i < from && i < c.EngineIds.Count; i++)
                if (c.EngineIds[i] == flightId) return i;
            return -1;
        }

        #endregion

        #region Send (Unity thread)

        private void SendStreams()
        {
            if (!Enabled || !CoopActive || !HighLogic.LoadedSceneIsFlight) return;
            var now = Planetarium.GetUniversalTime();
            var real = Time.realtimeSinceStartup;
            var me = Me;

            for (var i = 0; i < FlightGlobals.VesselsLoaded.Count; i++)
            {
                var v = FlightGlobals.VesselsLoaded[i];
                if (v == null || v.mainBody == null || v.rootPart == null) continue;
                if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me)) continue;
                if (IsDriving(v.id) || TakingOver(v.id)) continue;
                if (v.packed)
                {
                    // On rails: no motion to stream, but the orbit is all the other game needs.
                    CoopOrbitSync.SendIfDue(v, now);
                    continue;
                }

                CoopOrbitSync.SendIfDue(v, now);
                CoopShape.SendIfDue(v, now);

                if (!_lastMotionSent.TryGetValue(v.id, out var lastSent) || real - lastSent >= MotionInterval)
                {
                    if (!_lastMotionUt.TryGetValue(v.id, out var lastUt) || now > lastUt)
                    {
                        SendMotion(v, now);
                        _lastMotionSent[v.id] = real;
                        _lastMotionUt[v.id] = now;
                    }
                }

                _lastCockpitSent.TryGetValue(v.id, out var lastCockpit);
                if (real - lastCockpit >= CockpitMinInterval)
                {
                    var cockpit = CoopCockpit.Capture(v, now);
                    _lastCockpit.TryGetValue(v.id, out var prev);
                    if (real - lastCockpit >= CockpitKeepAlive || cockpit.DiffersNoticeably(prev))
                    {
                        var data = MessageFactory.CreateNewMessageData<VesselCoopCockpitMsgData>();
                        cockpit.Fill(data);
                        NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(data));
                        _lastCockpit[v.id] = cockpit;
                        _lastCockpitSent[v.id] = real;
                    }
                }
            }
        }

        private void SendMotion(Vessel v, double ut)
        {
            var s = CoopFrames.Capture(v, ut);

            // Keep our own recent motion as replica history: if the controls pass to another player, this game
            // switches to replaying their stream immediately and continuously, with no gap for LMP's older
            // position sync to fill.
            var own = GetOrCreate(v.id);
            if (own.BodyIndex != v.mainBody.flightGlobalsIndex)
            {
                own.Buffer.Clear();
                own.BodyIndex = v.mainBody.flightGlobalsIndex;
            }
            own.Buffer.Add(s);
            own.Buffer.Trim(ut - 2.0);
            own.GroundOffset = 0;
            own.OwnHistory = true;
            own.OwnSentRealtime = Time.realtimeSinceStartup;
            own.LastReceiveRealtime = Time.realtimeSinceStartup;

            var data = MessageFactory.CreateNewMessageData<VesselCoopMotionMsgData>();
            data.VesselId = v.id;
            data.GameTime = ut;
            data.BodyIndex = v.mainBody.flightGlobalsIndex;
            data.Pos[0] = s.Pos.X; data.Pos[1] = s.Pos.Y; data.Pos[2] = s.Pos.Z;
            data.Vel[0] = s.Vel.X; data.Vel[1] = s.Vel.Y; data.Vel[2] = s.Vel.Z;
            data.Rot[0] = (float)s.Rot.X; data.Rot[1] = (float)s.Rot.Y; data.Rot[2] = (float)s.Rot.Z; data.Rot[3] = (float)s.Rot.W;
            data.AngVel[0] = (float)s.AngVel.X; data.AngVel[1] = (float)s.AngVel.Y; data.AngVel[2] = (float)s.AngVel.Z;
            data.Ground = CoopFrames.GroundBelow(v.mainBody, v.vesselTransform.position);
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(data));
        }

        #endregion

        #region Debug

        private void PublishDebug()
        {
            var inv = CultureInfo.InvariantCulture;
            lock (CoopDev.CoopDevSystem.Extra)
            {
                CoopDev.CoopDevSystem.Extra.Clear();
                foreach (var r in Replicas.Values)
                {
                    CoopDev.CoopDevSystem.Extra[$"replica {r.VesselId}"] =
                        $"driving={r.Driving} kind={r.LastKind} snapshots={r.Buffer.Count} delayMs={(r.Delay.Delay * 1000).ToString("F0", inv)} " +
                        $"lagMs={(r.Delay.MeanLag * 1000).ToString("F0", inv)} jitterMs={(r.Delay.LagDeviation * 1000).ToString("F0", inv)} " +
                        $"cockpitThrottle={(r.Cockpit != null ? r.Cockpit.MainThrottle.ToString("F2", inv) : "-")}";
                }
            }
        }

        #endregion
    }
}
