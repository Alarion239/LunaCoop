using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// LunaCoop: predicts where another player's ship is from its last reported state using the physics it follows:
    /// the body's gravity exactly (two-body orbit), the body's rotation exactly (states are body-fixed), plus any
    /// other steady acceleration (engines, drag, the ground) measured from the reported velocities.
    /// Unity-free so it can be unit tested.
    /// </summary>
    public static class Ballistic
    {
        /// <summary>A measured extra acceleration is trusted this far (game seconds) beyond the state it came from.</summary>
        public const double MaxExtraHorizon = 1.0;

        /// <summary>Accelerations beyond this (m/s²) are glitches, not thrust.</summary>
        public const double MaxExtraAcceleration = 200;

        public static Vec3d Cross(Vec3d a, Vec3d b) =>
            new Vec3d(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        /// <summary>Rotates <paramref name="x"/> by <paramref name="angle"/> about the unit axis <paramref name="k"/> (d/dangle = k × x).</summary>
        public static Vec3d Rotate(Vec3d x, Vec3d k, double angle)
        {
            var c = Math.Cos(angle);
            var s = Math.Sin(angle);
            return x * c + Cross(k, x) * s + k * (Vec3d.Dot(k, x) * (1 - c));
        }

        /// <summary>
        /// Two-body motion: position and velocity relative to the body's centre after <paramref name="dt"/> seconds
        /// (negative goes back), in any non-rotating axes. Universal-variable Kepler solution, any orbit shape.
        /// </summary>
        public static bool Propagate(Vec3d r0, Vec3d v0, double mu, double dt, out Vec3d r, out Vec3d v)
        {
            r = r0;
            v = v0;
            if (dt == 0) return true;
            var r0n = r0.Length;
            if (mu <= 0 || r0n < 1e-3)
            {
                r = r0 + v0 * dt;
                return true;
            }

            var sqrtMu = Math.Sqrt(mu);
            var vr0 = Vec3d.Dot(r0, v0) / r0n;
            var alpha = 2 / r0n - Vec3d.Dot(v0, v0) / mu;

            // Newton iteration on the universal anomaly.
            var chi = sqrtMu * Math.Abs(alpha) * dt;
            if (Math.Abs(alpha) < 1e-12 || Math.Abs(chi) > 1e6 || chi == 0) chi = sqrtMu * dt / r0n;
            var converged = false;
            for (var i = 0; i < 60; i++)
            {
                var chi2 = chi * chi;
                var z = alpha * chi2;
                Stumpff(z, out var c, out var s);
                var f = r0n * vr0 / sqrtMu * chi2 * c + (1 - alpha * r0n) * chi2 * chi * s + r0n * chi - sqrtMu * dt;
                var df = r0n * vr0 / sqrtMu * chi * (1 - z * s) + (1 - alpha * r0n) * chi2 * c + r0n;
                if (df == 0 || double.IsNaN(df)) break;
                var step = f / df;
                chi -= step;
                if (Math.Abs(step) <= 1e-12 * Math.Max(1, Math.Abs(chi)))
                {
                    converged = true;
                    break;
                }
            }
            if (!converged || double.IsNaN(chi)) return false;

            {
                var chi2 = chi * chi;
                var z = alpha * chi2;
                Stumpff(z, out var c, out var s);
                var lf = 1 - chi2 / r0n * c;
                var lg = dt - chi2 * chi / sqrtMu * s;
                r = r0 * lf + v0 * lg;
                var rn = r.Length;
                var fdot = sqrtMu / (rn * r0n) * (z * chi * s - chi);
                var gdot = 1 - chi2 / rn * c;
                v = r0 * fdot + v0 * gdot;
            }
            return !(double.IsNaN(r.X) || double.IsNaN(v.X));
        }

        private static void Stumpff(double z, out double c, out double s)
        {
            if (z > 1e-6)
            {
                var sz = Math.Sqrt(z);
                c = (1 - Math.Cos(sz)) / z;
                s = (sz - Math.Sin(sz)) / (sz * sz * sz);
            }
            else if (z < -1e-6)
            {
                var sz = Math.Sqrt(-z);
                c = (Math.Cosh(sz) - 1) / -z;
                s = (Math.Sinh(sz) - sz) / (sz * sz * sz);
            }
            else
            {
                c = 1.0 / 2 - z / 24 + z * z / 720;
                s = 1.0 / 6 - z / 120 + z * z / 5040;
            }
        }

        /// <summary>
        /// The state <paramref name="s"/> (body-fixed: position from the body's centre, velocity relative to the
        /// surface, attitude and spin relative to the body) moved to game time <paramref name="ut"/>.
        /// <paramref name="omega"/> is the body's rotation (rad/s) in body-fixed axes; <paramref name="extra"/> a
        /// non-gravitational acceleration in the inertial axes that match the body-fixed ones at <c>s.Ut</c>.
        /// </summary>
        /// <summary>
        /// <see cref="Predict(Snapshot,double,double,Vec3d,Vec3d)"/>, but at most <paramref name="horizon"/> seconds past
        /// the snapshot: later than that the state is held where the prediction got to (stamped with
        /// <paramref name="ut"/>). The other game's ship on the ground, or flying under power, can only be guessed
        /// a short way ahead; when its stream stalls (a hand-over, a network hiccup) it must wait there rather than
        /// let small errors in the measured forces grow into drift and spin. A coasting ship's orbit is exact and
        /// needs no horizon (pass infinity).
        /// </summary>
        public static Snapshot Predict(Snapshot s, double ut, double mu, Vec3d omega, Vec3d extra, double horizon)
        {
            if (!(ut - s.Ut > horizon)) return Predict(s, ut, mu, omega, extra);
            var held = Predict(s, s.Ut + horizon, mu, omega, extra);
            held.Ut = ut;
            return held;
        }

        public static Snapshot Predict(Snapshot s, double ut, double mu, Vec3d omega, Vec3d extra)
        {
            var dt = ut - s.Ut;
            var result = s;
            result.Ut = ut;
            if (dt == 0) return result;

            // Inertial state in axes that line up with the body at s.Ut.
            var vInertial = s.Vel + Cross(omega, s.Pos);
            if (!Propagate(s.Pos, vInertial, mu, dt, out var r, out var v))
            {
                r = s.Pos + vInertial * dt;
                v = vInertial;
            }
            var de = Math.Max(-MaxExtraHorizon, Math.Min(MaxExtraHorizon, dt));
            r = r + extra * (0.5 * de * de);
            v = v + extra * de;

            // The body has turned by omega*dt since: inertial directions turn the other way in body-fixed axes.
            var w = omega.Length;
            if (w > 0)
            {
                var axis = omega * (1 / w);
                r = Rotate(r, axis, -w * dt);
                v = Rotate(v, axis, -w * dt);
            }
            result.Pos = r;
            result.Vel = v - Cross(omega, r);

            var spin = s.AngVel.Length;
            if (spin > 1e-9)
                result.Rot = (Quatd.AxisAngle(s.AngVel, spin * dt) * s.Rot).Normalized;
            return result;
        }

        /// <summary>
        /// The non-gravitational acceleration between two states (<paramref name="older"/> before
        /// <paramref name="newer"/>), in the inertial axes matching the body-fixed ones at <c>newer.Ut</c>:
        /// what the engines (or drag, or the ground) did beyond gravity. Zero if the states are too close in time.
        /// </summary>
        public static Vec3d ExtraAcceleration(Snapshot older, Snapshot newer, double mu, Vec3d omega)
        {
            var dt = newer.Ut - older.Ut;
            if (dt < 0.02) return Vec3d.Zero;
            var coasted = Predict(older, newer.Ut, mu, omega, Vec3d.Zero);
            var a = (newer.Vel - coasted.Vel) * (1 / dt);
            // Both velocities are surface-relative at the same place to within metres: the frame terms cancel.
            var len = a.Length;
            if (double.IsNaN(len)) return Vec3d.Zero;
            return len > MaxExtraAcceleration ? a * (MaxExtraAcceleration / len) : a;
        }
    }
}
