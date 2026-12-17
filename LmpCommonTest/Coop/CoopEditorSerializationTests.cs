using LmpCommon.Coop;
using LmpCommon.Message;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class CoopEditorSerializationTests
    {
        private static readonly ServerMessageFactory ServerFactory = new ServerMessageFactory();
        private static readonly ClientMessageFactory ClientFactory = new ClientMessageFactory();

        [TestMethod]
        public void CommitRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<VesselCoopEditorMsgData>();
            d.Kind = (int)CoopEditorMsgKind.Commit;
            d.Facility = 1;
            d.CommitId = 42;
            d.Player = "Anita";
            d.SetMain = true;
            d.OldMain = 7;
            d.MainRoot = 9;
            d.HasShipName = true;
            d.ShipName = "Kerbal X";
            d.HasCrew = true;
            d.Crew = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [9] = new[] { "Jebediah Kerman", "" } });
            d.HasNames = true;
            d.Names = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [4] = new[] { "Upper stage" } });
            d.OpCount = 2;
            d.Ops = new[] { new EditorOp(EditorOpKind.Create, 9, "part = probeCoreOcto_9\npos = 0,1,0\n"), new EditorOp(EditorOpKind.Remove, 7, "") };
            d.HoldCount = 1;
            d.HoldIds = new uint[] { 9 };
            d.HoldPlayers = new[] { "Anita" };
            d.ReleaseCount = 1;
            d.ReleaseIds = new uint[] { 3 };
            var msg = ServerFactory.CreateNew<VesselCliMsg>(d);
            Assert.AreEqual(Lidgren.Network.NetDeliveryMethod.ReliableOrdered, msg.NetDeliveryMethod);
            var back = (VesselCoopEditorMsgData)CoopSerializationTests.RoundTrip(msg, ClientFactory).Data;
            Assert.AreEqual((int)CoopEditorMsgKind.Commit, back.Kind);
            Assert.AreEqual(1, back.Facility);
            Assert.AreEqual(42, back.CommitId);
            Assert.AreEqual("Anita", back.Player);
            Assert.IsTrue(back.SetMain);
            Assert.AreEqual(7u, back.OldMain);
            Assert.AreEqual(9u, back.MainRoot);
            Assert.AreEqual("Kerbal X", back.ShipName);
            Assert.IsTrue(back.HasCrew);
            Assert.AreEqual(d.Crew, back.Crew);
            Assert.IsTrue(back.HasNames);
            Assert.AreEqual(d.Names, back.Names);
            Assert.AreEqual(2, back.OpCount);
            Assert.AreEqual(EditorOpKind.Create, back.Ops[0].OpKind);
            Assert.AreEqual("part = probeCoreOcto_9\npos = 0,1,0\n", back.Ops[0].Text);
            Assert.AreEqual(EditorOpKind.Remove, back.Ops[1].OpKind);
            Assert.AreEqual(7u, back.Ops[1].Id);
            Assert.AreEqual(9u, back.HoldIds[0]);
            Assert.AreEqual("Anita", back.HoldPlayers[0]);
            Assert.AreEqual(3u, back.ReleaseIds[0]);
        }

        [TestMethod]
        public void PoseIsUnreliableAndRoundTrips()
        {
            var d = ClientFactory.CreateNewMessageData<VesselCoopEditorMsgData>();
            d.Kind = (int)CoopEditorMsgKind.Pose;
            d.Player = "A";
            d.PoseId = 77;
            d.Px = 1.5f; d.Py = -2f; d.Pz = 3f; d.Rw = 1f;
            var msg = ClientFactory.CreateNew<VesselSrvMsg>(d);
            Assert.AreEqual(Lidgren.Network.NetDeliveryMethod.Unreliable, msg.NetDeliveryMethod);
            var back = (VesselCoopEditorMsgData)CoopSerializationTests.RoundTrip(msg, ServerFactory).Data;
            Assert.AreEqual(77u, back.PoseId);
            Assert.AreEqual(1.5f, back.Px);
            Assert.AreEqual(-2f, back.Py);
            Assert.AreEqual(1f, back.Rw);
            Assert.AreEqual("A", back.Player);
        }
    }
}
