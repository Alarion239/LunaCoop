using System;
using System.Collections.Generic;

namespace LmpCommon.Coop
{
    /// <summary>
    /// LunaCoop: remembers unordered pairs (of colliders that were told not to touch) so that they can be put back
    /// exactly once. Adding a pair twice, in either order, keeps one entry.
    /// </summary>
    public sealed class PairLedger<T> where T : class
    {
        private readonly HashSet<Pair> _pairs = new HashSet<Pair>();
        private readonly List<Pair> _order = new List<Pair>();

        public int Count => _pairs.Count;

        /// <summary>Records the pair; false if it was already recorded.</summary>
        public bool Add(T a, T b)
        {
            if (a == null || b == null || ReferenceEquals(a, b)) return false;
            var p = new Pair(a, b);
            if (!_pairs.Add(p)) return false;
            _order.Add(p);
            return true;
        }

        public bool Contains(T a, T b) => a != null && b != null && _pairs.Contains(new Pair(a, b));

        /// <summary>Hands every recorded pair to <paramref name="visit"/> (in the order added), keeping them all.</summary>
        public void ForEach(Action<T, T> visit)
        {
            foreach (var p in _order) visit(p.A, p.B);
        }

        /// <summary>Hands every recorded pair to <paramref name="undo"/> (in the order added) and forgets them all.</summary>
        public void Drain(Action<T, T> undo)
        {
            foreach (var p in _order) undo(p.A, p.B);
            _order.Clear();
            _pairs.Clear();
        }

        private readonly struct Pair : IEquatable<Pair>
        {
            public readonly T A;
            public readonly T B;

            public Pair(T a, T b)
            {
                A = a;
                B = b;
            }

            public bool Equals(Pair other) =>
                (EqualityComparer<T>.Default.Equals(A, other.A) && EqualityComparer<T>.Default.Equals(B, other.B)) ||
                (EqualityComparer<T>.Default.Equals(A, other.B) && EqualityComparer<T>.Default.Equals(B, other.A));

            public override bool Equals(object obj) => obj is Pair p && Equals(p);

            // Symmetric, so (a, b) and (b, a) land in the same bucket.
            public override int GetHashCode() =>
                EqualityComparer<T>.Default.GetHashCode(A) ^ EqualityComparer<T>.Default.GetHashCode(B);
        }
    }
}
