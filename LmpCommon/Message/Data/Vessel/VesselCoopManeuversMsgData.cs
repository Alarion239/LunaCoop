using Lidgren.Network;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>
    /// LunaCoop: the whole maneuver plan of a vessel (every node's time and delta-v), sent by whichever player edits
    /// it, pilot or not, so both games show the same nodes. The server only relays it.
    /// </summary>
    public class VesselCoopManeuversMsgData : VesselBaseMsgData
    {
        public const int MaxNodes = 32;

        /// <inheritdoc />
        internal VesselCoopManeuversMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopManeuvers;

        public int Count;
        public double[] Ut = new double[4];
        /// <summary>Delta-v in the node's own frame (radial, normal, prograde), as KSP stores it.</summary>
        public double[] DvX = new double[4];
        public double[] DvY = new double[4];
        public double[] DvZ = new double[4];

        public override string ClassName { get; } = nameof(VesselCoopManeuversMsgData);

        public void EnsureCapacity(int count)
        {
            if (count > MaxNodes) count = MaxNodes;
            if (Ut.Length >= count) return;
            Ut = new double[count];
            DvX = new double[count];
            DvY = new double[count];
            DvZ = new double[count];
        }

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            var count = Count > MaxNodes ? MaxNodes : Count;
            lidgrenMsg.Write(count);
            for (var i = 0; i < count; i++)
            {
                lidgrenMsg.Write(Ut[i]);
                lidgrenMsg.Write(DvX[i]);
                lidgrenMsg.Write(DvY[i]);
                lidgrenMsg.Write(DvZ[i]);
            }
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            Count = lidgrenMsg.ReadInt32();
            if (Count < 0) Count = 0;
            if (Count > MaxNodes) Count = MaxNodes;
            EnsureCapacity(Count);
            for (var i = 0; i < Count; i++)
            {
                Ut[i] = lidgrenMsg.ReadDouble();
                DvX[i] = lidgrenMsg.ReadDouble();
                DvY[i] = lidgrenMsg.ReadDouble();
                DvZ[i] = lidgrenMsg.ReadDouble();
            }
        }

        internal override int InternalGetMessageSize()
        {
            var count = Count > MaxNodes ? MaxNodes : Count;
            return base.InternalGetMessageSize() + sizeof(int) + count * 4 * sizeof(double);
        }
    }
}
