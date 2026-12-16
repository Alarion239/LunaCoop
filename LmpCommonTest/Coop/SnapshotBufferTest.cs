using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class SnapshotBufferTest
    {
        private static Snapshot Linear(double ut, Vec3d p0, Vec3d v)
        {
            return new Snapshot { Ut = ut, Pos = p0 + v * ut, Vel = v, Rot = Quatd.Identity };
        }

        // Circular orbit-like motion: radius r, angular speed w, in the XY plane.
        private static Snapshot Circle(double ut, double r, double w)
        {
            return new Snapshot
            {
                Ut = ut,
                Pos = new Vec3d(r * Math.Cos(w * ut), r * Math.Sin(w * ut), 0),
                Vel = new Vec3d(-r * w * Math.Sin(w * ut), r * w * Math.Cos(w * ut), 0),
                Rot = Quatd.AxisAngle(new Vec3d(0, 0, 1), w * ut)
            };
        }

        [TestMethod]
        public void SamplingBeforeOldestIsExtrapolationNotAFrozenFirstSample()
        {
            var b = new SnapshotBuffer();
            var v = new Vec3d(200, 0, 0);
            b.Add(Linear(1.0, Vec3d.Zero, v));
            b.Add(Linear(1.04, Vec3d.Zero, v));
            Assert.IsTrue(b.TrySample(0.95, out var s, out var kind));
            Assert.AreEqual(SampleKind.Extrapolated, kind);
            Assert.AreEqual(190.0, s.Pos.X, 1e-9);
        }

        [TestMethod]
        public void PredictForANewStreamWithALargeDelayLandsAtNow()
        {
            // A stage that just separated: one or two samples, and a delay estimate that puts the playback point
            // well before the first sample (the separation frame was a hitch). The prediction must still land where
            // the stage is now, not ahead of it.
            var v = new Vec3d(240, 0, 0);
            for (var n = 1; n <= 3; n++)
            {
                foreach (var delay in new[] { 0.15, 0.3, 0.52, 0.8 })
                {
                    var b = new SnapshotBuffer();
                    var now = 10.0;
                    var first = now - 0.179;
                    for (var i = 0; i < n; i++)
                        b.Add(Linear(first + i * 0.04, Vec3d.Zero, v));
                    Assert.IsTrue(b.TryPredict(now - delay, now, SnapshotBuffer.DefaultPredictionWindow, out var p, out _));
                    Assert.AreEqual(v.X * now, p.Pos.X, 0.5, $"samples={n} delay={delay}");
                }
            }
        }

        private static Snapshot Accel(double ut, Vec3d a, Vec3d v0)
        {
            return new Snapshot { Ut = ut, Pos = v0 * ut + a * (0.5 * ut * ut), Vel = v0 + a * ut, Rot = Quatd.Identity };
        }

        [TestMethod]
        public void SmootherDoesNotLagSteadyAcceleration()
        {
            var a = new Vec3d(5, -9.8, 30);
            var v0 = new Vec3d(150, 10, 0);
            var shown = Accel(0, a, v0);
            for (var i = 1; i <= 100; i++)
            {
                shown = PoseSmoother.Step(shown, Accel(i * 0.02, a, v0));
                Assert.AreEqual(0, Vec3d.Distance(shown.Pos, Accel(i * 0.02, a, v0).Pos), 1e-6);
            }
        }

        [TestMethod]
        public void SmootherGlidesOverAJumpInThePrediction()
        {
            var v = new Vec3d(200, 0, 0);
            var shown = Linear(0, Vec3d.Zero, v);
            var offset = new Vec3d(0, 5, 0);
            var worstStep = 0.0;
            var prev = shown.Pos;
            for (var i = 1; i <= 50; i++)
            {
                var t = i * 0.02;
                var target = Linear(t, Vec3d.Zero, v);
                target.Pos = target.Pos + offset; // the prediction suddenly moved 5 m sideways
                shown = PoseSmoother.Step(shown, target);
                worstStep = Math.Max(worstStep, Vec3d.Distance(shown.Pos - prev, v * 0.02));
                prev = shown.Pos;
            }
            Assert.IsTrue(worstStep < 1.0, $"worst frame step {worstStep} m");
            Assert.AreEqual(0, Vec3d.Distance(shown.Pos, Linear(1.0, Vec3d.Zero, v).Pos + offset), 0.01);
        }

        [TestMethod]
        public void SmootherJumpsOverHugeGaps()
        {
            var shown = Linear(0, Vec3d.Zero, new Vec3d(10, 0, 0));
            var target = Linear(0.02, new Vec3d(500, 0, 0), new Vec3d(10, 0, 0));
            Assert.AreEqual(0, Vec3d.Distance(PoseSmoother.Step(shown, target).Pos, target.Pos), 1e-9);
        }

        [TestMethod]
        public void PredictDoesNotFlingAShakingVessel()
        {
            // A ragdolling kerbal: drifting at 1 m/s while shaking +-0.3 m at 4 Hz (up to ~190 m/s^2).
            Snapshot Shake(double t) => new Snapshot
            {
                Ut = t,
                Pos = new Vec3d(t, 0.3 * Math.Sin(2 * Math.PI * 4 * t), 0),
                Rot = Quatd.Identity
            };
            var b = new SnapshotBuffer();
            for (var i = 0; i <= 75; i++) b.Add(Shake(i * 0.04));
            var worst = 0.0;
            for (var t = 1.0; t < 2.8; t += 0.02)
            {
                Assert.IsTrue(b.TryPredict(t, t + 0.2, 0.1, out var p, out _));
                worst = Math.Max(worst, (p.Pos - Shake(t + 0.2).Pos).Length);
            }
            Assert.IsTrue(worst < 0.7, $"worst {worst}");
        }

        [TestMethod]
        public void PredictCapsAcceleration()
        {
            // A bounce (ragdolling kerbal, a collision) looks like hundreds of m/s^2 for a moment; projecting that
            // forward would fling the replica. The acceleration used for prediction is capped.
            var a = new Vec3d(0, 400, 0);
            var b = new SnapshotBuffer();
            for (var i = 0; i <= 25; i++) b.Add(Accel(i * 0.04, a, Vec3d.Zero));
            Assert.IsTrue(b.TryPredict(0.8, 1.0, 0.1, out var p, out _));
            var vAtSample = Accel(0.8, a, Vec3d.Zero).Vel;
            Assert.IsTrue((p.Vel - vAtSample).Length <= SnapshotBuffer.MaxPredictedAcceleration * 0.2 + 1e-6, $"dv {(p.Vel - vAtSample).Length}");
        }

        [TestMethod]
        public void PredictBeyondNewestUsesPathAcceleration()
        {
            // The stream pauses (controls changing hands): we must keep predicting with the path's acceleration and
            // must not trust the wobbling reported velocity of the newest sample.
            var rnd = new Random(5);
            var b = new SnapshotBuffer();
            var a = new Vec3d(0, -9.8, 25);
            var v0 = new Vec3d(40, 0, -150);
            for (var i = 0; i <= 25; i++)
            {
                var s = Accel(i * 0.04, a, v0);
                s.Vel = s.Vel + new Vec3d((rnd.NextDouble() - 0.5) * 6, 0, (rnd.NextDouble() - 0.5) * 6);
                b.Add(s);
            }
            // Newest sample is at 1.0; play back at now - 0.17 with now going 0.3 s past the newest sample.
            for (var now = 1.0; now <= 1.3; now += 0.02)
            {
                Assert.IsTrue(b.TryPredict(now - 0.17, now, 0.1, out var p, out var kind));
                var truth = Accel(now, a, v0);
                Assert.AreEqual(0, Vec3d.Distance(p.Pos, truth.Pos), 0.05, $"now={now} kind={kind}");
                Assert.AreEqual(0, Vec3d.Distance(p.Vel, truth.Vel), 0.3, $"vel now={now}");
            }
        }

        [TestMethod]
        public void PredictIsExactForConstantAcceleration()
        {
            var b = new SnapshotBuffer();
            var a = new Vec3d(30, -9.8, 2);
            var v0 = new Vec3d(150, 20, 0);
            for (var i = 0; i <= 50; i++) b.Add(Accel(i * 0.04, a, v0));
            Assert.IsTrue(b.TryPredict(1.5, 1.6, 0.1, out var p, out var kind));
            Assert.AreEqual(SampleKind.Interpolated, kind);
            var truth = Accel(1.6, a, v0);
            Assert.AreEqual(0, Vec3d.Distance(p.Pos, truth.Pos), 0.01);
            Assert.AreEqual(0, Vec3d.Distance(p.Vel, truth.Vel), 0.05);
        }

        [TestMethod]
        public void PredictIgnoresVelocityWobble()
        {
            // Positions are exact but the reported velocities wobble by +-2 m/s (a flexing rocket's root part).
            var rnd = new Random(3);
            var b = new SnapshotBuffer();
            var v = new Vec3d(160, 0, 0);
            for (var i = 0; i <= 50; i++)
            {
                var s = Linear(i * 0.04, Vec3d.Zero, v);
                s.Vel = v + new Vec3d((rnd.NextDouble() - 0.5) * 4, (rnd.NextDouble() - 0.5) * 4, 0);
                b.Add(s);
            }
            var worst = 0.0;
            for (var t = 1.0; t < 1.8; t += 0.02)
            {
                b.TryPredict(t - 0.08, t, 0.1, out var p, out _);
                worst = Math.Max(worst, Vec3d.Distance(p.Pos, v * t));
                // Plain interpolation between samples must not follow the wobble either.
                b.TrySample(t - 0.05, out var s0, out _);
                worst = Math.Max(worst, Vec3d.Distance(s0.Pos, v * (t - 0.05)));
            }
            Assert.IsTrue(worst < 0.005, $"worst {worst} m");
        }

        [TestMethod]
        public void PredictRotationUsesAverageSpin()
        {
            var b = new SnapshotBuffer();
            var w = 0.5; // rad/s around Z
            for (var i = 0; i <= 50; i++)
                b.Add(new Snapshot { Ut = i * 0.04, Rot = Quatd.AxisAngle(new Vec3d(0, 0, 1), w * i * 0.04), AngVel = new Vec3d(0, 0, (i % 2 == 0 ? 3 : -3)) });
            b.TryPredict(1.0, 1.2, 0.1, out var p, out _);
            var truth = Quatd.AxisAngle(new Vec3d(0, 0, 1), w * 1.2);
            Assert.AreEqual(0, Quatd.AngleDeg(p.Rot, truth), 0.05);
        }

        [TestMethod]
        public void HermiteHitsEndpointsAndIsExactForConstantVelocity()
        {
            var b = new SnapshotBuffer();
            var v = new Vec3d(100, -20, 5);
            b.Add(Linear(0, Vec3d.Zero, v));
            b.Add(Linear(0.04, Vec3d.Zero, v));
            Assert.IsTrue(b.TrySample(0, out var s0, out _));
            Assert.AreEqual(0, Vec3d.Distance(s0.Pos, Vec3d.Zero), 1e-9);
            b.TrySample(0.02, out var mid, out var kind);
            Assert.AreEqual(SampleKind.Interpolated, kind);
            Assert.AreEqual(0, Vec3d.Distance(mid.Pos, v * 0.02), 1e-6);
            Assert.AreEqual(0, Vec3d.Distance(mid.Vel, v), 1e-6);
        }

        [TestMethod]
        public void OrbitalSpeedInterpolatesWithinOneMetre()
        {
            // 700 km radius, 2.3 km/s, sampled at 25 Hz.
            const double r = 700000, w = 2300.0 / r;
            var b = new SnapshotBuffer();
            for (var i = 0; i <= 10; i++) b.Add(Circle(i * 0.04, r, w));
            var worst = 0.0;
            for (var t = 0.0; t <= 0.4; t += 0.0013)
            {
                b.TrySample(t, out var s, out _);
                worst = Math.Max(worst, Vec3d.Distance(s.Pos, Circle(t, r, w).Pos));
            }
            Assert.IsTrue(worst < 1.0, $"worst error {worst} m");
        }

        [TestMethod]
        public void ExtrapolatesAtMostTwoHundredMillisecondsThenHolds()
        {
            var b = new SnapshotBuffer();
            var v = new Vec3d(10, 0, 0);
            b.Add(Linear(0, Vec3d.Zero, v));
            b.Add(Linear(0.1, Vec3d.Zero, v));
            b.TrySample(0.2, out var e, out var kind);
            Assert.AreEqual(SampleKind.Extrapolated, kind);
            Assert.AreEqual(2.0, e.Pos.X, 1e-9);
            b.TrySample(5, out var h, out kind);
            Assert.AreEqual(SampleKind.Held, kind);
            Assert.AreEqual(3.0, h.Pos.X, 1e-9); // 0.1 + 0.2 s of motion
        }

        [TestMethod]
        public void OutOfOrderSamplesAreSortedAndDuplicatesDropped()
        {
            var b = new SnapshotBuffer();
            var v = new Vec3d(1, 0, 0);
            b.Add(Linear(0.2, Vec3d.Zero, v));
            b.Add(Linear(0.0, Vec3d.Zero, v));
            b.Add(Linear(0.1, Vec3d.Zero, v));
            Assert.IsFalse(b.Add(Linear(0.1, Vec3d.Zero, v)));
            Assert.AreEqual(3, b.Count);
            Assert.AreEqual(0.0, b.Oldest.Ut);
            Assert.AreEqual(0.2, b.Newest.Ut);
            b.TrySample(0.15, out var s, out _);
            Assert.AreEqual(0.15, s.Pos.X, 1e-9);
        }

        [TestMethod]
        public void TrimKeepsSegmentStart()
        {
            var b = new SnapshotBuffer();
            for (var i = 0; i < 10; i++) b.Add(Linear(i, Vec3d.Zero, new Vec3d(1, 0, 0)));
            b.Trim(4.5);
            Assert.AreEqual(4, b.Oldest.Ut);
            b.TrySample(4.5, out var s, out var kind);
            Assert.AreEqual(SampleKind.Interpolated, kind);
            Assert.AreEqual(4.5, s.Pos.X, 1e-9);
        }

        [TestMethod]
        public void SlerpTakesShortestPathAndRotationInterpolates()
        {
            var a = Quatd.AxisAngle(new Vec3d(0, 0, 1), 0);
            var b = Quatd.AxisAngle(new Vec3d(0, 0, 1), Math.PI / 2);
            var negB = new Quatd(-b.X, -b.Y, -b.Z, -b.W);
            var m1 = Quatd.Slerp(a, b, 0.5);
            var m2 = Quatd.Slerp(a, negB, 0.5);
            Assert.AreEqual(45, Quatd.AngleDeg(a, m1), 1e-6);
            Assert.AreEqual(45, Quatd.AngleDeg(a, m2), 1e-6);
        }

        [TestMethod]
        public void ExtrapolationIntegratesAngularVelocity()
        {
            var s = new Snapshot { Ut = 0, Rot = Quatd.Identity, AngVel = new Vec3d(0, 0, Math.PI) };
            var e = SnapshotBuffer.Extrapolate(s, 0.1);
            Assert.AreEqual(18, Quatd.AngleDeg(Quatd.Identity, e.Rot), 1e-6);
        }
    }

    [TestClass]
    public class DelayEstimatorTest
    {
        [TestMethod]
        public void ConvergesToMeanPlusTwoDeviationsPlusInterval()
        {
            var est = new DelayEstimator { SendInterval = 0.04 };
            var rnd = new Random(1);
            for (var i = 0; i < 2000; i++) est.AddSample(0.06 + (rnd.NextDouble() - 0.5) * 0.04);
            Assert.AreEqual(0.06, est.MeanLag, 0.005);
            var expected = est.MeanLag + 2 * est.LagDeviation + 0.04;
            Assert.AreEqual(expected, est.Target, 1e-9);
            Assert.IsTrue(est.Target > 0.1 && est.Target < 0.14, $"target {est.Target}");
        }

        [TestMethod]
        public void DelaySlewsSlowly()
        {
            var est = new DelayEstimator { SendInterval = 0.04, SlewPerSecond = 0.1 };
            est.AddSample(0.05);
            var start = est.Delay;
            for (var i = 0; i < 200; i++) est.AddSample(0.5);
            est.Update(0.1);
            Assert.AreEqual(start + 0.01, est.Delay, 1e-9);
        }

        [TestMethod]
        public void DelayHoldsInsideDeadbandAndDecreasesSlowly()
        {
            var est = new DelayEstimator { SendInterval = 0.04 };
            est.AddSample(0.06);
            var d0 = est.Delay;
            // Noise that moves the target by a few ms must not move the delay.
            for (var i = 0; i < 50; i++) { est.AddSample(0.06 + (i % 2 == 0 ? 0.004 : -0.004)); est.Update(0.02); }
            Assert.AreEqual(d0, est.Delay, 1e-12);
            // A clearly smaller target lowers the delay, but slowly.
            for (var i = 0; i < 500; i++) est.AddSample(0.0);
            var before = est.Delay;
            est.Update(1.0);
            Assert.AreEqual(before - est.SlewDownPerSecond, est.Delay, 1e-9);
        }

        [TestMethod]
        public void DelayIgnoresAShortHiccup()
        {
            var est = new DelayEstimator { SendInterval = 0.04 };
            for (var i = 0; i < 100; i++) { est.AddSample(0.1 + (i % 2 == 0 ? 0.01 : -0.01)); est.Update(0.04); }
            var before = est.Target;
            // A stall on the other side: five packets look 2.5 s old (or 2.5 s in the future after a clock jump).
            for (var i = 0; i < 5; i++) est.AddSample(i % 2 == 0 ? 2.6 : -2.4);
            Assert.AreEqual(before, est.Target, 1e-9);
            for (var i = 0; i < 100; i++) { est.AddSample(0.1); est.Update(0.04); }
            Assert.IsTrue(est.Delay < 0.2, $"delay {est.Delay}");
        }

        [TestMethod]
        public void DelayAdoptsALastingChange()
        {
            var est = new DelayEstimator { SendInterval = 0.04 };
            for (var i = 0; i < 100; i++) est.AddSample(0.1);
            for (var i = 0; i < 30; i++) est.AddSample(0.7);
            Assert.AreEqual(0.7, est.MeanLag, 0.02);
        }

        [TestMethod]
        public void DelayIsClamped()
        {
            var est = new DelayEstimator();
            est.AddSample(-5);
            Assert.AreEqual(est.MinDelay, est.Delay, 1e-9);
            est.Reset();
            est.AddSample(50);
            Assert.AreEqual(est.MaxDelay, est.Delay, 1e-9);
        }
    }
}
