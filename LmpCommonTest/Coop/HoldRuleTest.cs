using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class HoldRuleTest
    {
        private static readonly Guid Kerbal = new Guid("00000000-0000-0000-0000-000000000001");
        private static readonly Guid Ship = new Guid("00000000-0000-0000-0000-000000000002");

        [TestMethod]
        public void KerbalHoldsTheShipItTouches()
        {
            Assert.IsTrue(HoldRule.ShouldHold(false, 9.6, Ship, 0.094, Kerbal));
        }

        [TestMethod]
        public void TheShipNeverHoldsTheKerbal()
        {
            // The heavier vessel's game leaves the contact to the lighter one's (ContactRule), and an EVA kerbal's
            // controls cannot be forwarded anyway.
            Assert.IsFalse(HoldRule.ShouldHold(true, 0.094, Kerbal, 9.6, Ship));
            Assert.IsFalse(HoldRule.ShouldHold(false, 0.094, Kerbal, 9.6, Ship));
        }

        [TestMethod]
        public void ExactlyOneGameHoldsAPairOfShips()
        {
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            foreach (var (ma, mb) in new[] { (5.0, 7.0), (7.0, 5.0), (6.0, 6.0) })
                Assert.AreNotEqual(HoldRule.ShouldHold(false, mb, b, ma, a), HoldRule.ShouldHold(false, ma, a, mb, b), $"{ma} vs {mb}");
        }

        [TestMethod]
        public void TakenOnTouchLetGoAfterASecondApart()
        {
            var t = new HoldTracker();
            Assert.AreEqual(0, t.Step(false, 0));
            Assert.AreEqual(1, t.Step(true, 0.02));
            Assert.AreEqual(0, t.Step(true, 0.04));
            Assert.AreEqual(0, t.Step(false, 0.06));
            Assert.AreEqual(0, t.Step(false, 1.05));
            Assert.IsTrue(t.Held);
            Assert.AreEqual(-1, t.Step(false, 1.07));
            Assert.IsFalse(t.Held);
            Assert.AreEqual(0, t.Step(false, 3));
        }

        [TestMethod]
        public void AVesselAlreadyHeldIsGivenBackOnceApart()
        {
            var t = new HoldTracker(true);
            Assert.IsTrue(t.Held);
            Assert.AreEqual(0, t.Step(true, 0));
            Assert.AreEqual(0, t.Step(false, 0.5));
            Assert.AreEqual(-1, t.Step(false, 1.6));
        }

        [TestMethod]
        public void TouchingAgainKeepsIt()
        {
            var t = new HoldTracker();
            t.Step(true, 0);
            t.Step(false, 0.5);
            Assert.AreEqual(0, t.Step(true, 1.2));
            Assert.AreEqual(0, t.Step(false, 1.3));
            Assert.AreEqual(0, t.Step(false, 2.2));
            Assert.AreEqual(-1, t.Step(false, 2.35));
        }
    }
}
