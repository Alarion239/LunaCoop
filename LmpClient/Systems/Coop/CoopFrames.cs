using LmpCommon.Coop;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// Conversions between Unity world space and the body-fixed frame of a celestial body, in double precision.
    /// The body-fixed frame rotates with the planet and is independent of floating origin, Krakensbane and
    /// inverse-rotation mode, so two games can exchange poses in it.
    /// </summary>
    public static class CoopFrames
    {
        public static Vector3d ToD(Vec3d v) => new Vector3d(v.X, v.Y, v.Z);
        public static Vec3d FromD(Vector3d v) => new Vec3d(v.x, v.y, v.z);
        public static Quaternion ToQ(Quatd q) => new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W);
        public static Quatd FromQ(Quaternion q) => new Quatd(q.x, q.y, q.z, q.w);

        public static Vector3d WorldToBodyPos(CelestialBody body, Vector3d worldPos) =>
            QuaternionD.Inverse(body.rotation) * (worldPos - body.position);

        public static Vector3d BodyToWorldPos(CelestialBody body, Vector3d bodyPos) =>
            body.rotation * bodyPos + body.position;

        public static Vector3d WorldToBodyDir(CelestialBody body, Vector3d worldDir) =>
            QuaternionD.Inverse(body.rotation) * worldDir;

        public static Vector3d BodyToWorldDir(CelestialBody body, Vector3d bodyDir) =>
            body.rotation * bodyDir;

        public static Quaternion WorldToBodyRot(CelestialBody body, Quaternion worldRot) =>
            Quaternion.Inverse(body.bodyTransform.rotation) * worldRot;

        public static Quaternion BodyToWorldRot(CelestialBody body, Quaternion bodyRot) =>
            body.bodyTransform.rotation * bodyRot;

        /// <summary>
        /// Velocity of the rotating (body-fixed) frame at a world position, as seen in Unity world space.
        /// Zero when KSP is in inverse-rotation mode (the Unity world co-rotates with the body).
        /// </summary>
        public static Vector3d FrameVelocity(CelestialBody body, Vector3d worldPos) =>
            body.inverseRotation ? Vector3d.zero : body.getRFrmVel(worldPos);

        public static Vector3d FrameAngularVelocity(CelestialBody body) =>
            body.inverseRotation ? Vector3d.zero : body.angularVelocity;

        /// <summary>
        /// How far from the body's centre this game's ground is straight below a world position (the pad, buildings,
        /// terrain; never a vessel), or NaN if there is none within <see cref="GroundMatch.Reach"/>.
        /// </summary>
        public static double GroundBelow(CelestialBody body, Vector3d worldPos)
        {
            var down = body.position - worldPos;
            if (down.sqrMagnitude < 1) return double.NaN;
            if (!Physics.Raycast((Vector3)worldPos, (Vector3)down.normalized, out var hit, GroundMatch.Reach, LocalSceneryMask, QueryTriggerInteraction.Ignore))
                return double.NaN;
            return WorldToBodyPos(body, hit.point).magnitude;
        }

        /// <summary>Unity layer 15, "Local Scenery": the terrain and everything built on it.</summary>
        private const int LocalSceneryMask = 1 << 15;

        /// <summary>
        /// Samples a loaded vessel in the body-fixed frame: the pose of its root part, and the motion of the whole
        /// vessel as one rigid body, given at the root. Not the root part's own motion: a part also wobbles against
        /// the rest of the vessel on its joints (a kerbal holding the pod's ladder shook the pod at 56 deg/s while the
        /// rocket stood still, and the game that took the rocket over spun it at that rate until it fell over).
        /// </summary>
        public static Snapshot Capture(Vessel vessel, double ut)
        {
            var body = vessel.mainBody;
            var root = vessel.rootPart;
            var worldPos = (Vector3d)vessel.vesselTransform.position;
            var worldRot = vessel.vesselTransform.rotation;

            Vector3d worldVel;
            Vector3d angVel;
            if (!vessel.packed && TryWholeMotion(vessel, worldPos, out var velAtRoot, out var whole))
            {
                worldVel = velAtRoot + Krakensbane.GetFrameVelocity();
                angVel = whole;
            }
            else if (root != null && root.rb != null)
            {
                worldVel = (Vector3d)root.rb.velocity + Krakensbane.GetFrameVelocity();
                angVel = root.rb.angularVelocity;
            }
            else
            {
                worldVel = vessel.velocityD;
                angVel = vessel.angularVelocityD;
            }

            var srfVelWorld = worldVel - FrameVelocity(body, worldPos);
            var relAngVel = angVel - FrameAngularVelocity(body);

            return new Snapshot
            {
                Ut = ut,
                Pos = FromD(WorldToBodyPos(body, worldPos)),
                Vel = FromD(WorldToBodyDir(body, srfVelWorld)),
                Rot = FromQ(WorldToBodyRot(body, worldRot)),
                AngVel = FromD(WorldToBodyDir(body, relAngVel))
            };
        }

        private static readonly RigidMotion Motion = new RigidMotion();

        /// <summary>
        /// The vessel's motion as one rigid body, from all its parts' rigidbodies (Unity world space, velocities in
        /// the Krakensbane frame): the velocity of the point <paramref name="at"/> moving with it, and its angular
        /// velocity.
        /// </summary>
        public static bool TryWholeMotion(Vessel vessel, Vector3d at, out Vector3d velAt, out Vector3d angVel)
        {
            velAt = angVel = Vector3d.zero;
            Motion.Clear();
            foreach (var part in vessel.parts)
            {
                var rb = part != null ? part.rb : null;
                if (rb == null || rb.isKinematic) continue;
                var axes = rb.rotation * rb.inertiaTensorRotation;
                Motion.Add(rb.mass, FromD(rb.worldCenterOfMass), FromD(rb.velocity), FromD(rb.angularVelocity),
                    Sym3.Rotated(FromD(rb.inertiaTensor), FromQ(axes)));
            }
            if (Motion.Count == 0 || !Motion.TrySolve(out var com, out var vel, out var ang)) return false;
            angVel = ToD(ang);
            velAt = ToD(vel) + Vector3d.Cross(angVel, at - ToD(com));
            return true;
        }

        /// <summary>
        /// Re-expresses every part's orgPos/orgRot relative to the vessel's current root, the way KSP's own
        /// Part.UpdateOrgPosAndRot leaves them after a vessel is rebuilt. A stage that just separated in another game
        /// can arrive with the layout of the whole rocket, so its root sits metres from the origin; KSP places packed
        /// vessels at position + rotation * orgPos and would draw the whole stage shifted by that much.
        /// Returns the root's old offset in metres when something changed, otherwise 0.
        /// </summary>
        public static float NormalizeLayout(Vessel vessel)
        {
            var root = vessel.rootPart;
            if (root == null) return 0;
            var rootPos = root.orgPos;
            var rootRot = root.orgRot;
            if (rootPos.sqrMagnitude < 1e-8f && Mathf.Abs(Quaternion.Dot(rootRot, Quaternion.identity)) > 0.999999f)
                return 0;
            var inv = Quaternion.Inverse(rootRot);
            for (var i = 0; i < vessel.parts.Count; i++)
            {
                var part = vessel.parts[i];
                if (part == null) continue;
                part.orgPos = inv * (part.orgPos - rootPos);
                part.orgRot = inv * part.orgRot;
            }
            root.orgPos = Vector3.zero;
            root.orgRot = Quaternion.identity;
            return Mathf.Max(rootPos.magnitude, 1e-3f);
        }

        /// <summary>
        /// Places a packed (on rails) vessel: sets its orbit from the body-fixed state so KSP's own rails propagation
        /// and the eventual unpacking continue from it, then lays out the parts.
        /// </summary>
        public static void ApplyPacked(Vessel vessel, CelestialBody body, Snapshot s)
        {
            var rootPos = BodyToWorldPos(body, ToD(s.Pos));
            var worldRot = BodyToWorldRot(body, ToQ(s.Rot));
            var comOffset = (QuaternionD)worldRot * (Vector3d)vessel.localCoM;
            var comPos = rootPos + comOffset;
            var srfAngVelWorld = BodyToWorldDir(body, ToD(s.AngVel));
            var srfVelAtCom = BodyToWorldDir(body, ToD(s.Vel)) + Vector3d.Cross(srfAngVelWorld, comOffset);
            var inertialVel = srfVelAtCom + body.getRFrmVel(comPos);

            if (vessel.orbitDriver != null && vessel.mainBody == body)
            {
                // The orbit driver subtracts the CoM offset using the vessel's current rotation: turn it first.
                vessel.SetRotation(worldRot, false);
                var ut = Planetarium.GetUniversalTime();
                vessel.orbitDriver.orbit.UpdateFromStateVectors((comPos - body.position).xzy, inertialVel.xzy, body, ut);
                vessel.orbitDriver.updateFromParameters();
            }
            else
            {
                vessel.SetPosition(comPos - comOffset);
            }
            Apply(vessel, body, s, false);
        }

        /// <summary>
        /// Sets the orbit of an unpacked, replayed vessel from a streamed state (the pilot's own position and velocity),
        /// without moving the vessel. Its orbit line, apoapsis/periapsis and maneuver predictions then match the
        /// pilot's instead of shaking with the replay's small corrections.
        /// </summary>
        public static void SetOrbitFromStream(Vessel vessel, CelestialBody body, Snapshot s)
        {
            var driver = vessel.orbitDriver;
            if (driver == null || vessel.packed || vessel.mainBody != body || driver.updateMode != OrbitDriver.UpdateMode.TRACK_Phys) return;
            var rootPos = BodyToWorldPos(body, ToD(s.Pos));
            var worldRot = BodyToWorldRot(body, ToQ(s.Rot));
            var comOffset = (QuaternionD)worldRot * (Vector3d)vessel.localCoM;
            var comPos = rootPos + comOffset;
            var srfAngVelWorld = BodyToWorldDir(body, ToD(s.AngVel));
            var srfVelAtCom = BodyToWorldDir(body, ToD(s.Vel)) + Vector3d.Cross(srfAngVelWorld, comOffset);
            var inertialVel = srfVelAtCom + body.getRFrmVel(comPos);
            driver.orbit.UpdateFromStateVectors((comPos - body.position).xzy, inertialVel.xzy, body, Planetarium.GetUniversalTime());
        }

        /// <summary>
        /// The pose to give a vessel's rigidbodies inside a physics step so that the step's own simulation carries it
        /// to <paramref name="pose"/> (see <see cref="PhysicsStep"/>).
        /// </summary>
        public static Snapshot BeforePhysicsStep(CelestialBody body, Snapshot pose, double dt) =>
            BeforePhysicsStep(body, pose, dt, Vec3d.Zero);

        /// <param name="extra">What besides gravity accelerates the vessel (see <see cref="Ballistic.ExtraAcceleration"/>).</param>
        public static Snapshot BeforePhysicsStep(CelestialBody body, Snapshot pose, double dt, Vec3d extra)
            => PhysicsStep.Before(pose, dt, body.gravParameter, CoopReplicaSystem.BodySpin(body), extra, FrameShift(body), body.inverseRotation);

        /// <summary>
        /// Where the physics step in progress takes a vessel whose rigidbodies were captured inside it as
        /// <paramref name="captured"/> (see <see cref="PhysicsStep"/>).
        /// </summary>
        public static Snapshot AfterPhysicsStep(CelestialBody body, Snapshot captured, double dt) =>
            PhysicsStep.After(captured, dt, CoopReplicaSystem.BodySpin(body), FrameShift(body), body.inverseRotation);

        /// <summary>
        /// KSP starts or stops turning the world with the planet (at 100 km over Kerbin) in the middle of a physics
        /// step: the planet has made the step the old way, the rigidbodies get the velocities for the new way and make
        /// it after. Over that one step the ship is off its orbit by what the surface turns (4 m at 100 km): too little
        /// if the world now turns, too much if it no longer does. Alone nobody can tell, everything near shifts alike;
        /// but in co-op a ship close by may be simulated in the other game, which switches at another moment. This
        /// gives each ship the step it should have made. (Ships drawn from the stream are placed after this.)
        /// </summary>
        public static void CompleteFrameSwitch(GameEvents.HostTargetAction<CelestialBody, bool> change)
        {
            // Outside a physics step (a ship placed into an orbit) nothing is half done.
            if (!CoopReplicaSystem.CoopActive || !Time.inFixedTimeStep) return;
            var body = change.host;
            var worldTurns = change.target;
            foreach (var vessel in FlightGlobals.VesselsLoaded)
            {
                if (vessel == null || vessel.packed || vessel.mainBody != body) continue;
                var surface = (Vector3)(body.getRFrmVel(vessel.CoMD) * TimeWarp.fixedDeltaTime);
                Shift(vessel, worldTurns ? surface : -surface);
                LunaLog.Log($"[Coop] KSP's world {(worldTurns ? "now turns" : "no longer turns")} with {body.bodyName}: kept {vessel.vesselName} on its orbit ({surface.magnitude:F2} m)");
            }
        }

        /// <summary>Moves a loaded, unpacked vessel's rigidbodies, all alike.</summary>
        public static void Shift(Vessel vessel, Vector3 shift)
        {
            for (var i = 0; i < vessel.parts.Count; i++)
            {
                var part = vessel.parts[i];
                if (part == null || part.rb == null || part.physicalSignificance != Part.PhysicalSignificance.FULL) continue;
                part.rb.position += shift;
                part.partTransform.position += shift;
            }
        }

        private static Vec3d FrameShift(CelestialBody body) => FromD(WorldToBodyDir(body, Krakensbane.GetFrameVelocity()));

        /// <summary>
        /// Places every part of a loaded vessel at the given body-fixed pose (its root's), bent the way the game that
        /// flies it has it, and gives the rigidbodies the matching world velocities, so the physics step between our
        /// updates moves them along the same path.
        /// </summary>
        public static void Apply(Vessel vessel, CelestialBody body, Snapshot s, bool setRigidbodies) =>
            Apply(vessel, body, s, setRigidbodies, CoopShape.For(vessel));

        /// <param name="shape">How the game that flies the vessel has it bent (see <see cref="CoopShape"/>); parts it
        /// doesn't cover, and every part of a packed vessel, are laid out as built.</param>
        public static void Apply(Vessel vessel, CelestialBody body, Snapshot s, bool setRigidbodies, CoopShape.Shape shape)
        {
            var worldPos = BodyToWorldPos(body, ToD(s.Pos));
            var worldRot = BodyToWorldRot(body, ToQ(s.Rot));
            var srfVelWorld = BodyToWorldDir(body, ToD(s.Vel));
            var rbVel = srfVelWorld + FrameVelocity(body, worldPos) - Krakensbane.GetFrameVelocity();
            var angVelWorld = (Vector3)(BodyToWorldDir(body, ToD(s.AngVel)) + FrameAngularVelocity(body));

            if (!vessel.loaded)
            {
                vessel.vesselTransform.position = worldPos;
                vessel.vesselTransform.rotation = worldRot;
                return;
            }

            var pos = (Vector3)worldPos;
            // Part layout relative to the current root. orgPos/orgRot are relative to the root at assembly, which a
            // freshly separated stage may not have been: measure from the root's own entry so stale values cancel.
            var root = vessel.rootPart;
            var rootOrgPos = root != null ? root.orgPos : Vector3.zero;
            var rootOrgRotInv = root != null ? Quaternion.Inverse(root.orgRot) : Quaternion.identity;
            for (var i = 0; i < vessel.parts.Count; i++)
            {
                var part = vessel.parts[i];
                if (part == null) continue;
                Quaternion partRot;
                Vector3 offset;
                if (!vessel.packed && shape != null && shape.TryGet(part.flightID, out var shapePos, out var shapeRot))
                {
                    partRot = worldRot * shapeRot;
                    offset = worldRot * shapePos;
                }
                else
                {
                    partRot = worldRot * (rootOrgRotInv * part.orgRot);
                    offset = worldRot * (rootOrgRotInv * (part.orgPos - rootOrgPos));
                }
                var partPos = pos + offset;
                part.partTransform.rotation = partRot;
                if (vessel.packed || part.physicalSignificance == Part.PhysicalSignificance.FULL)
                    part.partTransform.position = partPos;

                if (setRigidbodies && !vessel.packed && part.rb != null)
                {
                    part.rb.rotation = partRot;
                    if (part.physicalSignificance == Part.PhysicalSignificance.FULL)
                        part.rb.position = partPos;
                    part.rb.velocity = (Vector3)rbVel + Vector3.Cross(angVelWorld, offset);
                    part.rb.angularVelocity = angVelWorld;
                }
            }
        }
    }
}
