using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// Eases a shown pose toward a stream of predicted poses. The previous shown pose is first carried forward with
    /// the average of its own and the new velocity (exact under constant acceleration, so steady flight shows no lag),
    /// then pulled toward the prediction with time constant <see cref="SmoothTime"/>. Sudden changes in the prediction
    /// (new samples revealing a different motion) then glide instead of jerk.
    /// </summary>
    public static class PoseSmoother
    {
        public const double SmoothTime = 0.1;
        /// <summary>Beyond this gap (metres) the shown pose jumps to the prediction instead of gliding.</summary>
        public const double MaxGap = 50;
        /// <summary>Longer pauses than this (game seconds) restart from the prediction.</summary>
        public const double MaxStep = 0.5;

        public static Snapshot Step(Snapshot shown, Snapshot target)
        {
            var dt = target.Ut - shown.Ut;
            if (dt <= 0)
            {
                var same = target;
                same.Pos = shown.Pos;
                same.Rot = shown.Rot;
                return same;
            }
            if (dt > MaxStep || (shown.Pos - target.Pos).Length > MaxGap)
                return target;

            var carriedPos = shown.Pos + (shown.Vel + target.Vel) * (0.5 * dt);
            var spin = target.AngVel;
            var spinRate = spin.Length;
            var carriedRot = spinRate > 1e-9 ? (Quatd.AxisAngle(spin, spinRate * dt) * shown.Rot).Normalized : shown.Rot;

            var a = 1 - Math.Exp(-dt / SmoothTime);
            var result = target;
            result.Pos = carriedPos + (target.Pos - carriedPos) * a;
            result.Rot = Quatd.Slerp(carriedRot, target.Rot, a).Normalized;
            return result;
        }
    }
}
