using Lidgren.Network;
using LmpCommon.Message;
using LmpCommon.Message.Base;
using LmpCommon.Message.Client;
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
    }
}
