using Lidgren.Network;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>
    /// LunaCoop: the pilot's own orbit of a vessel (KSP's orbital elements), streamed a few times a second. The other
    /// game shows exactly this orbit, coasts the vessel along it when the motion stream pauses or the vessel is on
    /// rails, and takes it over unchanged when the controls change hands. The server only relays it.
    /// </summary>
    public class VesselCoopOrbitMsgData : VesselBaseMsgData
    {
        /// <inheritdoc />
        internal VesselCoopOrbitMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopOrbit;

        public int BodyIndex;
        public double Inclination, Eccentricity, SemiMajorAxis, Lan, ArgumentOfPeriapsis, MeanAnomalyAtEpoch, Epoch;

        public override string ClassName { get; } = nameof(VesselCoopOrbitMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(BodyIndex);
            lidgrenMsg.Write(Inclination);
            lidgrenMsg.Write(Eccentricity);
            lidgrenMsg.Write(SemiMajorAxis);
            lidgrenMsg.Write(Lan);
            lidgrenMsg.Write(ArgumentOfPeriapsis);
            lidgrenMsg.Write(MeanAnomalyAtEpoch);
            lidgrenMsg.Write(Epoch);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            BodyIndex = lidgrenMsg.ReadInt32();
            Inclination = lidgrenMsg.ReadDouble();
            Eccentricity = lidgrenMsg.ReadDouble();
            SemiMajorAxis = lidgrenMsg.ReadDouble();
            Lan = lidgrenMsg.ReadDouble();
            ArgumentOfPeriapsis = lidgrenMsg.ReadDouble();
            MeanAnomalyAtEpoch = lidgrenMsg.ReadDouble();
            Epoch = lidgrenMsg.ReadDouble();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + sizeof(int) + 7 * sizeof(double);
        }
    }
}
