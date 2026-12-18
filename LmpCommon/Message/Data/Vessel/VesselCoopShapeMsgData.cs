using Lidgren.Network;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>
    /// LunaCoop: how a vessel is bent on its joints, from the game that simulates it: every part's position and
    /// rotation relative to the root part, in the root part's frame. A vessel standing on the ground or under thrust
    /// is compressed by centimetres; the game drawing it places the parts this way instead of as built, so the
    /// moment it simulates the vessel itself nothing sits inside the ground. The server only relays it.
    /// </summary>
    public class VesselCoopShapeMsgData : VesselBaseMsgData
    {
        public const int MaxParts = 1024;

        /// <inheritdoc />
        internal VesselCoopShapeMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopShape;

        /// <summary>flightID of the root part the shape is measured from.</summary>
        public uint RootId;
        public int Count;
        public uint[] PartIds = new uint[8];
        /// <summary>3 per part: position relative to the root, in the root's frame (m).</summary>
        public float[] Pos = new float[24];
        /// <summary>4 per part (x, y, z, w): rotation relative to the root's.</summary>
        public float[] Rot = new float[32];

        public override string ClassName { get; } = nameof(VesselCoopShapeMsgData);

        public void EnsureCapacity(int count)
        {
            if (count > MaxParts) count = MaxParts;
            if (PartIds.Length >= count) return;
            PartIds = new uint[count];
            Pos = new float[3 * count];
            Rot = new float[4 * count];
        }

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            var count = Count > MaxParts ? MaxParts : Count;
            lidgrenMsg.Write(RootId);
            lidgrenMsg.Write(count);
            for (var i = 0; i < count; i++)
            {
                lidgrenMsg.Write(PartIds[i]);
                for (var k = 0; k < 3; k++) lidgrenMsg.Write(Pos[3 * i + k]);
                for (var k = 0; k < 4; k++) lidgrenMsg.Write(Rot[4 * i + k]);
            }
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            RootId = lidgrenMsg.ReadUInt32();
            Count = lidgrenMsg.ReadInt32();
            if (Count < 0) Count = 0;
            if (Count > MaxParts) Count = MaxParts;
            EnsureCapacity(Count);
            for (var i = 0; i < Count; i++)
            {
                PartIds[i] = lidgrenMsg.ReadUInt32();
                for (var k = 0; k < 3; k++) Pos[3 * i + k] = lidgrenMsg.ReadFloat();
                for (var k = 0; k < 4; k++) Rot[4 * i + k] = lidgrenMsg.ReadFloat();
            }
        }

        internal override int InternalGetMessageSize()
        {
            var count = Count > MaxParts ? MaxParts : Count;
            return base.InternalGetMessageSize() + sizeof(uint) + sizeof(int) + count * (sizeof(uint) + 7 * sizeof(float));
        }
    }
}
