using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class PhysicsStepTest
    {
        private const double KerbinMu = 3.5316e12;
        private const double Dt = 0.02;
        private static readonly Vec3d Spin = new Vec3d(0, -2 * Math.PI / 21549.425, 0);

        private static Snapshot Orbiting(double radius, double surfaceSpeed) => new Snapshot
        {
            Ut = 1000,
            Pos = new Vec3d(radius * 0.8, 1000, radius * 0.6),
            Vel = new Vec3d(-0.6 * surfaceSpeed, 3, 0.8 * surfaceSpeed),
            Rot = Quatd.AxisAngle(new Vec3d(1, 2, 3), 0.7),
            AngVel = new Vec3d(0.01, -0.02, 0.03)
        };

        /// <summary>
        /// What the physics engine does: the game clock and the planet are already at the end of the step, and the
        /// rigidbody moves by its world velocity (KSP subtracts Krakensbane's) over the step. Written out in the world's
        /// own axes, with the planet at an arbitrary angle, so it shares nothing with the code under test.
        /// </summary>
        private static Vec3d SimulateInWorld(Snapshot before, Vec3d worldVel, Vec3d kraken, double planetAngle)
        {
            var axis = Spin * (1 / Spin.Length);
            var world = Ballistic.Rotate(before.Pos, axis, planetAngle) + (worldVel - Ballistic.Rotate(kraken, axis, planetAngle)) * Dt;
            return Ballistic.Rotate(world, axis, -planetAngle);
        }

        [DataTestMethod]
        [DataRow(680000, 2090, true)]    // low orbit, the world turns with Kerbin
        [DataRow(700100, 2042, false)]   // above 100 km it does not
        [DataRow(750000, 1951, false)]
        [DataRow(12000000, -2900, false)] // Mun distance: the surface frame moves faster than the ship
        public void TheStepCarriesTheShipToThePose(double radius, double surfaceSpeed, bool worldTurns)
        {
            var pose = Orbiting(radius, surfaceSpeed);
            var axis = Spin * (1 / Spin.Length);
            const double planetAngle = 1.234;
            foreach (var kraken in new[] { Vec3d.Zero, pose.Vel, pose.Vel + Ballistic.Cross(Spin, pose.Pos) })
            {
                var before = PhysicsStep.Before(pose, Dt, KerbinMu, Spin, Vec3d.Zero, kraken, worldTurns);
                // The rigidbody velocity KSP gets: surface velocity, plus the planet's where the world does not turn with it.
                var vel = before.Vel + (worldTurns ? Vec3d.Zero : Ballistic.Cross(Spin, before.Pos));
                var end = SimulateInWorld(before, Ballistic.Rotate(vel, axis, planetAngle), kraken, planetAngle);
                Assert.IsTrue((end - pose.Pos).Length < 0.005, $"ended {(end - pose.Pos).Length:F4} m off");
            }
        }

        [DataTestMethod]
        [DataRow(680000, 2090, true)]
        [DataRow(700100, 2042, false)]
        [DataRow(12000000, -2900, false)]
        public void AfterUndoesBefore(double radius, double surfaceSpeed, bool worldTurns)
        {
            var pose = Orbiting(radius, surfaceSpeed);
            var kraken = pose.Vel;
            var back = PhysicsStep.Before(pose, Dt, KerbinMu, Spin, Vec3d.Zero, kraken, worldTurns);
            var again = PhysicsStep.After(back, Dt, Spin, kraken, worldTurns);
            Assert.AreEqual(pose.Ut, again.Ut, 1e-9);
            Assert.IsTrue((again.Pos - pose.Pos).Length < 0.005, $"position {(again.Pos - pose.Pos).Length:F4} m off");
            // One step of gravity is the physics engine's to add.
            Assert.IsTrue((again.Vel - pose.Vel).Length < 0.2, $"velocity {(again.Vel - pose.Vel).Length:F4} m/s off");
            Assert.IsTrue(Quatd.AngleDeg(again.Rot, pose.Rot) < 1e-4, $"attitude {Quatd.AngleDeg(again.Rot, pose.Rot):F6} deg off");
        }
    }
}
