using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.VesselUtilities;
using LmpCommon.Coop;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: while a vessel this player flies touches a vessel the other game simulates, this game simulates both
    /// (see <see cref="HoldRule"/>). It takes the other vessel's update lock and leaves its control lock alone: the
    /// other player still flies it, their inputs reach this game over the co-op cockpit stream
    /// (<see cref="CoopReplicaSystem"/> feeds them in) and they watch it drawn from this game's stream. Once the two
    /// have been apart for <see cref="HoldRule.LetGoAfter"/>, the pilot is asked to simulate it again
    /// (<c>CoopControlKind.Return</c>); a vessel nobody flies simply stays simulated here.
    ///
    /// Only the game whose player's own vessel is the lighter of the pair takes the other one, and never an EVA
    /// kerbal (its controls are not forwardable), so two games never take the same vessel for the same contact. A
    /// vessel the other game already simulates for its own player's vessel touching it is left to that game.
    /// </summary>
    public static class CoopHold
    {
        private sealed class Hold
        {
            public HoldTracker Tracker = new HoldTracker();
            public Guid Toucher;
        }

        private static readonly Dictionary<Guid, Hold> Holds = new Dictionary<Guid, Hold>();
        private static readonly List<Guid> Dropped = new List<Guid>();

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        /// <summary>
        /// This game simulates the vessel and another player flies it: its controls are the pilot's, fed in from their
        /// cockpit stream, and its cockpit is not this game's to send.
        /// </summary>
        public static bool SimulatesForPilot(Guid vesselId)
        {
            if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(vesselId, Me)) return false;
            var pilot = LockSystem.LockQuery.GetControlLockOwner(vesselId);
            return !string.IsNullOrEmpty(pilot) && pilot != Me;
        }

        /// <summary>This player flies the vessel and the other game simulates it (it is holding it).</summary>
        public static bool PilotedHereSimulatedElsewhere(Guid vesselId) =>
            LockSystem.LockQuery.ControlLockBelongsToPlayer(vesselId, Me) &&
            LockSystem.LockQuery.UpdateLockExists(vesselId) && !LockSystem.LockQuery.UpdateLockBelongsToPlayer(vesselId, Me);

        public static void Reset() => Holds.Clear();

        static CoopHold()
        {
            CoopDev.CoopDevCommands.Handlers += DevCommand;
        }

        /// <summary>Harness "holds": the vessels this game simulates for another pilot, and the controls applied to them.</summary>
        private static bool DevCommand(string verb, string arg, out string result)
        {
            result = null;
            if (verb != "holds") return false;
            var lines = new List<string>();
            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null) continue;
                if (SimulatesForPilot(v.id))
                    lines.Add($"{v.vesselName}: simulated here for {LockSystem.LockQuery.GetControlLockOwner(v.id)}, throttle " +
                              $"{v.ctrlState.mainThrottle:F2}, pitch {v.ctrlState.pitch:F2}, SAS {v.ActionGroups[KSPActionGroup.SAS]}, " +
                              $"lights {v.ActionGroups[KSPActionGroup.Light]}, tracked {Holds.ContainsKey(v.id)}");
                else if (PilotedHereSimulatedElsewhere(v.id))
                    lines.Add($"{v.vesselName}: flown here, simulated in {LockSystem.LockQuery.GetUpdateLockOwner(v.id)}'s game");
            }
            result = lines.Count == 0 ? "no holds" : string.Join(" | ", lines.ToArray());
            return true;
        }

        /// <summary>Called every physics step after <see cref="CoopReplicaContacts.Tick"/> measured the vessels.</summary>
        public static void Tick()
        {
            var me = Me;
            var mine = FlightGlobals.ActiveVessel;
            var canHold = mine != null && mine.loaded && CoopReplicaSystem.CoopActive &&
                          LockSystem.LockQuery.ControlLockBelongsToPlayer(mine.id, me) &&
                          LockSystem.LockQuery.UpdateLockBelongsToPlayer(mine.id, me);
            var now = Time.realtimeSinceStartup;

            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null || v == mine) continue;
                var known = Holds.TryGetValue(v.id, out var hold);
                if (known && hold.Tracker.Held && !LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me))
                {
                    // Taken back (the pilot took it, or the lock passed on when someone left): nothing to give back.
                    LunaLog.Log($"[Coop] {v.vesselName} is simulated in {LockSystem.LockQuery.GetUpdateLockOwner(v.id) ?? "no"} game now; no longer holding it");
                    Holds.Remove(v.id);
                    continue;
                }

                if (!known && SimulatesForPilot(v.id))
                {
                    // Simulated here for its pilot with no hold behind it (a give-back the pilot's game did not act on,
                    // or one this game forgot across a reload): the same rule applies, kept while touching, else given back.
                    Holds[v.id] = hold = new Hold { Toucher = canHold ? mine.id : Guid.Empty, Tracker = new HoldTracker(true) };
                    known = true;
                }

                var near = canHold && (!known || hold.Toucher == mine.id) && Wants(v, mine, known ? HoldRule.KeepWithin : HoldRule.TakeWithin);
                if (!known)
                {
                    if (!near) continue;
                    var owner = LockSystem.LockQuery.GetUpdateLockOwner(v.id);
                    if (string.IsNullOrEmpty(owner) || owner == me || OwnerHoldsItItself(v, owner)) continue;
                    Holds[v.id] = hold = new Hold { Toucher = mine.id };
                }

                switch (hold.Tracker.Step(near, now))
                {
                    case 1:
                        Take(v, mine);
                        break;
                    case -1:
                        LetGo(v);
                        Holds.Remove(v.id);
                        break;
                }
            }

            if (Holds.Count == 0) return;
            Dropped.Clear();
            foreach (var id in Holds.Keys)
            {
                var v = FlightGlobals.FindVessel(id);
                if (v == null || !v.loaded) Dropped.Add(id);
            }
            foreach (var id in Dropped) Holds.Remove(id);
        }

        /// <summary><paramref name="mine"/> is near <paramref name="v"/> and is the one whose game should simulate both.</summary>
        private static bool Wants(Vessel v, Vessel mine, float within) =>
            HoldRule.ShouldHold(v.isEVA, v.GetTotalMass(), v.id, mine.GetTotalMass(), mine.id) &&
            CoopReplicaContacts.Within(mine, v, within);

        /// <summary>
        /// The game simulating <paramref name="v"/> has its own reason to: its player's vessel (not <paramref name="v"/>
        /// itself) is near it and would hold it by the same rule. Then it stays there; the first to touch keeps it.
        /// </summary>
        private static bool OwnerHoldsItItself(Vessel v, string owner)
        {
            foreach (var w in FlightGlobals.VesselsLoaded)
            {
                if (w == null || w == v || LockSystem.LockQuery.GetControlLockOwner(w.id) != owner) continue;
                if (Wants(v, w, HoldRule.KeepWithin)) return true;
            }
            return false;
        }

        private static void Take(Vessel v, Vessel mine)
        {
            var owner = LockSystem.LockQuery.GetUpdateLockOwner(v.id);
            var pilot = LockSystem.LockQuery.GetControlLockOwner(v.id);
            // As LMP does when the controls of a vessel arrive: whatever the other game's LMP sync had queued for it
            // (positions, flight states, part changes) is no longer to be replayed here, this game simulates it now.
            VesselCommon.RemoveVesselFromSystems(v.id);
            LockSystem.Singleton.AcquireUpdateLock(v.id, true, true);
            LunaLog.Log($"[Coop] {mine.vesselName} is touching {v.vesselName}: simulating both here (was {owner}'s game" +
                        $"{(string.IsNullOrEmpty(pilot) ? ", nobody flies it" : $", {pilot}'s controls come over the network")})");
        }

        private static void LetGo(Vessel v)
        {
            var pilot = LockSystem.LockQuery.GetControlLockOwner(v.id);
            if (string.IsNullOrEmpty(pilot) || pilot == Me)
            {
                LunaLog.Log($"[Coop] Apart from {v.vesselName}; nobody else flies it, so it stays simulated here");
                return;
            }
            CoopControlSystem.Singleton.SendReturn(v, pilot);
            LunaLog.Log($"[Coop] Apart from {v.vesselName} for {HoldRule.LetGoAfter:F0} s: asking {pilot}'s game to simulate it again");
        }
    }
}
