using System;
using System.Collections.Generic;

namespace LmpCommon.Coop
{
    /// <summary>Symmetric 3x3 matrix (an inertia tensor), double precision.</summary>
    public struct Sym3
    {
        public double XX, YY, ZZ, XY, XZ, YZ;

        public static Sym3 operator +(Sym3 a, Sym3 b) => new Sym3
        {
            XX = a.XX + b.XX, YY = a.YY + b.YY, ZZ = a.ZZ + b.ZZ,
            XY = a.XY + b.XY, XZ = a.XZ + b.XZ, YZ = a.YZ + b.YZ
        };

        public Vec3d Times(Vec3d v) => new Vec3d(
            XX * v.X + XY * v.Y + XZ * v.Z,
            XY * v.X + YY * v.Y + YZ * v.Z,
            XZ * v.X + YZ * v.Y + ZZ * v.Z);

        /// <summary>A body's principal moments <paramref name="diag"/>, turned by <paramref name="rot"/>: R D Rᵀ.</summary>
        public static Sym3 Rotated(Vec3d diag, Quatd rot)
        {
            var q = rot.Normalized;
            // Columns of the rotation matrix: the body's principal axes in world space.
            var ax = q.Rotate(new Vec3d(1, 0, 0));
            var ay = q.Rotate(new Vec3d(0, 1, 0));
            var az = q.Rotate(new Vec3d(0, 0, 1));
            Sym3 Outer(Vec3d a, double s) => new Sym3
            {
                XX = s * a.X * a.X, YY = s * a.Y * a.Y, ZZ = s * a.Z * a.Z,
                XY = s * a.X * a.Y, XZ = s * a.X * a.Z, YZ = s * a.Y * a.Z
            };
            return Outer(ax, diag.X) + Outer(ay, diag.Y) + Outer(az, diag.Z);
        }

        /// <summary>A point mass <paramref name="m"/> at offset <paramref name="d"/>: m (|d|² E − d dᵀ).</summary>
        public static Sym3 PointMass(double m, Vec3d d)
        {
            var dd = Vec3d.Dot(d, d);
            return new Sym3
            {
                XX = m * (dd - d.X * d.X), YY = m * (dd - d.Y * d.Y), ZZ = m * (dd - d.Z * d.Z),
                XY = -m * d.X * d.Y, XZ = -m * d.X * d.Z, YZ = -m * d.Y * d.Z
            };
        }

        public bool TrySolve(Vec3d b, out Vec3d x)
        {
            // Cramer's rule on the symmetric matrix.
            var c00 = YY * ZZ - YZ * YZ;
            var c01 = XZ * YZ - XY * ZZ;
            var c02 = XY * YZ - XZ * YY;
            var det = XX * c00 + XY * c01 + XZ * c02;
            var scale = Math.Max(Math.Abs(XX), Math.Max(Math.Abs(YY), Math.Abs(ZZ)));
            if (scale <= 0 || Math.Abs(det) <= 1e-12 * scale * scale * scale)
            {
                x = Vec3d.Zero;
                return false;
            }
            var c11 = XX * ZZ - XZ * XZ;
            var c12 = XY * XZ - XX * YZ;
            var c22 = XX * YY - XY * XY;
            x = new Vec3d(
                (c00 * b.X + c01 * b.Y + c02 * b.Z) / det,
                (c01 * b.X + c11 * b.Y + c12 * b.Z) / det,
                (c02 * b.X + c12 * b.Y + c22 * b.Z) / det);
            return true;
        }
    }

    /// <summary>
    /// LunaCoop: the motion of a vessel as one rigid body, from the motion of its parts. A vessel is a set of
    /// rigid bodies held by springy joints; any single part also wobbles against the rest (a kerbal holding the
    /// pod's ladder shakes the pod at tens of degrees per second while the rocket stands still). The motion that
    /// carries over to another game is the vessel's own: its centre of mass moves with the total momentum over the
    /// total mass, and it turns with the total angular momentum about that centre over the total inertia. Parts
    /// wobbling against each other cancel out; a rigid vessel's motion comes out exactly.
    /// </summary>
    public sealed class RigidMotion
    {
        private struct Body
        {
            public double Mass;
            public Vec3d Com, Vel, AngVel;
            public Sym3 Inertia;
        }

        private readonly List<Body> _bodies = new List<Body>();

        public int Count => _bodies.Count;

        public void Clear() => _bodies.Clear();

        /// <param name="mass">The body's mass.</param>
        /// <param name="com">Its centre of mass.</param>
        /// <param name="vel">The velocity of its centre of mass.</param>
        /// <param name="angVel">Its angular velocity.</param>
        /// <param name="inertia">Its inertia tensor about its centre of mass, in the same frame.</param>
        public void Add(double mass, Vec3d com, Vec3d vel, Vec3d angVel, Sym3 inertia)
        {
            if (!(mass > 0)) return;
            _bodies.Add(new Body { Mass = mass, Com = com, Vel = vel, AngVel = angVel, Inertia = inertia });
        }

        /// <summary>The whole's centre of mass, its velocity and its angular velocity.</summary>
        public bool TrySolve(out Vec3d com, out Vec3d vel, out Vec3d angVel)
        {
            com = vel = angVel = Vec3d.Zero;
            if (_bodies.Count == 0) return false;

            // Offsets from the first body keep the sums small whatever the world coordinates are.
            var origin = _bodies[0].Com;
            double mass = 0;
            var moment = Vec3d.Zero;
            var momentum = Vec3d.Zero;
            foreach (var b in _bodies)
            {
                mass += b.Mass;
                moment += (b.Com - origin) * b.Mass;
                momentum += b.Vel * b.Mass;
            }
            var centre = moment * (1.0 / mass);
            vel = momentum * (1.0 / mass);
            com = origin + centre;

            var inertia = new Sym3();
            var spin = Vec3d.Zero;
            foreach (var b in _bodies)
            {
                var d = b.Com - origin - centre;
                inertia = inertia + b.Inertia + Sym3.PointMass(b.Mass, d);
                spin += Cross(d, b.Vel - vel) * b.Mass + b.Inertia.Times(b.AngVel);
            }

            if (inertia.TrySolve(spin, out angVel)) return true;
            // No inertia to speak of (point masses on one line): only the bodies' own spin is known.
            angVel = _bodies.Count == 1 ? _bodies[0].AngVel : Vec3d.Zero;
            return true;
        }

        public static Vec3d Cross(Vec3d a, Vec3d b) =>
            new Vec3d(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    }
}
