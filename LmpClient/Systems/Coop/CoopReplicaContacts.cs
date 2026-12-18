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
        private static readonly Dictionary<Key, Pair> Separated = new Dictionary<Key, Pair>();
        private static readonly List<Key> Gone = new List<Key>();
        private static readonly Dictionary<Key, string> Reasons = new Dictionary<Key, string>();
        private static readonly Dictionary<Guid, Shape> Shapes = new Dictionary<Guid, Shape>();
        private static readonly HashSet<Guid> Seen = new HashSet<Guid>();
        private static readonly List<Guid> Forgotten = new List<Guid>();
        private static readonly List<Shape> Loaded = new List<Shape>();
        private static readonly List<Collider> Scratch = new List<Collider>();

        /// <summary>Test switch (harness "replicacontacts on|off"): off lets vessels flown elsewhere touch everything again.</summary>
        public static bool Enabled = true;

        /// <summary>A loaded vessel's solid colliders and where they are this physics step.</summary>
        private sealed class Shape
        {
            public Vessel Vessel;
            public readonly List<Collider> Colliders = new List<Collider>();
            /// <summary>Bumped whenever the set of colliders that take part in contacts changes.</summary>
            public int Version;
            public int PartCount = -1;
            public int Active;
            public bool HasBounds;
            public Bounds Bounds;
            public Vector3 LastCenter;
            /// <summary>How far the vessel can move in the coming physics step (its last step's move, or its speed).</summary>
            public float Reach;
            public bool Elsewhere;
            public int State = -1;
        }

        private sealed class Pair
        {
            public readonly PairLedger<Collider> Ledger = new PairLedger<Collider>();
            public int RemoteVersion, LocalVersion;
        }

        /// <summary>
        /// Called every physics step after the replicas were placed, before the step is simulated. Which game flies a
        /// vessel is what decides (its update lock), not whether its replica is being drawn at this instant: while
        /// KSP loads the other player's new EVA kerbal its replica flickers between drawn, not drawn, packed and
        /// unpacked for a fraction of a second. Every loaded vessel counts, packed or not: a packed vessel is out of
        /// the simulation but its colliders are still there, unmoving, and a dynamic body overlapping them is pushed
        /// out (the other player's kerbal, just loaded on rails onto our ship's ladder, shoved our ship over).
        ///
        /// A pair is separated in the step before it could first touch: when the two vessels' collider boxes, each
        /// grown by how far that vessel can move in one step, overlap. It is let go once they are apart by more than
        /// that again (one more step's motion of slack, so a pair hovering at the edge isn't switched every step).
        /// A separated pair is set again whenever either vessel's set of colliders changes (parts come and go; a
        /// collider switched off forgets what it ignored, Unity's documented rule) and whenever KSP rewrites the
        /// ignore table itself (<see cref="AfterKspRewroteIgnores"/>).
        /// </summary>
        public static void Tick()
        {
            var me = SettingsSys.SettingsSystem.CurrentSettings.PlayerName;
            var dt = Time.fixedDeltaTime;
            Loaded.Clear();
            Seen.Clear();
            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null) continue;
                if (!Shapes.TryGetValue(v.id, out var shape) || !ReferenceEquals(shape.Vessel, v))
                    Shapes[v.id] = shape = new Shape { Vessel = v };
                Seen.Add(v.id);
                Measure(shape, dt);
                shape.Elsewhere = FlownElsewhere(v, me);
                var state = (v.packed ? 1 : 0) | (shape.Elsewhere ? 2 : 0) | (v.parts.Count << 2);
                if (state != shape.State)
                {
                    if (shape.Elsewhere || (shape.State >= 0 && (shape.State & 2) != 0))
                        LunaLog.Log($"[Coop] Contacts: {v.vesselName} is {(v.packed ? "on rails" : "in physics")}, flown " +
                                    $"{(shape.Elsewhere ? "in the other game" : "here")}, {v.parts.Count} part(s), {shape.Active} collider(s)");
                    shape.State = state;
                }
                Loaded.Add(shape);
            }
            if (Shapes.Count != Seen.Count)
            {
                Forgotten.Clear();
                foreach (var id in Shapes.Keys)
                    if (!Seen.Contains(id)) Forgotten.Add(id);
                foreach (var id in Forgotten) Shapes.Remove(id);
            }

            Gone.Clear();
            foreach (var key in Separated.Keys)
            {
                string why = null;
                if (!Enabled) why = "switched off";
                else if (!Shapes.TryGetValue(key.Drawn, out var remote) || !Shapes.TryGetValue(key.Local, out var local)) why = "unloaded";
                else if (!Yields(remote, local)) why = remote.Elsewhere && !local.Elsewhere ? "the masses turned round" : "flown by someone else now";
                else if (!Near(remote, local, 2)) why = $"apart (reach {remote.Reach:F2}+{local.Reach:F2} m)";
                if (why == null) continue;
                Gone.Add(key);
                Reasons[key] = why;
            }
            foreach (var key in Gone) Release(key);
            if (!Enabled) return;

            ReportLeaks();

            foreach (var remote in Loaded)
            {
                if (!remote.Elsewhere || !remote.HasBounds) continue;
                foreach (var local in Loaded)
                {
                    if (local == remote || local.Elsewhere || !local.HasBounds) continue;
                    var key = new Key(remote.Vessel.id, local.Vessel.id);
                    var known = Separated.TryGetValue(key, out var pair);
                    if (known)
                    {
                        if (pair.RemoteVersion != remote.Version || pair.LocalVersion != local.Version) Separate(key, pair, remote, local);
                        continue;
                    }
                    if (Yields(remote, local) && Near(remote, local, 1))
                        Separate(key, Separated[key] = new Pair(), remote, local);
                }
            }
        }

        private static readonly HashSet<int> ReportedLeaks = new HashSet<int>();

        /// <summary>
        /// Diagnostics: a collider of a vessel flown elsewhere that touched a vessel it passes through (KSP's own
        /// collision record of the local parts), once per collider.
        /// </summary>
        private static void ReportLeaks()
        {
            foreach (var kv in Separated)
            {
                if (!Shapes.TryGetValue(kv.Key.Drawn, out var remote) || !Shapes.TryGetValue(kv.Key.Local, out var local)) continue;
                foreach (var part in local.Vessel.parts)
                {
                    if (part == null || part.currentCollisions == null) continue;
                    for (var i = 0; i < part.currentCollisions.Count; i++)
                    {
                        var c = part.currentCollisions.KeyAt(i);
                        if (c == null) continue;
                        var owner = FlightGlobals.GetPartUpwardsCached(c.gameObject);
                        if (owner == null || owner.vessel != remote.Vessel || !ReportedLeaks.Add(c.GetInstanceID())) continue;
                        LunaLog.Log($"[Coop] Contacts: {remote.Vessel.vesselName}'s collider {c.name} touched {part.partInfo.title} of " +
                                    $"{local.Vessel.vesselName} although they pass through each other (known={remote.Colliders.Contains(c)}, " +
                                    $"packed={remote.Vessel.packed})");
                    }
                }
            }
        }

        private static bool Yields(Shape remote, Shape local) =>
            remote.Elsewhere && !local.Elsewhere &&
            ContactRule.DrawnYields(remote.Vessel.GetTotalMass(), remote.Vessel.id, local.Vessel.GetTotalMass(), local.Vessel.id);

        /// <summary>The two can touch within <paramref name="steps"/> physics steps.</summary>
        private static bool Near(Shape a, Shape b, int steps)
        {
            var grow = 2 * (steps * (a.Reach + b.Reach) + Physics.defaultContactOffset);
            var box = a.Bounds;
            box.Expand(grow);
            return box.Intersects(b.Bounds);
        }

        private static readonly Collider[] Hits = new Collider[256];

        /// <summary>
        /// A part of <paramref name="b"/> comes within about <paramref name="margin"/> metres of one of
        /// <paramref name="a"/>'s colliders: each of a's colliders, grown by the margin, tested against b's actual
        /// collider shapes. (The vessels' boxes, as measured in this physics step's <see cref="Tick"/>, only rule
        /// out pairs that are far apart: a rocket's box spans its launch clamps, and a kerbal standing metres from
        /// the rocket is inside it.)
        /// </summary>
        public static bool Within(Vessel a, Vessel b, float margin) => Nearest(a, b, margin, out _, out _);

        /// <summary><see cref="Within"/>, naming the first of a's colliders found near one of b's.</summary>
        public static bool Nearest(Vessel a, Vessel b, float margin, out Collider ours, out Collider theirs)
        {
            ours = theirs = null;
            if (a == null || b == null || !Shapes.TryGetValue(a.id, out var sa) || !Shapes.TryGetValue(b.id, out var sb)) return false;
            if (!sa.HasBounds || !sb.HasBounds || !ReferenceEquals(sa.Vessel, a) || !ReferenceEquals(sb.Vessel, b)) return false;
            var box = sa.Bounds;
            box.Expand(2 * margin);
            if (!box.Intersects(sb.Bounds)) return false;

            var grow = new Vector3(margin, margin, margin);
            foreach (var c in sa.Colliders)
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                var cb = c.bounds;
                var n = Physics.OverlapBoxNonAlloc(cb.center, cb.extents + grow, Hits, Quaternion.identity, Physics.AllLayers, QueryTriggerInteraction.Ignore);
                for (var i = 0; i < n; i++)
                {
                    var owner = FlightGlobals.GetPartUpwardsCached(Hits[i].gameObject);
                    if (owner == null || owner.vessel != b) continue;
                    ours = c;
                    theirs = Hits[i];
                    return true;
                }
            }
            return false;
        }

        /// <summary>The vessel's colliders (rebuilt when its parts change), their box, and its reach in one step.</summary>
        private static void Measure(Shape shape, float dt)
        {
            var v = shape.Vessel;
            if (v.parts.Count != shape.PartCount)
            {
                shape.PartCount = v.parts.Count;
                shape.Colliders.Clear();
                foreach (var part in v.parts)
                {
                    if (part == null) continue;
                    part.GetComponentsInChildren(true, Scratch);
                    foreach (var c in Scratch)
                        if (c != null && !c.isTrigger) shape.Colliders.Add(c);
                }
                shape.Version++;
            }

            var active = 0;
            var first = true;
            var bounds = new Bounds();
            foreach (var c in shape.Colliders)
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                active++;
                if (first) bounds = c.bounds;
                else bounds.Encapsulate(c.bounds);
                first = false;
            }
            if (active != shape.Active)
            {
                shape.Active = active;
                shape.Version++;
            }

            var moved = shape.HasBounds && !first ? (bounds.center - shape.LastCenter).magnitude : 0f;
            var speed = v.packed || v.rootPart == null || v.rootPart.rb == null ? 0f : v.rootPart.rb.velocity.magnitude * dt;
            shape.Reach = Mathf.Max(moved, speed);
            shape.HasBounds = !first;
            if (!first)
            {
                shape.Bounds = bounds;
                shape.LastCenter = bounds.center;
            }
        }

        /// <summary>The other player's game flies (simulates) this vessel.</summary>
        private static bool FlownElsewhere(Vessel v, string me) =>
            Lock.LockSystem.LockQuery.UpdateLockExists(v.id) && !Lock.LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me);

        public static void ReleaseAll()
        {
            Gone.Clear();
            Gone.AddRange(Separated.Keys);
            foreach (var key in Gone) Release(key);
            Shapes.Clear();
        }

        private static void Separate(Key key, Pair pair, Shape remote, Shape local)
        {
            var isNew = pair.Ledger.Count == 0;
            foreach (var a in remote.Colliders)
            foreach (var b in local.Colliders)
            {
                if (a == null || b == null) continue;
                Physics.IgnoreCollision(a, b, true);
                pair.Ledger.Add(a, b);
            }
            pair.RemoteVersion = remote.Version;
            pair.LocalVersion = local.Version;
            if (!isNew)
                LunaLog.Log($"[Coop] {remote.Vessel.vesselName} still passes through {local.Vessel.vesselName}: set again after their " +
                            $"colliders changed ({remote.Active} and {local.Active} active)");
            if (isNew)
                LunaLog.Log($"[Coop] {remote.Vessel.vesselName} (flown in the other game, {remote.Vessel.GetTotalMass():F2} t) passes through " +
                            $"{local.Vessel.vesselName} ({local.Vessel.GetTotalMass():F2} t): their contact is simulated in the other game " +
                            $"({pair.Ledger.Count} collider pairs)");
        }

        /// <summary>
        /// KSP's own collision manager has just rewritten the ignore table of every pair of loaded vessels: parts of
        /// different vessels collide, so it told Unity to let every such pair of colliders touch, wiping our
        /// separation. KSP does this when a vessel loads or goes off rails, when parts couple or decouple and when a
        /// kerbal goes on EVA or boards, inside its own physics-step code, after this game placed the replicas and
        /// before the step is simulated: the other player's kerbal, loaded next to our ship, hit it in that very
        /// step. Called right after KSP's rewrite (Harmony postfix), so the separation holds for the step about to be
        /// simulated.
        /// </summary>
        public static void AfterKspRewroteIgnores()
        {
            if (Separated.Count == 0) return;
            var count = 0;
            foreach (var pair in Separated.Values)
            {
                count += pair.Ledger.Count;
                pair.Ledger.ForEach((a, b) =>
                {
                    if (a != null && b != null) Physics.IgnoreCollision(a, b, true);
                });
            }
            LunaLog.Log($"[Coop] KSP reset which colliders of different vessels touch; {Separated.Count} pair(s) of vessels kept passing " +
                        $"through each other ({count} collider pairs set again)");
        }

        private static void Release(Key key)
        {
            if (!Separated.TryGetValue(key, out var pair)) return;
            Separated.Remove(key);
            var count = pair.Ledger.Count;
            pair.Ledger.Drain((a, b) =>
            {
                if (a != null && b != null) Physics.IgnoreCollision(a, b, false);
            });
            Reasons.TryGetValue(key, out var why);
            Reasons.Remove(key);
            LunaLog.Log($"[Coop] Vessels {key.Drawn} and {key.Local} touch each other here again ({count} collider pairs; {why ?? "reset"})");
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
