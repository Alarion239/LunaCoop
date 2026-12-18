using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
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
            /// <summary>Realtime of the last physics frame this game placed the vessel from the stream.</summary>
            public float LastPhysicsDriveRealtime = -1f;
            public SampleKind LastKind;
            /// <summary>Diagnostics: samples that arrived after a newer one (reordered by the network).</summary>
            public int LateInserts;
            public int LastInsertFrame = -1;
            /// <summary>
            /// Where the pilot's ship really is relative to the position its orbit gives (body-fixed, averaged over
            /// about a second). KSP files a ship's orbit one physics step off its rigidbodies, so the two differ by a
            /// steady ~28 m at 1400 m/s; adding this keeps a ship placed on the orbit exactly where the pilot has it.
            /// </summary>
            public Vec3d OrbitOffsetPos;
            public Vec3d OrbitOffsetVel;
            public bool HasOrbitOffset;
            public float OrbitOffsetRealtime;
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
            Replicas.Clear();
            _lastMotionSent.Clear();
            _lastMotionUt.Clear();
            _lastCockpitSent.Clear();
            _lastCockpit.Clear();
            while (_incomingMotion.TryDequeue(out _)) { }
            while (_incomingCockpit.TryDequeue(out _)) { }
            CoopManeuverSync.Reset();
            CoopOrbitSync.Reset();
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
                            }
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
                }
                var late = r.Buffer.Count > 0 && m.Snapshot.Ut < r.Buffer.Newest.Ut;
                if (r.Buffer.Add(m.Snapshot))
                {
                    r.Delay.AddSample((now - m.Snapshot.Ut) / rate);
                    if (late)
                    {
                        r.LateInserts++;
                        r.LastInsertFrame = Time.frameCount;
                    }
                }
                r.LastReceiveRealtime = Time.realtimeSinceStartup;
            }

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
                StopDriving(r);
            }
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
        private static bool CanDrivePacked(Vessel vessel) =>
            !vessel.LandedOrSplashed && (TimeWarp.CurrentRateIndex == 0 || TimeWarp.WarpMode == TimeWarp.Modes.LOW);

        /// <summary>Pose a replica should have at the current game time.</summary>
        public bool TryGetPresentPose(Replica r, out Snapshot pose, out SampleKind kind)
        {
            var now = Planetarium.GetUniversalTime();
            var rate = Math.Max(1f, TimeWarp.CurrentRate);
            var sampleUt = now - r.Delay.Delay * rate;
            if (!r.Buffer.TryPredict(sampleUt, now, SnapshotBuffer.DefaultPredictionWindow * rate, out pose, out kind))
                return false;
            r.Buffer.Trim(sampleUt - 1.0 - 2 * SnapshotBuffer.DefaultPredictionWindow * rate);
            return true;
        }

        private void FixedDrive() => Drive(true);

        private void LateDrive() => Drive(false);

        private void Drive(bool physics)
        {
            if (!Enabled || !HighLogic.LoadedSceneIsFlight) return;
            foreach (var r in Replicas.Values)
            {
                // Decide here too: the frame the controls pass to another player must already be drawn from the stream.
                if (!r.Driving) UpdateDrivingState(r);
                if (!r.Driving || r.FlyByWireVessel == null) continue;
                var vessel = r.FlyByWireVessel;
                if (!vessel.loaded) continue;
                if (!TryGetPresentPose(r, out var pose, out var kind)) continue;
                r.LastKind = kind;
                try
                {
                    var body = FlightGlobals.Bodies[r.BodyIndex];
                    // Coasting with the motion stream paused (a network hiccup) or on rails: follow the pilot's own
                    // orbit instead of holding still and then jumping ahead.
                    var coasting = r.Cockpit == null || r.Cockpit.MainThrottle < 0.001f;
                    // Coasting in space with no engine or RCS input: the pilot's ship moves exactly along its orbit,
                    // so place it there rather than guessing ahead between samples (that shook it by up to 3 m).
                    var drifting = coasting && AboveAtmosphere(vessel) &&
                                   (r.Cockpit == null || Math.Abs(r.Cockpit.X) + Math.Abs(r.Cockpit.Y) + Math.Abs(r.Cockpit.Z) < 0.001f);
                    if (coasting && !vessel.isEVA && (kind == SampleKind.Held || vessel.packed || drifting) &&
                        CoopOrbitSync.TryOrbitPose(vessel, body, Planetarium.GetUniversalTime(), pose, out var onOrbit))
                    {
                        if (!vessel.packed) AnchorOnStream(r, kind, pose, ref onOrbit);
                        pose = onOrbit;
                    }
                    else
                    {
                        r.HasOrbitOffset = false;
                    }
                    var streamed = pose;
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
                        CoopFrames.Apply(vessel, body, CoopFrames.BeforePhysicsStep(body, pose, TimeWarp.fixedDeltaTime), true);
                    }
                    else
                    {
                        CoopFrames.Apply(vessel, body, pose, false);
                    }
                    r.LastAppliedPos = pose.Pos;
                    if (physics) r.LastPhysicsDriveRealtime = Time.realtimeSinceStartup;
                    // The orbit KSP derives from the replayed rigidbodies shakes (eased position, set velocity, gravity
                    // added by the step): take it straight from the pilot's own position and velocity instead.
                    if (!CoopOrbitSync.ApplyToVessel(vessel, body))
                        CoopFrames.SetOrbitFromStream(vessel, body, streamed);
                }
                catch (Exception e)
                {
                    LunaLog.LogError($"[Coop] Error placing replica {r.VesselId}: {e}");
                    StopDriving(r);
                }
            }
        }

        /// <summary>
        /// Moves a pose taken from the pilot's orbit by the averaged gap between the orbit and the stream, so it is
        /// where the pilot's ship is rather than a physics step along the track. While the stream is paused (Held)
        /// the last gap is kept.
        /// </summary>
        private static void AnchorOnStream(Replica r, SampleKind kind, Snapshot streamPose, ref Snapshot onOrbit)
        {
            var now = Time.realtimeSinceStartup;
            if (kind != SampleKind.Held)
            {
                var dPos = streamPose.Pos - onOrbit.Pos;
                var dVel = streamPose.Vel - onOrbit.Vel;
                if (!r.HasOrbitOffset || (dPos - r.OrbitOffsetPos).Length > 200)
                {
                    r.OrbitOffsetPos = dPos;
                    r.OrbitOffsetVel = dVel;
                    r.HasOrbitOffset = true;
                }
                else
                {
                    var a = 1 - Math.Exp(-Math.Max(now - r.OrbitOffsetRealtime, 0) / 1.0);
                    r.OrbitOffsetPos = r.OrbitOffsetPos + (dPos - r.OrbitOffsetPos) * a;
                    r.OrbitOffsetVel = r.OrbitOffsetVel + (dVel - r.OrbitOffsetVel) * a;
                }
                r.OrbitOffsetRealtime = now;
            }
            if (!r.HasOrbitOffset) return;
            onOrbit.Pos = onOrbit.Pos + r.OrbitOffsetPos;
            onOrbit.Vel = onOrbit.Vel + r.OrbitOffsetVel;
        }

        /// <summary>
        /// The pose on the pilot's orbit where this game shows the ship (with the gap to the stream it keeps), for
        /// taking the controls without a jump. False if no recent orbit or no measured gap is known.
        /// </summary>
        public bool TryShownOrbitPose(Vessel vessel, CelestialBody body, double ut, Snapshot attitude, out Snapshot pose)
        {
            pose = attitude;
            // Without a measured gap the bare orbit is a physics step along the track from the ship: keep the pose.
            if (!Replicas.TryGetValue(vessel.id, out var r) || !r.HasOrbitOffset) return false;
            if (!CoopOrbitSync.TryOrbitPose(vessel, body, ut, attitude, out pose)) return false;
            pose.Pos = pose.Pos + r.OrbitOffsetPos;
            pose.Vel = pose.Vel + r.OrbitOffsetVel;
            return true;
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
            r.HasOrbitOffset = false;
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
                if (IsDriving(v.id)) continue;
                if (v.packed)
                {
                    // On rails: no motion to stream, but the orbit is all the other game needs.
                    CoopOrbitSync.SendIfDue(v, now);
                    continue;
                }

                CoopOrbitSync.SendIfDue(v, now);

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
            own.LastReceiveRealtime = Time.realtimeSinceStartup;

            var data = MessageFactory.CreateNewMessageData<VesselCoopMotionMsgData>();
            data.VesselId = v.id;
            data.GameTime = ut;
            data.BodyIndex = v.mainBody.flightGlobalsIndex;
            data.Pos[0] = s.Pos.X; data.Pos[1] = s.Pos.Y; data.Pos[2] = s.Pos.Z;
            data.Vel[0] = s.Vel.X; data.Vel[1] = s.Vel.Y; data.Vel[2] = s.Vel.Z;
            data.Rot[0] = (float)s.Rot.X; data.Rot[1] = (float)s.Rot.Y; data.Rot[2] = (float)s.Rot.Z; data.Rot[3] = (float)s.Rot.W;
            data.AngVel[0] = (float)s.AngVel.X; data.AngVel[1] = (float)s.AngVel.Y; data.AngVel[2] = (float)s.AngVel.Z;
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
