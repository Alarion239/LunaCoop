using LmpCommon.Coop;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: which game simulates a contact between two vessels that two different games fly.
    ///
    /// A vessel drawn from the other player's stream is put where the stream says at every physics step. Its
    /// contacts with a vessel this game simulates are not real contacts: the physics engine pushes the two apart and
    /// the drawn one is put straight back, so the push lands on our vessel every step (the other player's kerbal,
    /// standing a few centimetres off in the two games, made a landed ship jump and spin). Each such contact must be
    /// simulated in exactly one of the two games, with the other vessel as a solid, unmoving obstacle there.
    ///
    /// The rule: the lighter vessel yields. In the game that flies the lighter vessel, the heavier one is drawn and
    /// the lighter one bumps into it, stands on it and is pushed by it, as it would be by a far heavier body. In the
    /// game that flies the heavier vessel, the drawn lighter one passes through it, and its effect arrives through the
    /// stream. Both games apply the same rule to the same pair, so a contact is never simulated twice or not at all.
    /// Contacts come back the moment the other game no longer flies the vessel (its controls passed to this player),
    /// or when the masses turn the other way round (fuel burnt, parts dropped).
    /// </summary>
    public static class CoopReplicaContacts
    {
        private const float RefreshEvery = 0.25f;
        /// <summary>How close (between the vessels' bounding boxes) a pair has to be to be considered.</summary>
        private const float Margin = 10f;

        private static readonly Dictionary<Key, PairLedger<Collider>> Separated = new Dictionary<Key, PairLedger<Collider>>();
        private static readonly HashSet<Key> Wanted = new HashSet<Key>();
        private static readonly List<Key> Gone = new List<Key>();
        /// <summary>Per loaded vessel, what its contacts were last sorted out for: on rails, flown elsewhere, parts.</summary>
        private static readonly Dictionary<Guid, int> States = new Dictionary<Guid, int>();
        private static readonly HashSet<Guid> Seen = new HashSet<Guid>();
        private static readonly List<Guid> Forgotten = new List<Guid>();
        private static readonly List<Vessel> Remote = new List<Vessel>();
        private static readonly List<Collider> Drawn = new List<Collider>();
        private static readonly List<Collider> Local = new List<Collider>();
        private static readonly List<Collider> Scratch = new List<Collider>();
        private static readonly List<Collider> Scratch2 = new List<Collider>();
        private static float _nextRefresh;

        /// <summary>Test switch (harness "replicacontacts on|off"): off lets vessels flown elsewhere touch everything again.</summary>
        public static bool Enabled = true;

        /// <summary>
        /// Called every physics step after the replicas were placed. Which game flies a vessel is what decides (its
        /// update lock), not whether its replica is being drawn at this instant: while KSP loads the other player's
        /// new EVA kerbal its replica flickers between drawn, not drawn, packed and unpacked for a fraction of a
        /// second. Every loaded vessel counts, packed or not: a packed vessel is out of the simulation but its
        /// colliders are still there, unmoving, and a dynamic body overlapping them is pushed out (the other player's
        /// kerbal, just loaded on rails onto our ship's ladder, shoved our ship over).
        ///
        /// A vessel that appeared, changed hands, went on or off the rails or changed its parts since it was last
        /// looked at is handled at once, before the physics step that would first push it into what it overlaps.
        /// Everything is checked again a few times a second, because vessels move closer and colliders that are
        /// switched off and on forget what they ignored.
        /// </summary>
        public static void Tick()
        {
            var me = SettingsSys.SettingsSystem.CurrentSettings.PlayerName;
            var now = Time.realtimeSinceStartup;
            var due = now >= _nextRefresh;
            var changed = false;
            Remote.Clear();
            Seen.Clear();
            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null) continue;
                var elsewhere = FlownElsewhere(v, me);
                if (elsewhere) Remote.Add(v);
                var state = (v.packed ? 1 : 0) | (elsewhere ? 2 : 0) | (v.parts.Count << 2);
                Seen.Add(v.id);
                if (!States.TryGetValue(v.id, out var last) || last != state)
                {
                    States[v.id] = state;
                    changed = true;
                    if (elsewhere || (last & 2) != 0)
                    {
                        Collect(v, Scratch2);
                        LunaLog.Log($"[Coop] Contacts: {v.vesselName} is {(v.packed ? "on rails" : "in physics")}, flown " +
                                    $"{(elsewhere ? "in the other game" : "here")}, {v.parts.Count} part(s), {Scratch2.Count} collider(s)");
                    }
                }
            }
            if (States.Count != Seen.Count)
            {
                Forgotten.Clear();
                foreach (var id in States.Keys)
                    if (!Seen.Contains(id)) Forgotten.Add(id);
                foreach (var id in Forgotten) States.Remove(id);
            }
            if (!due && !changed) return;
            if (due) _nextRefresh = now + RefreshEvery;

            Wanted.Clear();
            if (Enabled)
            {
                foreach (var remote in Remote)
                {
                    var remoteMass = remote.GetTotalMass();
                    var remoteBounds = Collect(remote, Drawn);
                    if (Drawn.Count == 0) continue;
                    remoteBounds.Expand(Margin);

                    foreach (var local in FlightGlobals.VesselsLoaded)
                    {
                        if (local == null || local == remote || FlownElsewhere(local, me)) continue;
                        if (!ContactRule.DrawnYields(remoteMass, remote.id, local.GetTotalMass(), local.id)) continue;
                        var localBounds = Collect(local, Local);
                        if (Local.Count == 0 || !remoteBounds.Intersects(localBounds)) continue;

                        var key = new Key(remote.id, local.id);
                        Wanted.Add(key);
                        Separate(key, remote, local);
                    }
                }
            }

            Gone.Clear();
            foreach (var key in Separated.Keys)
                if (!Wanted.Contains(key)) Gone.Add(key);
            foreach (var key in Gone) Release(key);
        }

        /// <summary>The other player's game flies (simulates) this vessel.</summary>
        private static bool FlownElsewhere(Vessel v, string me) =>
            Lock.LockSystem.LockQuery.UpdateLockExists(v.id) && !Lock.LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me);

        public static void ReleaseAll()
        {
            States.Clear();
            Gone.Clear();
            Gone.AddRange(Separated.Keys);
            foreach (var key in Gone) Release(key);
        }

        private static void Separate(Key key, Vessel drawn, Vessel local)
        {
            var isNew = !Separated.TryGetValue(key, out var ledger);
            if (isNew) Separated[key] = ledger = new PairLedger<Collider>();
            foreach (var a in Drawn)
            foreach (var b in Local)
            {
                Physics.IgnoreCollision(a, b, true);
                ledger.Add(a, b);
            }
            if (isNew)
                LunaLog.Log($"[Coop] {drawn.vesselName} (flown in the other game, {drawn.GetTotalMass():F2} t) passes through " +
                            $"{local.vesselName} ({local.GetTotalMass():F2} t): their contact is simulated in the other game " +
                            $"({ledger.Count} collider pairs)");
        }

        private static void Release(Key key)
        {
            if (!Separated.TryGetValue(key, out var ledger)) return;
            Separated.Remove(key);
            var count = ledger.Count;
            ledger.Drain((a, b) =>
            {
                if (a != null && b != null) Physics.IgnoreCollision(a, b, false);
            });
            LunaLog.Log($"[Coop] Vessels {key.Drawn} and {key.Local} touch each other here again ({count} collider pairs)");
        }

        /// <summary>The vessel's solid colliders, and the box around them.</summary>
        private static Bounds Collect(Vessel vessel, List<Collider> into)
        {
            into.Clear();
            var bounds = new Bounds(vessel.transform.position, Vector3.zero);
            var first = true;
            foreach (var part in vessel.parts)
            {
                if (part == null) continue;
                part.GetComponentsInChildren(true, Scratch);
                foreach (var c in Scratch)
                {
                    if (c == null || c.isTrigger) continue;
                    into.Add(c);
                    if (first) bounds = c.bounds;
                    else bounds.Encapsulate(c.bounds);
                    first = false;
                }
            }
            return bounds;
        }

        private readonly struct Key : IEquatable<Key>
        {
            public readonly Guid Drawn;
            public readonly Guid Local;
            public Key(Guid drawn, Guid local) { Drawn = drawn; Local = local; }
            public bool Equals(Key other) => Drawn == other.Drawn && Local == other.Local;
            public override bool Equals(object obj) => obj is Key k && Equals(k);
            public override int GetHashCode() => Drawn.GetHashCode() * 397 ^ Local.GetHashCode();
        }
    }
}
