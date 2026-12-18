using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class GroundMatchTest
    {
        [TestMethod]
        public void RoundingDifferenceIsTheOffset()
        {
            // The rig's two launch pads: this game's 4.6 cm lower.
            Assert.IsTrue(GroundMatch.TryOffset(600069.700, 600069.654, out var offset));
            Assert.AreEqual(-0.046, offset, 1e-9);
        }

        [TestMethod]
        public void MissingGroundGivesNoOffset()
        {
            Assert.IsFalse(GroundMatch.TryOffset(double.NaN, 600069.6, out var a));
            Assert.AreEqual(0, a);
            Assert.IsFalse(GroundMatch.TryOffset(600069.6, double.NaN, out var b));
            Assert.AreEqual(0, b);
        }

        [TestMethod]
        public void DifferentThingsUnderTheShipGiveNoOffset()
        {
            // One game's ray hit the pad, the other's the ground beside it: not a rounding difference.
            Assert.IsFalse(GroundMatch.TryOffset(600069.7, 600067.2, out var offset));
            Assert.AreEqual(0, offset);
        }

        [TestMethod]
        public void RaiseMovesAlongTheVertical()
        {
            var pos = new Vec3d(3, 0, 4) * 120000;
            var raised = GroundMatch.Raise(pos, 0.05);
            Assert.AreEqual(600000.05, raised.Length, 1e-6);
            var dir = raised * (1 / raised.Length);
            Assert.AreEqual(0.6, dir.X, 1e-12);
            Assert.AreEqual(0.0, dir.Y, 1e-12);
            Assert.AreEqual(0.8, dir.Z, 1e-12);
            Assert.AreEqual(pos.X, GroundMatch.Raise(pos, 0).X);
        }
    }
}
