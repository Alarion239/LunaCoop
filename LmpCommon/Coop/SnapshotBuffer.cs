using System;
using System.Collections.Generic;

namespace LmpCommon.Coop
{
    /// <summary>
    /// One motion sample of a vessel, in the body-fixed frame of its main body
    /// (so it doesn't depend on KSP's floating origin, Krakensbane or inverse-rotation mode).
    /// </summary>
    public struct Snapshot
    {
        public double Ut;
        public Vec3d Pos;
        public Vec3d Vel;
        public Quatd Rot;
        /// <summary>Angular velocity (rad/s) in the body-fixed frame.</summary>
        public Vec3d AngVel;
    }

    public enum SampleKind
    {
        None,
        Interpolated,
        Extrapolated,
        Held
    }

    /// <summary>
    /// Time-ordered snapshot buffer for one remote vessel. Sampling between two snapshots uses a cubic Hermite
    /// curve on position (tangents from the sampled velocities) and slerp on rotation. Past the newest snapshot it
    /// extrapolates for at most <see cref="MaxExtrapolation"/> seconds, then holds.
    /// </summary>
    public sealed class SnapshotBuffer
    {
        public const double MaxExtrapolation = 0.2;
        public const int Capacity = 64;

        private readonly List<Snapshot> _items = new List<Snapshot>(Capacity);

        public int Count => _items.Count;
        public Snapshot Newest => _items[_items.Count - 1];
        public Snapshot Oldest => _items[0];

        /// <summary>The newest sample taken at or before <paramref name="ut"/> (the oldest if none is).</summary>
        public Snapshot AtOrBefore(double ut)
        {
            for (var i = _items.Count - 1; i >= 0; i--)
                if (_items[i].Ut <= ut) return _items[i];
            return _items[0];
        }

        public void Clear() => _items.Clear();

        /// <summary>Adds a snapshot keeping time order. Duplicates and samples older than everything kept are dropped.</summary>
        public bool Add(Snapshot s)
        {
            if (_items.Count > 0 && s.Ut < _items[0].Ut && _items.Count >= Capacity) return false;

            var i = _items.Count;
            while (i > 0 && _items[i - 1].Ut > s.Ut) i--;
            if (i > 0 && _items[i - 1].Ut == s.Ut) return false;

            _items.Insert(i, s);
            if (_items.Count > Capacity) _items.RemoveAt(0);
            return true;
        }

        /// <summary>Drops snapshots that can no longer be needed for sampling at or after <paramref name="ut"/>.</summary>
        public void Trim(double ut)
        {
            // Keep the last snapshot at or before ut (needed as the start of the segment).
            var keepFrom = 0;
            for (var i = 0; i < _items.Count - 1; i++)
            {
                if (_items[i + 1].Ut <= ut) keepFrom = i + 1;
                else break;
            }
            if (keepFrom > 0) _items.RemoveRange(0, keepFrom);
        }

        public bool TrySample(double ut, out Snapshot result, out SampleKind kind)
        {
            result = default(Snapshot);
            kind = SampleKind.None;
            if (_items.Count == 0) return false;

            if (ut < _items[0].Ut)
            {
                // Before everything we have (e.g. right after a stream starts): extrapolate backwards from the oldest.
                result = Extrapolate(_items[0], Math.Max(-MaxExtrapolation, ut - _items[0].Ut));
                result.Ut = ut;
                kind = SampleKind.Extrapolated;
                return true;
            }

            if (ut == _items[0].Ut && _items.Count == 1)
            {
                result = _items[0];
                kind = SampleKind.Interpolated;
                return true;
            }

            var newest = _items[_items.Count - 1];
            if (ut >= newest.Ut)
            {
                var dt = ut - newest.Ut;
                if (dt <= MaxExtrapolation)
                {
                    result = Extrapolate(newest, dt);
                    kind = SampleKind.Extrapolated;
                }
                else
                {
                    result = Extrapolate(newest, MaxExtrapolation);
                    kind = SampleKind.Held;
                }
                result.Ut = ut;
                return true;
            }

            // Find the segment [a, b] containing ut.
            var hi = _items.Count - 1;
            var lo = 0;
            while (hi - lo > 1)
            {
                var mid = (lo + hi) / 2;
                if (_items[mid].Ut <= ut) lo = mid;
                else hi = mid;
            }

            var a = _items[lo];
            var b = _items[hi];
            a.Vel = PathVelocity(lo);
            b.Vel = PathVelocity(hi);
            result = Interpolate(a, b, ut);
            kind = SampleKind.Interpolated;
            return true;
        }

