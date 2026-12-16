using Lidgren.Network;
using LmpCommon.Message.Base;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Warp
{
    /// <summary>LunaCoop: the highest warp indices this player's game currently allows.</summary>
    public class WarpSharedLimitsMsgData : WarpBaseMsgData
    {
        /// <inheritdoc />
        internal WarpSharedLimitsMsgData() { }
        public override WarpMessageType WarpMessageType => WarpMessageType.SharedLimits;

        public string PlayerName = string.Empty;
        public int MaxRails;
        public int MaxPhysics;
        /// <summary>Short reason shown to the other player when this limit is the one in force (e.g. "in atmosphere").</summary>
        public string Reason = string.Empty;

        public override string ClassName { get; } = nameof(WarpSharedLimitsMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(PlayerName ?? string.Empty);
            lidgrenMsg.Write(MaxRails);
            lidgrenMsg.Write(MaxPhysics);
            lidgrenMsg.Write(Reason ?? string.Empty);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            PlayerName = lidgrenMsg.ReadString();
            MaxRails = lidgrenMsg.ReadInt32();
            MaxPhysics = lidgrenMsg.ReadInt32();
            Reason = lidgrenMsg.ReadString();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + (PlayerName ?? string.Empty).GetByteCount() + sizeof(int) * 2 + (Reason ?? string.Empty).GetByteCount();
        }
    }
}
