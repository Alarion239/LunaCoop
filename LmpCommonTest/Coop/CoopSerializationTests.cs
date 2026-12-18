using Lidgren.Network;
using LmpCommon.Message;
using LmpCommon.Message.Base;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Data.Warp;
using LmpCommon.Message.Interface;
using LmpCommon.Message.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class CoopSerializationTests
    {
        // Each factory deserializes its own family: ClientMessageFactory reads *CliMsg, ServerMessageFactory reads *SrvMsg.
        private static readonly ServerMessageFactory ServerFactory = new ServerMessageFactory();
        private static readonly ClientMessageFactory ClientFactory = new ClientMessageFactory();
        private static readonly NetClient Client = new NetClient(new NetPeerConfiguration("TESTS"));

        internal static IMessageBase RoundTrip(IMessageBase msg, FactoryBase receiverFactory)
        {
            var expectedDataSize = msg.GetMessageSize();
            var send = Client.CreateMessage(expectedDataSize);
            msg.Serialize(send);
            Assert.IsTrue(expectedDataSize >= send.LengthBytes, $"size estimate {expectedDataSize} < real {send.LengthBytes}");

            var data = send.ReadBytes(send.LengthBytes);
            var recv = Client.CreateIncomingMessage(NetIncomingMessageType.Data, data);
            recv.LengthBytes = send.LengthBytes;
            return receiverFactory.Deserialize(recv, Environment.TickCount);
        }

        [TestMethod]
        public void CoopOrbitRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<VesselCoopOrbitMsgData>();
            d.VesselId = Guid.NewGuid();
            d.GameTime = 2230569.56;
            d.BodyIndex = 1;
            d.Inclination = 5.7; d.Eccentricity = 0.9765; d.SemiMajorAxis = 25123456.789;
            d.Lan = 123.4; d.ArgumentOfPeriapsis = 56.7; d.MeanAnomalyAtEpoch = 0.12345; d.Epoch = 2230569.5;
            var back = (VesselCoopOrbitMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual(d.VesselId, back.VesselId);
            Assert.AreEqual(1, back.BodyIndex);
            Assert.AreEqual(0.9765, back.Eccentricity);
            Assert.AreEqual(25123456.789, back.SemiMajorAxis);
            Assert.AreEqual(0.12345, back.MeanAnomalyAtEpoch);
            Assert.AreEqual(2230569.5, back.Epoch);
        }

        [TestMethod]
        public void CoopManeuversRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<VesselCoopManeuversMsgData>();
            d.VesselId = Guid.NewGuid();
            d.EnsureCapacity(6);
            d.Count = 6;
            for (var i = 0; i < 6; i++) { d.Ut[i] = 100 + i; d.DvX[i] = i; d.DvY[i] = -i; d.DvZ[i] = 0.5 * i; }
            var back = (VesselCoopManeuversMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual(6, back.Count);
            Assert.AreEqual(105, back.Ut[5]);
            Assert.AreEqual(-5, back.DvY[5]);
            Assert.AreEqual(2.5, back.DvZ[5]);

            d.Count = 0;
            var empty = (VesselCoopManeuversMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual(0, empty.Count);
        }

        [TestMethod]
        public void SharedRequestRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<WarpSharedRequestMsgData>();
            d.PlayerName = "Anita";
            d.Physics = true;
            d.Index = 3;
            var back = (WarpSharedRequestMsgData)RoundTrip(ServerFactory.CreateNew<WarpCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual("Anita", back.PlayerName);
            Assert.IsTrue(back.Physics);
            Assert.AreEqual(3, back.Index);
        }

        [TestMethod]
        public void SharedLimitsRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<WarpSharedLimitsMsgData>();
            d.PlayerName = "Alarion239";
            d.MaxRails = 2;
            d.MaxPhysics = 3;
            d.Reason = "in atmosphere";
            var back = (WarpSharedLimitsMsgData)RoundTrip(ServerFactory.CreateNew<WarpCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual("Alarion239", back.PlayerName);
            Assert.AreEqual(2, back.MaxRails);
            Assert.AreEqual(3, back.MaxPhysics);
            Assert.AreEqual("in atmosphere", back.Reason);
        }

        [TestMethod]
        public void SharedStateRoundTrip()
        {
            var d = ClientFactory.CreateNewMessageData<WarpSharedStateMsgData>();
            d.Physics = false;
            d.Index = 5;
            d.Rate = 1000f;
            d.BaseOffset = 12345.678;
            d.AnchorServerClock = 99.5;
            d.SubspaceId = 7;
            d.RequestedBy = "A";
            d.LimitingPlayer = "B";
            d.LimitReason = "under thrust";
            var back = (WarpSharedStateMsgData)RoundTrip(ClientFactory.CreateNew<WarpSrvMsg>(d), ServerFactory).Data;
            Assert.AreEqual(5, back.Index);
            Assert.AreEqual(1000f, back.Rate);
            Assert.AreEqual(12345.678, back.BaseOffset, 1e-9);
            Assert.AreEqual(99.5, back.AnchorServerClock, 1e-9);
            Assert.AreEqual(7, back.SubspaceId);
            Assert.AreEqual("A", back.RequestedBy);
            Assert.AreEqual("B", back.LimitingPlayer);
            Assert.AreEqual("under thrust", back.LimitReason);
        }
            [TestMethod]
        public void CoopMotionRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<VesselCoopMotionMsgData>();
            d.VesselId = Guid.NewGuid();
            d.GameTime = 123.456;
            d.BodyIndex = 1;
            d.Pos = new[] { 600000.5, -2.25, 3e5 };
            d.Vel = new[] { 2200.0, 1.5, -0.25 };
            d.Rot = new[] { 0f, 0.7071f, 0f, 0.7071f };
            d.AngVel = new[] { 0.1f, 0.2f, 0.3f };
            var back = (VesselCoopMotionMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual(d.VesselId, back.VesselId);
            Assert.AreEqual(123.456, back.GameTime, 1e-12);
            Assert.AreEqual(1, back.BodyIndex);
            CollectionAssert.AreEqual(new[] { 600000.5, -2.25, 3e5 }, back.Pos);
            CollectionAssert.AreEqual(new[] { 2200.0, 1.5, -0.25 }, back.Vel);
            CollectionAssert.AreEqual(new[] { 0f, 0.7071f, 0f, 0.7071f }, back.Rot);
            CollectionAssert.AreEqual(new[] { 0.1f, 0.2f, 0.3f }, back.AngVel);
        }

        [TestMethod]
        public void CoopCockpitRoundTrip()
        {
            var d = ClientFactory.CreateNewMessageData<VesselCoopCockpitMsgData>();
            d.VesselId = Guid.NewGuid();
            d.MainThrottle = 0.75f;
            d.Pitch = -0.5f;
            d.Sas = true;
            d.Rcs = true;
            d.SasMode = 3;
            d.CurrentStage = 2;
            d.EnsureEngineCapacity(20);
            d.EngineCount = 20;
            for (var i = 0; i < 20; i++) { d.EngineIds[i] = (uint)(1000 + i); d.EngineIgnited[i] = i % 2 == 0; d.EngineThrottle[i] = i / 20f; }
            var back = (VesselCoopCockpitMsgData)RoundTrip(ClientFactory.CreateNew<VesselSrvMsg>(d), ServerFactory).Data;
            Assert.AreEqual(0.75f, back.MainThrottle);
            Assert.AreEqual(-0.5f, back.Pitch);
            Assert.IsTrue(back.Sas && back.Rcs && !back.Gear);
            Assert.AreEqual(3, back.SasMode);
            Assert.AreEqual(2, back.CurrentStage);
            Assert.AreEqual(20, back.EngineCount);
            Assert.AreEqual(1019u, back.EngineIds[19]);
            Assert.IsTrue(back.EngineIgnited[18]);
            Assert.IsFalse(back.EngineIgnited[19]);
            Assert.AreEqual(19 / 20f, back.EngineThrottle[19]);
        }

        [TestMethod]
        public void CoopControlRoundTrip()
        {
            var d = ServerFactory.CreateNewMessageData<VesselCoopControlMsgData>();
            d.VesselId = Guid.NewGuid();
            d.Kind = (int)CoopControlKind.Release;
            d.FromPlayer = "A";
            d.ToPlayer = "B";
            d.HasSnapshot = true;
            d.BodyIndex = 4;
            d.Pos = new[] { 1.0, 2.0, 3.0 };
            d.MainThrottle = 1f;
            var back = (VesselCoopControlMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(d), ClientFactory).Data;
            Assert.AreEqual((int)CoopControlKind.Release, back.Kind);
            Assert.AreEqual("A", back.FromPlayer);
            Assert.AreEqual("B", back.ToPlayer);
            Assert.IsTrue(back.HasSnapshot);
            Assert.AreEqual(4, back.BodyIndex);
            CollectionAssert.AreEqual(new[] { 1.0, 2.0, 3.0 }, back.Pos);
            Assert.AreEqual(1f, back.MainThrottle);

            var r = ServerFactory.CreateNewMessageData<VesselCoopControlMsgData>();
            r.Kind = (int)CoopControlKind.Request;
            r.FromPlayer = "B";
            var back2 = (VesselCoopControlMsgData)RoundTrip(ServerFactory.CreateNew<VesselCliMsg>(r), ClientFactory).Data;
            Assert.IsFalse(back2.HasSnapshot);
            Assert.AreEqual("B", back2.FromPlayer);
        }
    }
}