        /// <summary>Samples further apart than this are not used together to estimate a velocity.</summary>
        public const double MaxTangentSpan = 0.3;

        /// <summary>
        /// Velocity at sample <paramref name="i"/> taken from the positions around it (derivative of the quadratic
        /// through three neighbouring samples), which is exact under constant acceleration. The velocity a sample
        /// reports is that of one part of a vessel that flexes, so it wobbles; positions do not.
        /// </summary>
        public Vec3d PathVelocity(int i)
        {
            var n = _items.Count;
            if (n < 3) return _items[i].Vel;
            var j = Math.Max(0, Math.Min(n - 3, i - 1));
            var p0 = _items[j];
            var p1 = _items[j + 1];
            var p2 = _items[j + 2];
            double t0 = p0.Ut, t1 = p1.Ut, t2 = p2.Ut;
            if (t2 - t0 > MaxTangentSpan || t1 - t0 < 1e-6 || t2 - t1 < 1e-6) return _items[i].Vel;
            var t = _items[i].Ut;
            var c0 = (2 * t - t1 - t2) / ((t0 - t1) * (t0 - t2));
            var c1 = (2 * t - t0 - t2) / ((t1 - t0) * (t1 - t2));
            var c2 = (2 * t - t0 - t1) / ((t2 - t0) * (t2 - t1));
            return p0.Pos * c0 + p1.Pos * c1 + p2.Pos * c2;
        }

        /// <summary>Default lookback used to estimate velocity and acceleration for prediction.</summary>
        public const double DefaultPredictionWindow = 0.1;
        /// <summary>
        /// Largest acceleration (m/s^2, about 8 g) used to project a pose forward. Real flight stays below it; bounces
        /// and collisions briefly exceed it by far, and projecting those would fling the replica.
        /// </summary>
        public const double MaxPredictedAcceleration = 80;
        /// <summary>Game seconds a pose may be projected ahead.</summary>
        public const double MaxProjection = 0.6;

        /// <summary>
        /// Pose at <paramref name="now"/>, predicted from the buffered path at <paramref name="sampleUt"/> (normally
        /// now minus the playback delay). Velocity and acceleration come from the interpolated path over
        /// <paramref name="window"/>-second steps rather than from the reported velocity of a single sample, so a
        /// flexing vessel's wobble is not amplified by the projection; constant acceleration is predicted exactly.
        /// </summary>
        public bool TryPredict(double sampleUt, double now, double window, out Snapshot pose, out SampleKind kind)
        {
            pose = default(Snapshot);
            kind = SampleKind.None;
            if (_items.Count == 0) return false;

            // Predict from the playback point, or from the newest sample if the stream has paused (e.g. while the
            // controls change hands): either way using the motion of the path, not one sample's reported velocity.
            var newest = Newest;
            // Never anchor before the first sample (a new stream with a large delay estimate, e.g. a stage that just
            // separated): extrapolating back and then forward again would double-count any clamping.
            var anchor = Math.Max(_items[0].Ut, Math.Min(sampleUt, newest.Ut));
            var w = Math.Min(window, (anchor - _items[0].Ut) / 2);
            if (sampleUt > newest.Ut)
                kind = sampleUt - newest.Ut <= MaxExtrapolation ? SampleKind.Extrapolated : SampleKind.Held;
            else
                kind = sampleUt < _items[0].Ut ? SampleKind.Extrapolated : SampleKind.Interpolated;

            if (_items.Count < 3 || w < 0.02)
            {
                TrySample(anchor, out var s, out _);
                pose = Extrapolate(s, Math.Max(0, Math.Min(MaxProjection, now - anchor)));
                pose.Ut = now;
                return true;
            }

            TrySample(anchor, out var s0, out _);
            TrySample(anchor - w, out var s1, out _);
            TrySample(anchor - 2 * w, out var s2, out _);
            var inv = 1 / w;
            var v1 = (s0.Pos - s1.Pos) * inv;
            var v2 = (s1.Pos - s2.Pos) * inv;
            var a = (v1 - v2) * inv;
            Vec3d vAtAnchor;
            if (anchor - 3 * w >= _items[0].Ut)
            {
                // Erratic motion (a ragdolling kerbal, a bouncing landing leg) shows as an acceleration that changes
                // sign from one step to the next. Use only what consecutive estimates agree on (steady thrust passes
                // unchanged), and take the velocity over the longer span plus that acceleration: exact for constant
                // acceleration, small for back-and-forth motion.
                TrySample(anchor - 3 * w, out var s3, out _);
                var v3 = (s2.Pos - s3.Pos) * inv;
                a = MinMod(a, (v2 - v3) * inv);
                if (anchor - 4 * w >= _items[0].Ut)
                {
                    TrySample(anchor - 4 * w, out var s4, out _);
                    a = MinMod(a, (v3 - (s3.Pos - s4.Pos) * inv) * inv);
                }
                vAtAnchor = (s0.Pos - s3.Pos) * (inv / 3) + a * (1.5 * w);
            }
            else
            {
                vAtAnchor = v1 + a * (w / 2);
            }
            a = CapAcceleration(a);
            var d = Math.Max(0, Math.Min(MaxProjection, now - anchor));

            var spin = Quatd.AngularVelocity(s1.Rot, s0.Rot, w);
            var spinRate = spin.Length;
            pose = new Snapshot
            {
                Ut = now,
                Pos = s0.Pos + vAtAnchor * d + a * (0.5 * d * d),
                Vel = vAtAnchor + a * d,
                Rot = spinRate > 1e-9 ? (Quatd.AxisAngle(spin, spinRate * d) * s0.Rot).Normalized : s0.Rot,
                AngVel = spin
            };
            return true;
        }

