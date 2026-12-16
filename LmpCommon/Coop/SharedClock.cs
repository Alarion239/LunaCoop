using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// One shared game clock for every player (co-op "Shared" warp mode).
    /// Game time = server clock + offset. While warping at <see cref="Rate"/> from <see cref="AnchorServerClock"/>,
    /// the offset grows by (rate - 1) per real second. Changing rate folds the elapsed warp into <see cref="BaseOffset"/>.
    /// </summary>
    public sealed class SharedClock
    {
        public double BaseOffset { get; private set; }
        public double AnchorServerClock { get; private set; }
        public float Rate { get; private set; } = 1f;

        public SharedClock(double baseOffset)
        {
            BaseOffset = baseOffset;
        }

        /// <summary>Offset (game time minus server clock) at the given server clock, in seconds.</summary>
        public double OffsetAt(double serverClock)
        {
            return BaseOffset + (Rate - 1d) * Math.Max(0d, serverClock - AnchorServerClock);
        }

        /// <summary>Shared game time (KSP universal time) at the given server clock.</summary>
        public double GameTimeAt(double serverClock)
        {
            return serverClock + OffsetAt(serverClock);
        }

        /// <summary>Changes the warp rate at the given server clock, keeping game time continuous.</summary>
        public void SetRate(float rate, double serverClock)
        {
            if (rate < 1f) rate = 1f;
            BaseOffset = OffsetAt(serverClock);
            AnchorServerClock = serverClock;
            Rate = rate;
        }

        /// <summary>Replaces the whole state (used by clients when the server broadcasts it).</summary>
        public void Load(double baseOffset, double anchorServerClock, float rate)
        {
            BaseOffset = baseOffset;
            AnchorServerClock = anchorServerClock;
            Rate = rate < 1f ? 1f : rate;
        }
    }
}
