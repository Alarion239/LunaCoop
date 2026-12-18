using LmpCommon.Coop;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: a kerbal drawn from the other player's stream does not touch the vessels around it in this game.
    ///
    /// The replica's parts are placed where the stream says at every physics step. Where that overlaps a ship this
    /// game simulates (the other player's kerbal standing on our ship, a few centimetres apart in the two games),
    /// the physics engine pushes the two apart, and the replica is put straight back: the push lands on our ship
    /// fifty times a second, which made it jump and spin. The contact is the other game's to simulate (its kerbal
    /// stands on its copy of our ship); here the kerbal only needs to be shown. Collisions come back the moment the
    /// kerbal is no longer drawn from the stream (its controls passed to this player).
    /// </summary>
    public static class CoopReplicaContacts
    {
        private const float RefreshEvery = 0.25f;
        private const float Range = 200f;

        private static readonly Dictionary<Guid, PairLedger<Collider>> Separated = new Dictionary<Guid, PairLedger<Collider>>();
        private static readonly List<Collider> Mine = new List<Collider>();
        private static readonly List<Collider> Theirs = new List<Collider>();
        private static readonly List<Collider> Scratch = new List<Collider>();
        private static readonly List<Guid> Gone = new List<Guid>();
        private static float _nextRefresh;

        /// <summary>Test switch (harness "kerbalcontacts on|off"): off lets drawn kerbals touch everything again.</summary>
        public static bool Enabled = true;

        /// <summary>Called every physics step after the replicas were placed.</summary>
        public static void Tick(Dictionary<Guid, CoopReplicaSystem.Replica> replicas)
        {
            var now = Time.realtimeSinceStartup;
            var due = now >= _nextRefresh;
            if (due) _nextRefresh = now + RefreshEvery;

            foreach (var r in replicas.Values)
            {
                var vessel = r.Driving ? r.FlyByWireVessel : null;
                if (!Enabled || vessel == null || !vessel.loaded || vessel.packed || !vessel.isEVA)
                {
                    Release(r.VesselId);
                    continue;
                }
                // Colliders reset their ignore list when they are switched off and on, and parts come and go:
                // refresh a few times a second (at once for a kerbal that just started being drawn).
                if (due || !Separated.ContainsKey(r.VesselId))
                    Separate(r.VesselId, vessel);
            }

            Gone.Clear();
            foreach (var id in Separated.Keys)
                if (!replicas.ContainsKey(id)) Gone.Add(id);
            foreach (var id in Gone) Release(id);
        }

        public static void ReleaseAll()
        {
            Gone.Clear();
            Gone.AddRange(Separated.Keys);
            foreach (var id in Gone) Release(id);
        }

        private static void Separate(Guid id, Vessel kerbal)
        {
            if (!Separated.TryGetValue(id, out var ledger))
                Separated[id] = ledger = new PairLedger<Collider>();
            Collect(kerbal, Mine);
            if (Mine.Count == 0) return;
            var added = 0;
            var near = 0;
            foreach (var other in FlightGlobals.VesselsLoaded)
            {
                if (other == null || other == kerbal || other.packed) continue;
                if ((other.transform.position - kerbal.transform.position).sqrMagnitude > Range * Range) continue;
                near++;
                Collect(other, Theirs);
                foreach (var a in Mine)
                foreach (var b in Theirs)
                {
                    Physics.IgnoreCollision(a, b, true);
                    if (ledger.Add(a, b)) added++;
                }
            }
            if (added > 0)
                LunaLog.Log($"[Coop] {kerbal.vesselName} (drawn from the stream) no longer touches {near} vessel(s) near it ({ledger.Count} collider pairs)");
        }

        private static void Release(Guid id)
        {
            if (!Separated.TryGetValue(id, out var ledger)) return;
            Separated.Remove(id);
            var count = ledger.Count;
            ledger.Drain((a, b) =>
            {
                if (a != null && b != null) Physics.IgnoreCollision(a, b, false);
            });
            if (count > 0) LunaLog.Log($"[Coop] Kerbal {id} touches the vessels around it again ({count} collider pairs)");
        }

        private static void Collect(Vessel vessel, List<Collider> into)
        {
            into.Clear();
            foreach (var part in vessel.parts)
            {
                if (part == null) continue;
                part.GetComponentsInChildren(true, Scratch);
                foreach (var c in Scratch)
                    if (c != null && !c.isTrigger) into.Add(c);
            }
        }
    }
}