        private static Vec3d CapAcceleration(Vec3d a)
        {
            var len = a.Length;
            return len > MaxPredictedAcceleration ? a * (MaxPredictedAcceleration / len) : a;
        }

        /// <summary>Per axis: zero where the two disagree in sign, otherwise the one smaller in magnitude.</summary>
        private static Vec3d MinMod(Vec3d a, Vec3d b) => new Vec3d(MinMod(a.X, b.X), MinMod(a.Y, b.Y), MinMod(a.Z, b.Z));

        private static double MinMod(double a, double b) =>
            a * b <= 0 ? 0 : (Math.Abs(a) < Math.Abs(b) ? a : b);

        public static Snapshot Extrapolate(Snapshot s, double dt)
        {
            var r = s;
            r.Ut = s.Ut + dt;
            r.Pos = s.Pos + s.Vel * dt;
            var w = s.AngVel.Length;
            if (w > 1e-9)
            {
                // Angular velocity is expressed in the body-fixed (world-like) frame: apply on the left.
                r.Rot = (Quatd.AxisAngle(s.AngVel, w * dt) * s.Rot).Normalized;
            }
            return r;
        }

        public static Snapshot Interpolate(Snapshot a, Snapshot b, double ut)
        {
            var h = b.Ut - a.Ut;
            if (h <= 1e-9) return b;
            var t = (ut - a.Ut) / h;
            var t2 = t * t;
            var t3 = t2 * t;

            // Cubic Hermite basis.
            var h00 = 2 * t3 - 3 * t2 + 1;
            var h10 = t3 - 2 * t2 + t;
            var h01 = -2 * t3 + 3 * t2;
            var h11 = t3 - t2;

            // Derivative of the basis (for a velocity consistent with the curve).
            var d00 = (6 * t2 - 6 * t) / h;
            var d10 = 3 * t2 - 4 * t + 1;
            var d01 = (-6 * t2 + 6 * t) / h;
            var d11 = 3 * t2 - 2 * t;

            var r = new Snapshot
            {
                Ut = ut,
                Pos = a.Pos * h00 + a.Vel * (h10 * h) + b.Pos * h01 + b.Vel * (h11 * h),
                Vel = a.Pos * d00 + a.Vel * d10 + b.Pos * d01 + b.Vel * d11,
                Rot = Quatd.Slerp(a.Rot, b.Rot, t),
                AngVel = Vec3d.Lerp(a.AngVel, b.AngVel, t)
            };
            return r;
        }
    }
}
