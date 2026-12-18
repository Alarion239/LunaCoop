using Lidgren.Network;
using LmpCommon.Message.Base;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    public enum CoopControlKind
    {
        /// <summary>A copilot asks the pilot for control.</summary>
        Request = 0,
        /// <summary>The pilot hands control over; carries the final motion snapshot.</summary>
        Release = 1,
        /// <summary>The game that simulated the pilot's vessel while its own vessel touched it has let go: the pilot's game simulates it again.</summary>
        Return = 2,
        /// <summary>
        /// The simulating game hands the controls over and keeps simulating the vessel: its own vessel touches it. The
        /// new pilot takes the control lock only; the simulation comes to it with <see cref="Return"/>.
        /// </summary>
        ReleaseKeepingSimulation = 3
    }

    /// <summary>LunaCoop: take/release control of a shared vessel. Reliable and ordered.</summary>
    public class VesselCoopControlMsgData : VesselBaseMsgData
    {
        /// <inheritdoc />
        internal VesselCoopControlMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopControl;

        public int Kind;
        public string FromPlayer = string.Empty;
        public string ToPlayer = string.Empty;

        // Handover snapshot (valid for Release), same frame as VesselCoopMotionMsgData.
        public bool HasSnapshot;
        public int BodyIndex;
        public double[] Pos = new double[3];
        public double[] Vel = new double[3];
        public float[] Rot = new float[4];
        public float[] AngVel = new float[3];
        public float MainThrottle;

        public override string ClassName { get; } = nameof(VesselCoopControlMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(Kind);
            lidgrenMsg.Write(FromPlayer ?? string.Empty);
            lidgrenMsg.Write(ToPlayer ?? string.Empty);
            lidgrenMsg.Write(HasSnapshot);
            if (!HasSnapshot) return;
            lidgrenMsg.Write(BodyIndex);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(Pos[i]);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(Vel[i]);
            for (var i = 0; i < 4; i++) lidgrenMsg.Write(Rot[i]);
            for (var i = 0; i < 3; i++) lidgrenMsg.Write(AngVel[i]);
            lidgrenMsg.Write(MainThrottle);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            Kind = lidgrenMsg.ReadInt32();
            FromPlayer = lidgrenMsg.ReadString();
            ToPlayer = lidgrenMsg.ReadString();
            HasSnapshot = lidgrenMsg.ReadBoolean();
            if (!HasSnapshot) return;
            BodyIndex = lidgrenMsg.ReadInt32();
            for (var i = 0; i < 3; i++) Pos[i] = lidgrenMsg.ReadDouble();
            for (var i = 0; i < 3; i++) Vel[i] = lidgrenMsg.ReadDouble();
            for (var i = 0; i < 4; i++) Rot[i] = lidgrenMsg.ReadFloat();
            for (var i = 0; i < 3; i++) AngVel[i] = lidgrenMsg.ReadFloat();
            MainThrottle = lidgrenMsg.ReadFloat();
        }

        internal override int InternalGetMessageSize()
        {
            return base.InternalGetMessageSize() + sizeof(int) + (FromPlayer ?? string.Empty).GetByteCount() + (ToPlayer ?? string.Empty).GetByteCount()
                   + sizeof(bool) + sizeof(int) + sizeof(double) * 6 + sizeof(float) * 8;
        }
    }
}
