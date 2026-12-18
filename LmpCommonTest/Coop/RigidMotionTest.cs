using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class RigidMotionTest
    {
        private static void Near(Vec3d expected, Vec3d actual, double tol, string what) =>
            Assert.IsTrue((expected - actual).Length <= tol, $"{what}: expected {expected}, got {actual}");

        private static Sym3 Box(double m, double a) => new Sym3 { XX = m * a * a / 6, YY = m * a * a / 6, ZZ = m * a * a / 6 };

        [TestMethod]
        public void ARigidVesselsMotionComesOutExactly()
        {
            var v = new Vec3d(3, -1, 2);
            var w = new Vec3d(0.2, -0.5, 0.1);
            var rm = new RigidMotion();
            var parts = new[] { new Vec3d(0, 0, 0), new Vec3d(0, 4, 0), new Vec3d(1, 2, -1), new Vec3d(-2, 1, 3) };
            var masses = new[] { 1.0, 2.5, 0.3, 4.0 };
            var com = Vec3d.Zero; double total = 0;
            for (var i = 0; i < parts.Length; i++) { com += parts[i] * masses[i]; total += masses[i]; }
            com = com * (1 / total);
            for (var i = 0; i < parts.Length; i++)
                rm.Add(masses[i], parts[i], v + RigidMotion.Cross(w, parts[i] - com), w, Box(masses[i], 0.5));

            Assert.IsTrue(rm.TrySolve(out var c, out var vel, out var ang));
            Near(com, c, 1e-9, "centre of mass");
            Near(v, vel, 1e-9, "velocity");
            Near(w, ang, 1e-9, "angular velocity");
        }

        [TestMethod]
        public void APodWobblingOnAStandingRocketDoesNotTurnTheRocket()
        {
            // A 9 t rocket standing still; its 0.8 t pod shakes at 1 rad/s (56 deg/s) under a kerbal on its ladder.
            var rm = new RigidMotion();
            rm.Add(8200, new Vec3d(0, 3, 0), Vec3d.Zero, Vec3d.Zero, new Sym3 { XX = 30000, YY = 2000, ZZ = 30000 });
            rm.Add(800, new Vec3d(0, 8, 0), Vec3d.Zero, new Vec3d(1, 0, 0), Box(800, 1.25));

            Assert.IsTrue(rm.TrySolve(out _, out var vel, out var ang));
            Near(Vec3d.Zero, vel, 1e-9, "velocity");
            Assert.IsTrue(ang.Length < 0.01, $"the rocket turns at {ang.Length * 57.3:F2} deg/s");
        }

        [TestMethod]
        public void MomentumIsKept()
        {
            var rm = new RigidMotion();
            rm.Add(2, new Vec3d(1, 0, 0), new Vec3d(4, 0, 0), Vec3d.Zero, Box(2, 0.2));
            rm.Add(6, new Vec3d(-1, 0, 0), new Vec3d(0, 2, 0), Vec3d.Zero, Box(6, 0.2));

            Assert.IsTrue(rm.TrySolve(out var c, out var vel, out _));
            Near(new Vec3d(-0.5, 0, 0), c, 1e-12, "centre of mass");
            Near(new Vec3d(1, 1.5, 0), vel, 1e-12, "velocity");
        }

        [TestMethod]
        public void ASinglePartKeepsItsOwnSpin()
        {
            var rm = new RigidMotion();
            var spin = new Vec3d(0.3, 0.1, -0.2);
            rm.Add(90, new Vec3d(5, 5, 5), new Vec3d(1, 0, 0), spin, Sym3.Rotated(new Vec3d(4, 9, 6), Quatd.AxisAngle(new Vec3d(0, 1, 0), 0.7)));

            Assert.IsTrue(rm.TrySolve(out _, out var vel, out var ang));
            Near(new Vec3d(1, 0, 0), vel, 1e-12, "velocity");
            Near(spin, ang, 1e-9, "angular velocity");
        }

        [TestMethod]
        public void TurnedInertiaIsTheSameBodySeenTurned()
        {
            var q = Quatd.AxisAngle(new Vec3d(0, 0, 1), Math.PI / 2);
            var i = Sym3.Rotated(new Vec3d(1, 2, 3), q);
            Assert.AreEqual(2, i.XX, 1e-12);
            Assert.AreEqual(1, i.YY, 1e-12);
            Assert.AreEqual(3, i.ZZ, 1e-12);
            Assert.AreEqual(0, i.XY, 1e-12);
        }
    }
}
