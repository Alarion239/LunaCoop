using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class WarpArbiterTest
    {
        [TestMethod]
        public void SinglePlayerUnclamped()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 7, 3);
            a.Request("A", WarpLevel.Rails(5));
            Assert.IsTrue(a.Recompute());
            Assert.AreEqual(WarpLevel.Rails(5), a.Effective);
            Assert.IsNull(a.LimitingPlayer);
            Assert.AreEqual("A", a.RequestedBy);
        }

        [TestMethod]
        public void TwoPlayersTakeMinimumAndReportLimiter()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 7, 3);
            a.SetPlayerLimits("B", 2, 3);
            a.Request("A", WarpLevel.Rails(6));
            a.Recompute();
            Assert.AreEqual(WarpLevel.Rails(2), a.Effective);
            Assert.AreEqual("B", a.LimitingPlayer);
        }

        [TestMethod]
        public void RemovingLimiterLiftsLimit()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 7, 3);
            a.SetPlayerLimits("B", 1, 3);
            a.Request("A", WarpLevel.Rails(4));
            a.Recompute();
            Assert.AreEqual(1, a.Effective.Index);
            a.RemovePlayer("B");
            Assert.IsTrue(a.Recompute());
            Assert.AreEqual(WarpLevel.Rails(4), a.Effective);
            Assert.IsNull(a.LimitingPlayer);
        }

        [TestMethod]
        public void LimitDropForcesWarpDown()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 7, 3);
            a.SetPlayerLimits("B", 7, 3);
            a.Request("B", WarpLevel.Rails(5));
            a.Recompute();
            a.SetPlayerLimits("A", 0, 3); // A enters atmosphere / starts a burn
            Assert.IsTrue(a.Recompute());
            Assert.AreEqual(WarpLevel.Normal, a.Effective);
            Assert.AreEqual("A", a.LimitingPlayer);
        }

        [TestMethod]
        public void PhysicsRequestsUsePhysicsLimits()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 0, 3);
            a.SetPlayerLimits("B", 7, 1);
            a.Request("A", WarpLevel.PhysicsWarp(3));
            a.Recompute();
            Assert.AreEqual(WarpLevel.PhysicsWarp(1), a.Effective);
            Assert.AreEqual("B", a.LimitingPlayer);
        }

        [TestMethod]
        public void StopRequestIsNormal()
        {
            var a = new WarpArbiter();
            a.SetPlayerLimits("A", 7, 3);
            a.Request("A", WarpLevel.Rails(5));
            a.Recompute();
            a.Request("A", WarpLevel.Rails(0));
            Assert.IsTrue(a.Recompute());
            Assert.AreEqual(WarpLevel.Normal, a.Effective);
            Assert.IsFalse(a.Recompute());
        }

        [TestMethod]
        public void NoPlayersMeansNormal()
        {
            var a = new WarpArbiter();
            a.Request("A", WarpLevel.Rails(5));
            a.Recompute();
            Assert.AreEqual(WarpLevel.Normal, a.Effective);
        }
    }
}
