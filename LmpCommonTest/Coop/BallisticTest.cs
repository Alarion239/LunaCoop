using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class BallisticTest
    {
        private const double KerbinMu = 3.5316e12;
        private static readonly Vec3d KerbinSpin = new Vec3d(0, 2 * Math.PI / 21549.425, 0);

        /// <summary>Reference: fine RK4 integration of two-body motion with an optional constant extra acceleration.</summary>
        private static void Rk4(Vec3d r0, Vec3d v0, double mu, Vec3d extra, double dt, out Vec3d r, out Vec3d v)
        {
            var n = Math.Max(1, (int)Math.Ceiling(Math.Abs(dt) / 0.001));
            var h = dt / n;
            r = r0;
            v = v0;
            Vec3d Acc(Vec3d p) => p * (-mu / Math.Pow(p.Length, 3)) + extra;
            for (var i = 0; i < n; i++)
            {
                var k1r = v; var k1v = Acc(r);
                var k2r = v + k1v * (h / 2); var k2v = Acc(r + k1r * (h / 2));
                var k3r = v + k2v * (h / 2); var k3v = Acc(r + k2r * (h / 2));
                var k4r = v + k3v * h; var k4v = Acc(r + k3r * h);
                r = r + (k1r + k2r * 2 + k3r * 2 + k4r) * (h / 6);
                v = v + (k1v + k2v * 2 + k3v * 2 + k4v) * (h / 6);
            }
        }

        [DataTestMethod]
        [DataRow(4.0e6, 1281.5, 1155.7, 0.15)]   // tonight's Minmus transfer, 150 ms ahead
        [DataRow(4.0e6, 1281.5, 1155.7, -0.15)]  // and back
        [DataRow(4.0e6, 1281.5, 1155.7, 30.0)]
        [DataRow(700000, 2300, 0, 0.02)]         // low orbit, one physics step
        [DataRow(700000, 2300, 0, 120.0)]
        [DataRow(700000, 4000, 300, 20.0)]       // escaping (hyperbolic)
        public void PropagateMatchesIntegration(double radius, double tangential, double radial, double dt)
        {
            var r0 = new Vec3d(radius, 1000, -2000);
            var v0 = new Vec3d(radial, 50, tangential);
            Assert.IsTrue(Ballistic.Propagate(r0, v0, KerbinMu, dt, out var r, out var v));
            Rk4(r0, v0, KerbinMu, Vec3d.Zero, dt, out var rr, out var rv);
            Assert.AreEqual(0, (r - rr).Length, 1e-4 + 1e-9 * Math.Abs(dt) * radius, $"position after {dt} s");
            Assert.AreEqual(0, (v - rv).Length, 1e-6 + 1e-9 * Math.Abs(dt) * 1000, $"velocity after {dt} s");
        }

        [TestMethod]
        public void InertiallyStillPointTurnsBackwardsInBodyAxes()
        {
            // No gravity, not moving in space: seen from the turning body it goes round the other way.
            var x = new Vec3d(5e6, 0, 0);
            var s = new Snapshot { Ut = 100, Pos = x, Vel = -Ballistic.Cross(KerbinSpin, x), Rot = Quatd.Identity };
            var p = Ballistic.Predict(s, 160, 0, KerbinSpin, Vec3d.Zero);
            var expected = Ballistic.Rotate(x, new Vec3d(0, 1, 0), -KerbinSpin.Length * 60);
            Assert.AreEqual(0, (p.Pos - expected).Length, 1e-6);
            Assert.AreEqual(0, (p.Vel + Ballistic.Cross(KerbinSpin, p.Pos)).Length, 1e-9);
        }

        [TestMethod]
        public void SurfacePointStaysPutWhenHeldUp()
        {
            // A ship standing on the ground: the ground pushes up exactly against gravity and the turning frame.
            var x = new Vec3d(600000, 0, 0);
            var s = new Snapshot { Ut = 0, Pos = x, Vel = Vec3d.Zero, Rot = Quatd.Identity };
            var hold = x * (KerbinMu / Math.Pow(x.Length, 3)) + Ballistic.Cross(KerbinSpin, Ballistic.Cross(KerbinSpin, x));
            var p = Ballistic.Predict(s, 0.2, KerbinMu, KerbinSpin, hold);
            Assert.AreEqual(0, (p.Pos - x).Length, 1e-3);
            Assert.AreEqual(0, p.Vel.Length, 1e-2);
        }

        [TestMethod]
        public void PredictRoundTrips()
        {
            var s = new Snapshot { Ut = 10, Pos = new Vec3d(4e6, 2e5, 1e5), Vel = new Vec3d(1100, 30, 600), Rot = Quatd.Identity, AngVel = new Vec3d(0.01, 0.2, 0) };
            var there = Ballistic.Predict(s, 10.3, KerbinMu, KerbinSpin, Vec3d.Zero);
            var back = Ballistic.Predict(there, 10, KerbinMu, KerbinSpin, Vec3d.Zero);
            Assert.AreEqual(0, (back.Pos - s.Pos).Length, 1e-5);
            Assert.AreEqual(0, (back.Vel - s.Vel).Length, 1e-7);
            Assert.AreEqual(1, Math.Abs(Quatd.Dot(back.Rot, s.Rot)), 1e-9);
        }

        [TestMethod]
        public void CoastingHasNoExtraAcceleration()
        {
            var s = new Snapshot { Ut = 0, Pos = new Vec3d(4e6, 0, 0), Vel = new Vec3d(1100, 0, 600), Rot = Quatd.Identity };
            var later = Ballistic.Predict(s, 0.1, KerbinMu, KerbinSpin, Vec3d.Zero);
            Assert.AreEqual(0, Ballistic.ExtraAcceleration(s, later, KerbinMu, KerbinSpin).Length, 1e-6);
        }

        [TestMethod]
        public void MeasuresEngineThrustAndPredictsWithIt()
        {
            // Full throttle, 12 m/s² along the flight path, sampled 100 ms apart; predict 150 ms past the newest.
            var thrust = new Vec3d(0, 0, 12);
            var s0 = new Snapshot { Ut = 0, Pos = new Vec3d(4e6, 0, 0), Vel = new Vec3d(1100, 0, 600), Rot = Quatd.Identity };
            var s1 = Ballistic.Predict(s0, 0.1, KerbinMu, KerbinSpin, thrust);
            var measured = Ballistic.ExtraAcceleration(s0, s1, KerbinMu, KerbinSpin);
            Assert.AreEqual(0, (measured - thrust).Length, 0.01);

            var predicted = Ballistic.Predict(s1, 0.25, KerbinMu, KerbinSpin, measured);
            var truth = Ballistic.Predict(s0, 0.25, KerbinMu, KerbinSpin, thrust);
            Assert.AreEqual(0, (predicted.Pos - truth.Pos).Length, 0.01);
            Assert.AreEqual(0, (predicted.Vel - truth.Vel).Length, 0.01);
        }

        [TestMethod]
        public void PredictionIsContinuousInTime()
        {
            // No steps from one frame to the next: positions 10 ms apart differ by about speed * 10 ms.
            var s = new Snapshot { Ut = 0, Pos = new Vec3d(4e6, 1e5, 0), Vel = new Vec3d(1100, 0, 600), Rot = Quatd.Identity };
            var prev = Ballistic.Predict(s, 0, KerbinMu, KerbinSpin, new Vec3d(0, 0, 5));
            for (var t = 0.01; t < 1.5; t += 0.01)
            {
                var p = Ballistic.Predict(s, t, KerbinMu, KerbinSpin, new Vec3d(0, 0, 5));
                var step = (p.Pos - prev.Pos).Length;
                Assert.AreEqual(p.Vel.Length * 0.01, step, 0.05, $"at {t:F2} s");
                prev = p;
            }
        }
    
        private static Snapshot Landed(out Vec3d support)
        {
            var x = new Vec3d(600000, 0, 0);
            support = x * (KerbinMu / Math.Pow(x.Length, 3)) + Ballistic.Cross(KerbinSpin, Ballistic.Cross(KerbinSpin, x));
            return new Snapshot { Ut = 0, Pos = x, Vel = Vec3d.Zero, Rot = Quatd.Identity, AngVel = new Vec3d(0, 0, 0.05) };
        }

        [TestMethod]
        public void AStalledShipOnTheGroundWaitsAtTheHorizon()
        {
            // The measured ground support is 1% off (noise in two velocity samples): fine for a fraction of a
            // second, not for a stall of several.
            var s = Landed(out var support);
            var measured = support * 1.01;
            var atHorizon = Ballistic.Predict(s, 0.5, KerbinMu, KerbinSpin, measured, 0.5);
            var stalled = Ballistic.Predict(s, 5.0, KerbinMu, KerbinSpin, measured, 0.5);
            Assert.AreEqual(5.0, stalled.Ut, 1e-12);
            Assert.AreEqual(0, (stalled.Pos - atHorizon.Pos).Length, 1e-9, "held where the prediction stopped");
            Assert.AreEqual(0, Quatd.AngleDeg(stalled.Rot, atHorizon.Rot), 1e-6, "attitude held too");
            Assert.AreEqual(0.05 * 0.5 * 180 / Math.PI, Quatd.AngleDeg(s.Rot, stalled.Rot), 1e-3, "turned for the horizon only");
            Assert.IsTrue((stalled.Pos - s.Pos).Length < 0.02, $"drift {(stalled.Pos - s.Pos).Length} m");

            // Without the horizon the error grows, and after a second the support runs out and it falls.
            var unlimited = Ballistic.Predict(s, 5.0, KerbinMu, KerbinSpin, measured);
            Assert.IsTrue((unlimited.Pos - s.Pos).Length > 1, $"unlimited drift {(unlimited.Pos - s.Pos).Length} m");
        }

        [TestMethod]
        public void WithinTheHorizonOrWithoutOneItIsThePlainPrediction()
        {
            var s = Landed(out var support);
            var plain = Ballistic.Predict(s, 0.3, KerbinMu, KerbinSpin, support);
            var limited = Ballistic.Predict(s, 0.3, KerbinMu, KerbinSpin, support, 0.5);
            Assert.AreEqual(0, (plain.Pos - limited.Pos).Length, 1e-12);

            var orbit = new Snapshot { Ut = 0, Pos = new Vec3d(700000, 0, 0), Vel = new Vec3d(0, 0, 2246), Rot = Quatd.Identity };
            var far = Ballistic.Predict(orbit, 600, KerbinMu, KerbinSpin, Vec3d.Zero);
            var unlimited = Ballistic.Predict(orbit, 600, KerbinMu, KerbinSpin, Vec3d.Zero, double.PositiveInfinity);
            Assert.AreEqual(0, (far.Pos - unlimited.Pos).Length, 1e-9);
        }

        [TestMethod]
        public void TheHorizonDoesNotLimitLookingBack()
        {
            // The step back before each physics step goes the other way and must not be held.
            var s = Landed(out var support);
            s.Vel = new Vec3d(0, 3, 0);
            var back = Ballistic.Predict(s, -0.02, KerbinMu, KerbinSpin, support, 0.5);
            Assert.AreEqual(-0.02, back.Ut, 1e-12);
            Assert.AreEqual(-0.06, (back.Pos - s.Pos).Y, 1e-3);
        }
    }
}
