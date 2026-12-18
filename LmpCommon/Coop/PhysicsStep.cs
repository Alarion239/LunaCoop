namespace LmpCommon.Coop
{
    /// <summary>
    /// Poses on either side of one physics step. KSP moves the game clock and the planets to the end of the step
    /// first and lets the physics engine move the ships last. In between, a ship's rigidbodies are where they were at
    /// the start of the step while the planet already stands as at its end, and a body-fixed pose taken or given there
    /// has to allow for both the ship's and the planet's motion over the step.
    /// </summary>
    /// <remarks>
    /// Near a planet KSP turns the whole world with it (<c>worldTurns</c>; below 100 km at Kerbin): the planet's
    /// surface then stands still and rigidbodies move at their surface velocity. Higher up the planet turns in a still
    /// world and rigidbodies move at their inertial velocity. <c>kraken</c> is the velocity KSP takes off every
    /// rigidbody to keep the active vessel nearly still (it moves the planet instead). All vectors are in body-fixed axes.
    /// </remarks>
    public static class PhysicsStep
    {
        /// <summary>The pose to give the rigidbodies before the step so that the step ends at <paramref name="pose"/>.</summary>
        /// <param name="extra">What besides gravity accelerates the vessel (see <see cref="Ballistic.ExtraAcceleration"/>).</param>
        public static Snapshot Before(Snapshot pose, double dt, double mu, Vec3d omega, Vec3d extra, Vec3d kraken, bool worldTurns)
        {
            // One step back along the vessel's real path (gravity and the body's rotation included), not a straight line:
            // where it was above the surface as the planet stood then.
            var back = Ballistic.Predict(pose, pose.Ut - dt, mu, omega, extra);
            // The planet has since turned under it.
            var w = omega.Length;
            if (!worldTurns && w > 0)
            {
                var axis = omega * (1 / w);
                back.Pos = Ballistic.Rotate(back.Pos, axis, -w * dt);
                back.Vel = Ballistic.Rotate(back.Vel, axis, -w * dt);
                back.AngVel = Ballistic.Rotate(back.AngVel, axis, -w * dt);
                back.Rot = (Quatd.AxisAngle(omega, -w * dt) * back.Rot).Normalized;
            }
            back.Pos = back.Pos + kraken * dt;
            return back;
        }

        /// <summary>
        /// Where the step takes rigidbodies that stand at <paramref name="start"/> (measured before the step, against
        /// the planet as it stands at the step's end). The change of velocity over the step is left to the physics engine.
        /// </summary>
        public static Snapshot After(Snapshot start, double dt, Vec3d omega, Vec3d kraken, bool worldTurns)
        {
            var still = worldTurns ? Vec3d.Zero : omega;
            var moving = start;
            moving.Vel = start.Vel + Ballistic.Cross(still, start.Pos) - kraken;
            moving.AngVel = start.AngVel + still;
            var end = SnapshotBuffer.Extrapolate(moving, dt);
            end.Vel = start.Vel;
            end.AngVel = start.AngVel;
            return end;
        }
    }
}
