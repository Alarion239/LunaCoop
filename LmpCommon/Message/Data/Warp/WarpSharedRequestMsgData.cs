using Lidgren.Network;
using LmpCommon.Message.Base;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Warp
{
    /// <summary>LunaCoop: a player asks the server to set the shared warp level (index 0 = stop warping).</summary>
    public class WarpSharedRequestMsgData : WarpBaseMsgData
    {
        /// <inheritdoc />
        internal WarpSharedRequestMsgData() { }
        public override WarpMessageType WarpMessageType => WarpMessageType.SharedRequest;

        public string PlayerName = string.Empty;
        public bool Physics;
        public int Index;

        public override string ClassName { get; } = nameof(WarpSharedRequestMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(PlayerName ?? string.Empty);
            lidgrenMsg.Write(Physics);
            lidgrenMsg.Write(Index);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            PlayerName = lidgrenMsg.ReadString();
            Physics = lidgrenMsg.ReadBoolean();
            Index = lidgrenMsg.ReadInt32();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + (PlayerName ?? string.Empty).GetByteCount() + sizeof(bool) + sizeof(int);
        }
    }
}
