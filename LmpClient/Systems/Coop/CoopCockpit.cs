using LmpCommon.Message.Data.Vessel;
using System;
using System.Collections.Generic;

namespace LmpClient.Systems.Coop
{
    /// <summary>Unity-thread copy of a pilot's cockpit state (the network message object is recycled).</summary>
    public class CoopCockpit
    {
        public Guid VesselId;
        public double GameTime;
        public float MainThrottle, Pitch, Yaw, Roll, PitchTrim, YawTrim, RollTrim, X, Y, Z, WheelThrottle, WheelSteer;
        public bool Sas, Rcs, Gear, Lights, Brakes;
        public int SasMode, CurrentStage;
        public readonly List<uint> EngineIds = new List<uint>();
        public readonly List<bool> EngineIgnited = new List<bool>();
        public readonly List<float> EngineThrottle = new List<float>();

        public static CoopCockpit From(VesselCoopCockpitMsgData d)
        {
            var c = new CoopCockpit
            {
                VesselId = d.VesselId,
                GameTime = d.GameTime,
                MainThrottle = d.MainThrottle,
                Pitch = d.Pitch, Yaw = d.Yaw, Roll = d.Roll,
                PitchTrim = d.PitchTrim, YawTrim = d.YawTrim, RollTrim = d.RollTrim,
                X = d.X, Y = d.Y, Z = d.Z,
                WheelThrottle = d.WheelThrottle, WheelSteer = d.WheelSteer,
                Sas = d.Sas, Rcs = d.Rcs, Gear = d.Gear, Lights = d.Lights, Brakes = d.Brakes,
                SasMode = d.SasMode, CurrentStage = d.CurrentStage
            };
            for (var i = 0; i < d.EngineCount; i++)
            {
                c.EngineIds.Add(d.EngineIds[i]);
                c.EngineIgnited.Add(d.EngineIgnited[i]);
                c.EngineThrottle.Add(d.EngineThrottle[i]);
            }
            return c;
        }

        /// <summary>
        /// Reads the cockpit of a vessel: its controls from <paramref name="input"/> when given (the player's own input,
        /// before the autopilot), else as the vessel last applied them (after the autopilot).
        /// </summary>
        public static CoopCockpit Capture(Vessel v, double ut, FlightCtrlState input = null)
        {
            var s = input ?? v.ctrlState;
            var c = new CoopCockpit
            {
                VesselId = v.id,
                GameTime = ut,
                MainThrottle = s.mainThrottle,
                Pitch = s.pitch, Yaw = s.yaw, Roll = s.roll,
                PitchTrim = s.pitchTrim, YawTrim = s.yawTrim, RollTrim = s.rollTrim,
                X = s.X, Y = s.Y, Z = s.Z,
                WheelThrottle = s.wheelThrottle, WheelSteer = s.wheelSteer,
                Sas = v.ActionGroups[KSPActionGroup.SAS],
                Rcs = v.ActionGroups[KSPActionGroup.RCS],
                Gear = v.ActionGroups[KSPActionGroup.Gear],
                Lights = v.ActionGroups[KSPActionGroup.Light],
                Brakes = v.ActionGroups[KSPActionGroup.Brakes],
                SasMode = v.Autopilot != null ? (int)v.Autopilot.Mode : 0,
                CurrentStage = v.currentStage
            };
            for (var i = 0; i < v.parts.Count && c.EngineIds.Count < VesselCoopCockpitMsgData.MaxEngines; i++)
            {
                var p = v.parts[i];
                for (var m = 0; m < p.Modules.Count; m++)
                {
                    if (p.Modules[m] is ModuleEngines e)
                    {
                        c.EngineIds.Add(p.flightID);
                        c.EngineIgnited.Add(e.EngineIgnited);
                        c.EngineThrottle.Add(e.currentThrottle);
                    }
                }
            }
            return c;
        }

        public void Fill(VesselCoopCockpitMsgData d)
        {
            d.VesselId = VesselId;
            d.GameTime = GameTime;
            d.MainThrottle = MainThrottle;
            d.Pitch = Pitch; d.Yaw = Yaw; d.Roll = Roll;
            d.PitchTrim = PitchTrim; d.YawTrim = YawTrim; d.RollTrim = RollTrim;
            d.X = X; d.Y = Y; d.Z = Z;
            d.WheelThrottle = WheelThrottle; d.WheelSteer = WheelSteer;
            d.Sas = Sas; d.Rcs = Rcs; d.Gear = Gear; d.Lights = Lights; d.Brakes = Brakes;
            d.SasMode = SasMode; d.CurrentStage = CurrentStage;
            d.EnsureEngineCapacity(EngineIds.Count);
            d.EngineCount = EngineIds.Count;
            for (var i = 0; i < EngineIds.Count; i++)
            {
                d.EngineIds[i] = EngineIds[i];
                d.EngineIgnited[i] = EngineIgnited[i];
                d.EngineThrottle[i] = EngineThrottle[i];
            }
        }

        /// <summary>True when the difference to <paramref name="o"/> is worth sending right away.</summary>
        public bool DiffersNoticeably(CoopCockpit o)
        {
            if (o == null) return true;
            if (Math.Abs(MainThrottle - o.MainThrottle) > 0.005f) return true;
            if (Math.Abs(Pitch - o.Pitch) > 0.02f || Math.Abs(Yaw - o.Yaw) > 0.02f || Math.Abs(Roll - o.Roll) > 0.02f) return true;
            if (Math.Abs(X - o.X) > 0.02f || Math.Abs(Y - o.Y) > 0.02f || Math.Abs(Z - o.Z) > 0.02f) return true;
            if (Math.Abs(WheelThrottle - o.WheelThrottle) > 0.02f || Math.Abs(WheelSteer - o.WheelSteer) > 0.02f) return true;
            if (Sas != o.Sas || Rcs != o.Rcs || Gear != o.Gear || Lights != o.Lights || Brakes != o.Brakes) return true;
            if (SasMode != o.SasMode || CurrentStage != o.CurrentStage) return true;
            if (EngineIds.Count != o.EngineIds.Count) return true;
            for (var i = 0; i < EngineIds.Count; i++)
                if (EngineIds[i] != o.EngineIds[i] || EngineIgnited[i] != o.EngineIgnited[i]) return true;
            return false;
        }

        public void ApplyTo(FlightCtrlState st)
        {
            st.mainThrottle = MainThrottle;
            st.pitch = Pitch; st.yaw = Yaw; st.roll = Roll;
            st.pitchTrim = PitchTrim; st.yawTrim = YawTrim; st.rollTrim = RollTrim;
            st.X = X; st.Y = Y; st.Z = Z;
            st.wheelThrottle = WheelThrottle; st.wheelSteer = WheelSteer;
        }
    }
}
