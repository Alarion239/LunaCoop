using Lidgren.Network;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>
    /// LunaCoop: high-rate motion sample of a vessel, from the one client that simulates it.
    /// Position/velocity/rotation are in the body-fixed frame of the main body. GameTime is the sample's UT.
    /// </summary>
    public class VesselCoopMotionMsgData : VesselBaseMsgData
    {
        /// <inheritdoc />
        internal VesselCoopMotionMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopMotion;

        public int BodyIndex;
        public double[] Pos = new double[3];
        public double[] Vel = new double[3];
        public float[] Rot = new float[4];
        public float[] AngVel = new float[3];
        /// <summary>
        /// How far from the body's centre the pilot's ground is straight below <see cref="Pos"/> (NaN: none in reach).
        /// See <see cref="Coop.GroundMatch"/>.
        /// </summary>
        public double Ground = double.NaN;

        public override string ClassName { get; } = nameof(VesselCoopMotionMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(BodyIndex);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(Pos[i]);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(Vel[i]);
            for (var i = 0; i < 4; i++) lidgrenMsg.Write(Rot[i]);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(AngVel[i]);
            lidgrenMsg.Write(Ground);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            BodyIndex = lidgrenMsg.ReadInt32();
            for (var i = 0; i < 3; i++) Pos[i] = lidgrenMsg.ReadDouble();
            for (var i = 0; i < 3; i++) Vel[i] = lidgrenMsg.ReadDouble();
            for (var i = 0; i < 4; i++) Rot[i] = lidgrenMsg.ReadFloat();
            for (var i = 0; i < 3; i++) AngVel[i] = lidgrenMsg.ReadFloat();
            Ground = lidgrenMsg.ReadDouble();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + sizeof(int) + sizeof(double) * 7 + sizeof(float) * 7;
        }
    }
}
