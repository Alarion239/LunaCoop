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
        /// <summary>Maximum increase of the delay per second of playback (seconds per second).</summary>
        public double SlewPerSecond = 0.1;
        /// <summary>Maximum decrease of the delay per second of playback; slower, since a too-long delay is harmless.</summary>
        public double SlewDownPerSecond = 0.05;
        /// <summary>The delay only moves when it is further than this from the target, so jitter never wobbles it.</summary>
        public double Deadband = 0.015;
        /// <summary>EWMA weight of a new sample.</summary>
        public double Alpha = 0.05;
        /// <summary>
        /// A sample further than max(OutlierMin, OutlierDeviations x deviation) from the mean is an outlier (a stall,
        /// a clock correction on either side) and is not averaged in, so one hiccup cannot inflate the delay for long.
        /// </summary>
        public double OutlierMin = 0.3;
        public double OutlierDeviations = 6;
        /// <summary>This many outliers in a row mean the lag really changed: start over from the new value.</summary>
        public int RegimeChangeCount = 12;

        private bool _initialized;
        private double _mean;
        private double _dev;
        private int _samples;
        private int _outliersInRow;
        private double _outlierSum;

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
                _samples = 1;
                Delay = Target;
                return;
            }

            var diff = lag - _mean;
            if (_samples >= 10 && Math.Abs(diff) > Math.Max(OutlierMin, OutlierDeviations * _dev))
            {
                _outliersInRow++;
                _outlierSum += lag;
                if (_outliersInRow < RegimeChangeCount) return;
                // The lag has moved for good (e.g. one game's clock was corrected): adopt it.
                _mean = _outlierSum / _outliersInRow;
                _dev = 0.01;
                _samples = 1;
                _outliersInRow = 0;
                _outlierSum = 0;
                return;
            }

            _outliersInRow = 0;
            _outlierSum = 0;
            _samples++;
            _mean += Alpha * diff;
            _dev += Alpha * (Math.Abs(diff) - _dev);
        }

        /// <summary>
        /// Moves <see cref="Delay"/> toward <see cref="Target"/> when it is outside the deadband: up by at most
        /// SlewPerSecond * dt, down by at most SlewDownPerSecond * dt. Holding it constant otherwise keeps playback smooth.
        /// </summary>
        public void Update(double dt)
        {
            if (!_initialized) return;
            dt = Math.Max(0, dt);
            var target = Target;
            if (target > Delay + Deadband)
                Delay = Math.Min(target, Delay + SlewPerSecond * dt);
            else if (target < Delay - Deadband)
                Delay = Math.Max(target, Delay - SlewDownPerSecond * dt);
        }

        public void Reset()
        {
            _initialized = false;
            _mean = 0;
            _dev = 0;
            _samples = 0;
            _outliersInRow = 0;
            _outlierSum = 0;
            Delay = 0.1;
        }

        private double Clamp(double v) => Math.Max(MinDelay, Math.Min(MaxDelay, v));
    }
}
