using System;
using System.Collections.Generic;

namespace LmpCommon.Coop
{
    /// <summary>
    /// A KSP warp level: rails ("high") warp or physics ("low") warp, with KSP's rate index (0 = 1x).
    /// </summary>
    public struct WarpLevel : IEquatable<WarpLevel>
    {
        public bool Physics;
        public int Index;

        public static WarpLevel Normal => new WarpLevel { Physics = false, Index = 0 };
        public static WarpLevel Rails(int index) => index <= 0 ? Normal : new WarpLevel { Physics = false, Index = index };
        public static WarpLevel PhysicsWarp(int index) => index <= 0 ? Normal : new WarpLevel { Physics = true, Index = index };

        public bool IsNormal => Index <= 0;

        public bool Equals(WarpLevel other) => (IsNormal && other.IsNormal) || (Physics == other.Physics && Index == other.Index);
        public override bool Equals(object obj) => obj is WarpLevel other && Equals(other);
        public override int GetHashCode() => IsNormal ? 0 : (Index * 2 + (Physics ? 1 : 0));
        public static bool operator ==(WarpLevel a, WarpLevel b) => a.Equals(b);
        public static bool operator !=(WarpLevel a, WarpLevel b) => !a.Equals(b);
        public override string ToString() => IsNormal ? "1x" : (Physics ? $"physics[{Index}]" : $"rails[{Index}]");
    }

    /// <summary>
    /// Decides the one warp level shared by every player: the latest request from anyone,
    /// clamped to the lowest limit any player currently allows.
    /// </summary>
    public sealed class WarpArbiter
    {
        private struct Limits
        {
            public int MaxRails;
            public int MaxPhysics;
        }

        private readonly Dictionary<string, Limits> _limits = new Dictionary<string, Limits>();
        private WarpLevel _requested = WarpLevel.Normal;

        public WarpLevel Effective { get; private set; } = WarpLevel.Normal;
        public string LimitingPlayer { get; private set; }
        public string RequestedBy { get; private set; }
        public WarpLevel Requested => _requested;

        public IEnumerable<string> Players => _limits.Keys;

        public void SetPlayerLimits(string player, int maxRails, int maxPhysics)
        {
            _limits[player] = new Limits { MaxRails = Math.Max(0, maxRails), MaxPhysics = Math.Max(0, maxPhysics) };
        }

        public void RemovePlayer(string player)
        {
            _limits.Remove(player);
        }

        public void Request(string player, WarpLevel level)
        {
            _requested = level;
            RequestedBy = player;
        }

        /// <summary>Recomputes <see cref="Effective"/>. Returns true when it changed.</summary>
        public bool Recompute()
        {
            var previous = Effective;
            var previousLimiter = LimitingPlayer;

            if (_requested.IsNormal || _limits.Count == 0)
            {
                Effective = WarpLevel.Normal;
                LimitingPlayer = null;
                return previous != Effective || previousLimiter != LimitingPlayer;
            }

            var index = _requested.Index;
            string limiter = null;
            foreach (var kv in _limits)
            {
                var max = _requested.Physics ? kv.Value.MaxPhysics : kv.Value.MaxRails;
                if (max < index)
                {
                    index = max;
                    limiter = kv.Key;
                }
            }

            Effective = _requested.Physics ? WarpLevel.PhysicsWarp(index) : WarpLevel.Rails(index);
            LimitingPlayer = limiter;
            return previous != Effective || previousLimiter != LimitingPlayer;
        }
    }
}
