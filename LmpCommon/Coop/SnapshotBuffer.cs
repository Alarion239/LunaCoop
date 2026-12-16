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

            result = Interpolate(_items[lo], _items[hi], ut);
            kind = SampleKind.Interpolated;
            return true;
        }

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
