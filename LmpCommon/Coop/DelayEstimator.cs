using System;

namespace LmpCommon.Coop
{
    /// <summary>
    /// Chooses how far in the past remote vessels are drawn. Each packet's lag
    /// (local game time at arrival minus the snapshot's game time) includes network delay, jitter and any small clock
    /// difference between the two games, so basing the delay on it handles all three. The delay is
    /// mean + 2 x mean deviation + one send interval, clamped, and slewed slowly so playback never jumps.
    /// </summary>
    public sealed class DelayEstimator
    {
        public double MinDelay = 0.05;
        public double MaxDelay = 1.0;
        /// <summary>Maximum change of the delay per second of playback (seconds per second).</summary>
        public double SlewPerSecond = 0.1;
        /// <summary>EWMA weight of a new sample.</summary>
        public double Alpha = 0.05;

        private bool _initialized;
        private double _mean;
        private double _dev;

        public double SendInterval { get; set; } = 0.04;
        public double MeanLag => _mean;
        public double LagDeviation => _dev;
        public double Delay { get; private set; } = 0.1;
        public double Target => Clamp(_mean + 2 * _dev + SendInterval);

        public void AddSample(double lag)
        {
            if (!_initialized)
            {
                _initialized = true;
                _mean = lag;
                _dev = 0.01;
                Delay = Target;
                return;
            }

            var diff = lag - _mean;
            _mean += Alpha * diff;
            _dev += Alpha * (Math.Abs(diff) - _dev);
        }

        /// <summary>Moves <see cref="Delay"/> toward <see cref="Target"/>, by at most SlewPerSecond * dt.</summary>
        public void Update(double dt)
        {
            if (!_initialized) return;
            var target = Target;
            var step = SlewPerSecond * Math.Max(0, dt);
            if (Math.Abs(target - Delay) <= step) Delay = target;
            else Delay += Math.Sign(target - Delay) * step;
        }

        public void Reset()
        {
            _initialized = false;
            _mean = 0;
            _dev = 0;
            Delay = 0.1;
        }

        private double Clamp(double v) => Math.Max(MinDelay, Math.Min(MaxDelay, v));
    }
}
