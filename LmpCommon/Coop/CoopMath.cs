using System;

namespace LmpCommon.Coop
{
    /// <summary>Minimal double-precision vector (Unity-free so it can be unit tested).</summary>
    public struct Vec3d
    {
        public double X, Y, Z;

        public Vec3d(double x, double y, double z) { X = x; Y = y; Z = z; }

        public static readonly Vec3d Zero = new Vec3d(0, 0, 0);

        public static Vec3d operator +(Vec3d a, Vec3d b) => new Vec3d(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3d operator -(Vec3d a, Vec3d b) => new Vec3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3d operator *(Vec3d a, double s) => new Vec3d(a.X * s, a.Y * s, a.Z * s);
        public static Vec3d operator *(double s, Vec3d a) => a * s;
        public static Vec3d operator -(Vec3d a) => new Vec3d(-a.X, -a.Y, -a.Z);

        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static Vec3d Lerp(Vec3d a, Vec3d b, double t) => a + (b - a) * t;
        public static double Distance(Vec3d a, Vec3d b) => (a - b).Length;

        public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3})";
    }

    /// <summary>Minimal double-precision quaternion (x, y, z, w) with Unity's conventions.</summary>
    public struct Quatd
    {
        public double X, Y, Z, W;

        public Quatd(double x, double y, double z, double w) { X = x; Y = y; Z = z; W = w; }

        public static readonly Quatd Identity = new Quatd(0, 0, 0, 1);

        public static double Dot(Quatd a, Quatd b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public Quatd Normalized
        {
            get
            {
                var n = Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
                return n < 1e-12 ? Identity : new Quatd(X / n, Y / n, Z / n, W / n);
            }
        }

        public static Quatd operator *(Quatd a, Quatd b)
        {
            return new Quatd(
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y + a.Y * b.W + a.Z * b.X - a.X * b.Z,
                a.W * b.Z + a.Z * b.W + a.X * b.Y - a.Y * b.X,
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
        }

        /// <summary>Rotation of <paramref name="angle"/> radians around unit <paramref name="axis"/>.</summary>
        public static Quatd AxisAngle(Vec3d axis, double angle)
        {
            var len = axis.Length;
            if (len < 1e-12) return Identity;
            var s = Math.Sin(angle / 2) / len;
            return new Quatd(axis.X * s, axis.Y * s, axis.Z * s, Math.Cos(angle / 2));
        }

        /// <summary>Spherical interpolation along the shortest path.</summary>
        public static Quatd Slerp(Quatd a, Quatd b, double t)
        {
            var dot = Dot(a, b);
            if (dot < 0)
            {
                b = new Quatd(-b.X, -b.Y, -b.Z, -b.W);
                dot = -dot;
            }

            if (dot > 0.9995)
            {
                return new Quatd(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t).Normalized;
            }

            var theta0 = Math.Acos(dot);
            var theta = theta0 * t;
            var sinTheta0 = Math.Sin(theta0);
            var s0 = Math.Cos(theta) - dot * Math.Sin(theta) / sinTheta0;
            var s1 = Math.Sin(theta) / sinTheta0;
            return new Quatd(a.X * s0 + b.X * s1, a.Y * s0 + b.Y * s1, a.Z * s0 + b.Z * s1, a.W * s0 + b.W * s1).Normalized;
        }

        public Quatd Conjugate => new Quatd(-X, -Y, -Z, W);

        /// <summary>The vector <paramref name="v"/> turned by this (unit) rotation: q v q*.</summary>
        public Vec3d Rotate(Vec3d v)
        {
            var r = this * new Quatd(v.X, v.Y, v.Z, 0) * Conjugate;
            return new Vec3d(r.X, r.Y, r.Z);
        }

        /// <summary>
        /// Average angular velocity (rad/s, world frame, applied on the left like <see cref="AxisAngle"/>) that turns
        /// <paramref name="from"/> into <paramref name="to"/> in <paramref name="dt"/> seconds.
        /// </summary>
        public static Vec3d AngularVelocity(Quatd from, Quatd to, double dt)
        {
            if (dt <= 0) return Vec3d.Zero;
            var d = (to.Normalized * from.Normalized.Conjugate).Normalized;
            if (d.W < 0) d = new Quatd(-d.X, -d.Y, -d.Z, -d.W);
            var sinHalf = Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
            if (sinHalf < 1e-12) return Vec3d.Zero;
            var angle = 2 * Math.Atan2(sinHalf, d.W);
            var k = angle / (sinHalf * dt);
            return new Vec3d(d.X * k, d.Y * k, d.Z * k);
        }

        /// <summary>Angle between two rotations in degrees.</summary>
        public static double AngleDeg(Quatd a, Quatd b)
        {
            var dot = Math.Min(1, Math.Abs(Dot(a.Normalized, b.Normalized)));
            return 2 * Math.Acos(dot) * 180 / Math.PI;
        }
    }
}
