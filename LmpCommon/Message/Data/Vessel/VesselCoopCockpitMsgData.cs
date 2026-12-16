using Lidgren.Network;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>
    /// LunaCoop: what the pilot of a vessel is doing - stick, throttle, SAS/RCS, stage and per-engine state,
    /// so watchers see the same cockpit and live engine effects. GameTime is the sample's UT.
    /// </summary>
    public class VesselCoopCockpitMsgData : VesselBaseMsgData
    {
        public const int MaxEngines = 128;

        /// <inheritdoc />
        internal VesselCoopCockpitMsgData() { }
        public override VesselMessageType VesselMessageType => VesselMessageType.CoopCockpit;

        public float MainThrottle;
        public float Pitch, Yaw, Roll;
        public float PitchTrim, YawTrim, RollTrim;
        public float X, Y, Z;
        public float WheelThrottle, WheelSteer;
        public bool Sas, Rcs, Gear, Lights, Brakes;
        public int SasMode;
        public int CurrentStage;

        public int EngineCount;
        public uint[] EngineIds = new uint[16];
        public bool[] EngineIgnited = new bool[16];
        public float[] EngineThrottle = new float[16];

        public override string ClassName { get; } = nameof(VesselCoopCockpitMsgData);

        public void EnsureEngineCapacity(int count)
        {
            if (count > MaxEngines) count = MaxEngines;
            if (EngineIds.Length < count)
            {
                EngineIds = new uint[count];
                EngineIgnited = new bool[count];
                EngineThrottle = new float[count];
            }
        }

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(MainThrottle);
            lidgrenMsg.Write(Pitch); lidgrenMsg.Write(Yaw); lidgrenMsg.Write(Roll);
            lidgrenMsg.Write(PitchTrim); lidgrenMsg.Write(YawTrim); lidgrenMsg.Write(RollTrim);
            lidgrenMsg.Write(X); lidgrenMsg.Write(Y); lidgrenMsg.Write(Z);
            lidgrenMsg.Write(WheelThrottle); lidgrenMsg.Write(WheelSteer);
            lidgrenMsg.Write(Sas); lidgrenMsg.Write(Rcs); lidgrenMsg.Write(Gear); lidgrenMsg.Write(Lights); lidgrenMsg.Write(Brakes);
            lidgrenMsg.Write(SasMode);
            lidgrenMsg.Write(CurrentStage);
            var count = EngineCount > MaxEngines ? MaxEngines : EngineCount;
            lidgrenMsg.Write(count);
            for (var i = 0; i < count; i++)
            {
                lidgrenMsg.Write(EngineIds[i]);
                lidgrenMsg.Write(EngineIgnited[i]);
                lidgrenMsg.Write(EngineThrottle[i]);
            }
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            MainThrottle = lidgrenMsg.ReadFloat();
            Pitch = lidgrenMsg.ReadFloat(); Yaw = lidgrenMsg.ReadFloat(); Roll = lidgrenMsg.ReadFloat();
            PitchTrim = lidgrenMsg.ReadFloat(); YawTrim = lidgrenMsg.ReadFloat(); RollTrim = lidgrenMsg.ReadFloat();
            X = lidgrenMsg.ReadFloat(); Y = lidgrenMsg.ReadFloat(); Z = lidgrenMsg.ReadFloat();
            WheelThrottle = lidgrenMsg.ReadFloat(); WheelSteer = lidgrenMsg.ReadFloat();
            Sas = lidgrenMsg.ReadBoolean(); Rcs = lidgrenMsg.ReadBoolean(); Gear = lidgrenMsg.ReadBoolean(); Lights = lidgrenMsg.ReadBoolean(); Brakes = lidgrenMsg.ReadBoolean();
            SasMode = lidgrenMsg.ReadInt32();
            CurrentStage = lidgrenMsg.ReadInt32();
            EngineCount = lidgrenMsg.ReadInt32();
            if (EngineCount < 0) EngineCount = 0;
            if (EngineCount > MaxEngines) EngineCount = MaxEngines;
            EnsureEngineCapacity(EngineCount);
            for (var i = 0; i < EngineCount; i++)
            {
                EngineIds[i] = lidgrenMsg.ReadUInt32();
                EngineIgnited[i] = lidgrenMsg.ReadBoolean();
                EngineThrottle[i] = lidgrenMsg.ReadFloat();
            }
        }

        internal override int InternalGetMessageSize()
        {
            var count = EngineCount > MaxEngines ? MaxEngines : EngineCount;
            return base.InternalGetMessageSize() + sizeof(float) * 12 + sizeof(bool) * 5 + sizeof(int) * 3
                   + count * (sizeof(uint) + sizeof(bool) + sizeof(float));
        }
    }
}
