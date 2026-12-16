using Microsoft.VisualStudio.TestTools.UnitTesting;
using Server.System;
using System.Linq;

namespace ServerTest
{
    [TestClass]
    public class CoopSaveSystemTest
    {
        [TestMethod]
        public void CrewOfReadsEveryCrewedPartOnce()
        {
            var vessel = new[]
            {
                "pid = 1", "name = Science 1",
                "PART", "{", "\tname = mk1pod.v2", "\tcrew = Bill Kerman", "\tcrew = Jebediah Kerman", "}",
                "PART", "{", "\tname = crewCabin", "\tcrew = Valentina Kerman", "\tcrew = Bill Kerman", "}",
                "PART", "{", "\tname = fuelTank", "}"
            };
            CollectionAssert.AreEqual(new[] { "Bill Kerman", "Jebediah Kerman", "Valentina Kerman" }, CoopSaveSystem.CrewOf(vessel));
        }

        [TestMethod]
        public void UnassignFreesTheKerbalButLeavesSubNodesAlone()
        {
            var kerbal = new[]
            {
                "name = Bill Kerman", "type = Crew", "state = Assigned", "inactive = False",
                "CAREER_LOG", "{", "\tstate = Assigned", "}"
            };
            var freed = CoopSaveSystem.Unassign(kerbal);
            Assert.AreEqual("state = Available", freed[2]);
            Assert.AreEqual("\tstate = Assigned", freed[6]);
            Assert.AreEqual("state = Assigned", kerbal[2], "the input is not changed");
        }

        [TestMethod]
        public void UnassignLeavesOtherStatesAlone()
        {
            var dead = new[] { "name = Bob Kerman", "state = Dead" };
            Assert.IsTrue(CoopSaveSystem.Unassign(dead).SequenceEqual(dead));
        }
    

        [TestMethod]
        public void MissingKerbalAboardAVesselStaysAssigned()
        {
            const string kerbal = "name = Jebediah Kerman\r\ntype = Crew\r\nstate = Missing\r\nCAREER_LOG\r\n{\r\n\tstate = Missing\r\n}\r\n";
            var kept = KerbalSystem.KeepAssignedIfAboard(kerbal, true);
            StringAssert.Contains(kept, "\r\nstate = Assigned\r\n");
            StringAssert.Contains(kept, "\tstate = Missing", "sub-nodes untouched");
            Assert.AreSame(kerbal, KerbalSystem.KeepAssignedIfAboard(kerbal, false), "really missing kerbals stay missing");
        }
    }
}
