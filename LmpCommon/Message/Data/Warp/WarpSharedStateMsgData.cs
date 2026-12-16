using Lidgren.Network;
using LmpCommon.Message.Base;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Warp
{
    /// <summary>
    /// LunaCoop: the authoritative shared warp state. Game time on every client is
    /// ServerClock + BaseOffset + (Rate - 1) * (ServerClock - AnchorServerClock).
    /// </summary>
    public class WarpSharedStateMsgData : WarpBaseMsgData
    {
        /// <inheritdoc />
        internal WarpSharedStateMsgData() { }
        public override WarpMessageType WarpMessageType => WarpMessageType.SharedState;

        public bool Physics;
        public int Index;
        public float Rate = 1f;
        public double BaseOffset;
        public double AnchorServerClock;
        public int SubspaceId;
        public string RequestedBy = string.Empty;
        public string LimitingPlayer = string.Empty;
        public string LimitReason = string.Empty;

        public override string ClassName { get; } = nameof(WarpSharedStateMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(Physics);
            lidgrenMsg.Write(Index);
            lidgrenMsg.Write(Rate);
            lidgrenMsg.Write(BaseOffset);
            lidgrenMsg.Write(AnchorServerClock);
            lidgrenMsg.Write(SubspaceId);
            lidgrenMsg.Write(RequestedBy ?? string.Empty);
            lidgrenMsg.Write(LimitingPlayer ?? string.Empty);
            lidgrenMsg.Write(LimitReason ?? string.Empty);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            Physics = lidgrenMsg.ReadBoolean();
            Index = lidgrenMsg.ReadInt32();
            Rate = lidgrenMsg.ReadFloat();
            BaseOffset = lidgrenMsg.ReadDouble();
            AnchorServerClock = lidgrenMsg.ReadDouble();
            SubspaceId = lidgrenMsg.ReadInt32();
            RequestedBy = lidgrenMsg.ReadString();
            LimitingPlayer = lidgrenMsg.ReadString();
            LimitReason = lidgrenMsg.ReadString();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + sizeof(bool) + sizeof(int) + sizeof(float) + sizeof(double) * 2 + sizeof(int)
                   + (RequestedBy ?? string.Empty).GetByteCount() + (LimitingPlayer ?? string.Empty).GetByteCount() + (LimitReason ?? string.Empty).GetByteCount();
        }
    }
}
