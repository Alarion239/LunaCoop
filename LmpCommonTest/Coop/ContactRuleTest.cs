using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class ContactRuleTest
    {
        private static readonly Guid Ship = new Guid("a84df733-0000-0000-0000-000000000001");
        private static readonly Guid Kerbal = new Guid("b5294131-0000-0000-0000-000000000002");

        [TestMethod]
        public void TheOtherPlayersKerbalPassesThroughMyShip()
        {
            // My game flies the 8 t ship and draws the other player's 0.09 t kerbal.
            Assert.IsTrue(ContactRule.DrawnYields(0.09, Kerbal, 8.0, Ship));
        }

        [TestMethod]
        public void MyKerbalStandsOnTheOtherPlayersShip()
        {
            // My game flies the kerbal and draws the ship: the ship is solid ground for the kerbal here.
            Assert.IsFalse(ContactRule.DrawnYields(8.0, Ship, 0.09, Kerbal));
        }

        [DataTestMethod]
        [DataRow(0.09, 8.0)]
        [DataRow(8.0, 0.09)]
        [DataRow(5.0, 5.0)]
        [DataRow(12.5, 12.4999)]
        public void ExactlyOneOfTheTwoGamesSimulatesTheContact(double shipMass, double kerbalMass)
        {
            // Game X flies the ship and draws the kerbal; game Y flies the kerbal and draws the ship.
            var xLeavesIt = ContactRule.DrawnYields(kerbalMass, Kerbal, shipMass, Ship);
            var yLeavesIt = ContactRule.DrawnYields(shipMass, Ship, kerbalMass, Kerbal);
            Assert.AreNotEqual(xLeavesIt, yLeavesIt);
        }
    }
}
