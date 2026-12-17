using HarmonyLib;
using KSP.UI;
using System;
using System.Reflection;
using LmpCommon.Coop;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// Crew in the shared VAB/SPH: who sits in which seat is part of the shared build, so both games show the same
    /// kerbals in the crew tab (and the same mass and Δv), and whoever presses Launch flies with them.
    /// Each game publishes the seats of the parts whose crew changed here (the player moved a kerbal, or KSP filled a
    /// new pod); the server merges them part by part. A rebuild makes KSP refill the seats with its default crew, so the
    /// shared crew is laid over it a few frames later.
    /// </summary>
    public partial class CoopEditorSystem
    {
        private int _crewApplyFrame = -1;
        /// <summary>The shared crew before the other player's update that the due apply lays over the seats; null for none.</summary>
        private string _crewBefore;
        /// <summary>The due apply follows a rebuild: the seats hold KSP's default refill, not the player's choice.</summary>
        private bool _crewRefill;
        private float _lastCrewCheck;
        /// <summary>Seats we sent that the server hasn't confirmed yet, laid over the shared crew meanwhile.</summary>
        private readonly Dictionary<uint, string[]> _crewPending = new Dictionary<uint, string[]>();
        private int _crewPendingCommit;
        /// <summary>Parts placed in this game: their crew is decided here, at once.</summary>
        private readonly HashSet<uint> _placedHere = new HashSet<uint>();
        /// <summary>Parts from the other game whose crew isn't decided yet: when we first saw them so.</summary>
        private readonly Dictionary<uint, float> _undecidedSince = new Dictionary<uint, float>();
        private int _crewCommits, _crewApplies;

        /// <summary>How long a pod placed by another player waits for that player's crew before this game decides.</summary>
        private const float CrewGrace = 3f;

        private void ResetCrew()
        {
            _crewApplyFrame = -1;
            _crewBefore = null;
            _crewRefill = false;
            _crewPending.Clear();
            _crewPendingCommit = 0;
            _placedHere.Clear();
            _undecidedSince.Clear();
        }

        /// <summary>The other player changed the crew (call before taking it into <see cref="Shared"/>).</summary>
        private void CrewUpdateArriving()
        {
            if (_crewBefore == null) _crewBefore = Shared.Crew ?? string.Empty;
            ScheduleCrewApply(1);
        }

        private void ScheduleCrewApply(int frames, bool refill = false)
        {
            if (refill) _crewRefill = true;
            var frame = Time.frameCount + frames;
            if (_crewApplyFrame < frame) _crewApplyFrame = frame;
        }

        /// <summary>Called every frame while in the shared build (after the rebase, outside quiet frames).</summary>
        private void CrewTick()
        {
            if (_crewApplyFrame >= 0)
            {
                if (Time.frameCount < _crewApplyFrame) return;
                _crewApplyFrame = -1;
                // Seats changed here since the crew as it was (the player was quicker than the update) are sent first,
                // so laying the new shared crew over the seats keeps them. Not over KSP's refill after a rebuild.
                if (_crewBefore != null && !_crewRefill && !_applying && CoopEditorParts.SelectedPart == null)
                    PublishCrew(WithPending(EditorCrew.Parse(_crewBefore)));
                _crewBefore = null;
                _crewRefill = false;
                ApplyCrew();
                return;
            }
            if (_applying || Time.realtimeSinceStartup - _lastCrewCheck < 0.3f) return;
            _lastCrewCheck = Time.realtimeSinceStartup;
            if (CrewListOutOfDate())
            {
                LunaLog.Log("[Coop] Editor: the crew list doesn't match the ship's pods, refreshing it");
                RefreshCrewList();
                ScheduleCrewApply(1);
                return;
            }
            PublishCrew();
        }

        private static readonly MethodInfo RefreshCrewAssignmentMethod = AccessTools.Method(typeof(EditorLogic), "RefreshCrewAssignment");
        private static readonly MethodInfo PartExistsFilterMethod = AccessTools.Method(typeof(EditorLogic), "GetPartExistsFilter");

        /// <summary>
        /// A pod was added or removed without the editor's own attach/detach handling (the other player's part, put in
        /// by us): the crew list no longer matches the ship's crewed parts.
        /// </summary>
        private static bool CrewListOutOfDate()
        {
            var ship = EditorLogic.fetch != null ? EditorLogic.fetch.ship : null;
            var manifest = ShipConstruction.ShipManifest;
            if (ship == null || manifest == null || CoopEditorParts.SelectedPart != null) return false;
            var listed = new HashSet<uint>();
            foreach (var pcm in manifest.GetCrewableParts())
            {
                var part = FindShipPart(ship, pcm.PartID);
                if (part == null) return true;
                listed.Add(part.persistentId);
            }
            return ship.parts.Any(p => p != null && p.CrewCapacity > 0 && !listed.Contains(p.persistentId));
        }

        /// <summary>What the editor does after attaching or removing a crewed part (without adding an undo step).</summary>
        private static void RefreshCrewList()
        {
            var editor = EditorLogic.fetch;
            if (editor == null || editor.ship == null || RefreshCrewAssignmentMethod == null) return;
            try
            {
                var filter = PartExistsFilterMethod?.Invoke(editor, null);
                RefreshCrewAssignmentMethod.Invoke(editor, new[] { editor.ship.SaveShip(), filter });
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[Coop] Editor: refreshing the crew list failed: {e.InnerException?.Message ?? e.Message}");
            }
        }

        private Dictionary<uint, string[]> SharedCrewView() => WithPending(EditorCrew.Parse(Shared.Crew));

        private Dictionary<uint, string[]> WithPending(Dictionary<uint, string[]> crew)
        {
            foreach (var kv in _crewPending) crew[kv.Key] = kv.Value;
            return crew;
        }

        private static Part FindShipPart(ShipConstruct ship, uint manifestId) =>
            ship.parts.Find(p => p != null && p.craftID == manifestId) ?? ship.parts.Find(p => p != null && p.persistentId == manifestId);

        /// <summary>What the crew tab shows (it holds the player's changes until they leave the tab), else the ship's manifest.</summary>
        private static VesselCrewManifest CurrentManifest()
        {
            var dialog = CrewAssignmentDialog.Instance;
            return (dialog != null ? dialog.GetManifest() : null) ?? ShipConstruction.ShipManifest;
        }

        /// <summary>This game's seats for the ship's crewed parts, by persistent id ("" for an empty seat).</summary>
        private static Dictionary<uint, string[]> ReadLocalCrew(VesselCrewManifest manifest)
        {
            var crew = new Dictionary<uint, string[]>();
            var ship = EditorLogic.fetch != null ? EditorLogic.fetch.ship : null;
            if (manifest == null || ship == null) return crew;
            foreach (var pcm in manifest.GetCrewableParts())
            {
                var part = FindShipPart(ship, pcm.PartID);
                if (part == null) continue;
                crew[part.persistentId] = pcm.GetPartCrew().Select(k => k != null ? k.name : string.Empty).ToArray();
            }
            return crew;
        }

        /// <param name="against">The crew to compare the seats with; the shared crew if null.</param>
        private void PublishCrew(Dictionary<uint, string[]> against = null)
        {
            // Compared with the shared crew every time (a few parts, cheap): anything that differs here and isn't being
            // applied is a change of this game's (the player's, or KSP seating a new pod).
            var local = ReadLocalCrew(CurrentManifest());
            var shared = against ?? SharedCrewView();
            var changed = new Dictionary<uint, string[]>();
            var now = Time.realtimeSinceStartup;
            foreach (var kv in local)
            {
                if (shared.TryGetValue(kv.Key, out var seats) && EditorCrew.SameSeats(seats, kv.Value)) continue;
                if (!Shared.Parts.ContainsKey(kv.Key)) continue; // not in the build yet: once it is
                if (!shared.ContainsKey(kv.Key) && !_placedHere.Contains(kv.Key))
                {
                    // KSP's default crew for a pod the other player placed: give them time to send theirs.
                    if (!_undecidedSince.TryGetValue(kv.Key, out var since)) _undecidedSince[kv.Key] = since = now;
                    if (now - since < CrewGrace) continue;
                }
                changed[kv.Key] = kv.Value;
            }
            if (changed.Count == 0) return;
            var was = string.Join("; ", changed.Keys.Select(id => $"{id} was [{(shared.TryGetValue(id, out var w) ? string.Join(", ", w) : "undecided")}]" +
                                                                  (_placedHere.Contains(id) ? " placed here" : string.Empty)).ToArray());

            var commitId = ++_commitSerial;
            var crewText = EditorCrew.Format(changed);
            foreach (var kv in changed) _crewPending[kv.Key] = kv.Value;
            _crewPendingCommit = commitId;
            _unconfirmed.Add(new EditorCommit { CommitId = commitId, Crew = crewText });
            Send(LmpCommon.Message.Data.Vessel.CoopEditorMsgKind.Commit, d =>
            {
                d.CommitId = commitId;
                d.HasCrew = true;
                d.Crew = crewText;
            });
            _crewCommits++;
            LunaLog.Log($"[Coop] Editor: commit {commitId}: crew of {changed.Count} part(s): " +
                        string.Join("; ", changed.Select(kv => $"{kv.Key}=[{string.Join(", ", kv.Value.Select(n => n.Length > 0 ? n : "-").ToArray())}]").ToArray()) +
                        $" ({was}; screen {EditorLogic.fetch.editorScreen})");
        }

        /// <summary>The server applied a commit of ours (crew or parts).</summary>
        private void ConfirmCrew(int commitId)
        {
            if (commitId != _crewPendingCommit) return;
            _crewPending.Clear();
            _crewPendingCommit = 0;
        }

        /// <summary>A new shared crew arrived (or the craft was rebuilt): seat the kerbals it names in this game.</summary>
        private void ApplyCrew()
        {
            var manifest = ShipConstruction.ShipManifest;
            var ship = EditorLogic.fetch != null ? EditorLogic.fetch.ship : null;
            if (manifest == null || ship == null || HighLogic.CurrentGame == null) return;
            var roster = HighLogic.CurrentGame.CrewRoster;
            var shared = SharedCrewView();

            // The crew tab may hold changes the manifest doesn't have yet: start from what it shows.
            var dialog = CrewAssignmentDialog.Instance;
            var shown = dialog != null ? dialog.GetManifest() : null;
            if (shown != null && shown != manifest) manifest = shown;

            var toSeat = new List<KeyValuePair<PartCrewManifest, string[]>>();
            foreach (var pcm in manifest.GetCrewableParts())
            {
                var part = FindShipPart(ship, pcm.PartID);
                if (part == null || !shared.TryGetValue(part.persistentId, out var seats)) continue;
                var current = pcm.GetPartCrew().Select(k => k != null ? k.name : string.Empty).ToArray();
                var wanted = new string[current.Length];
                for (var i = 0; i < wanted.Length; i++) wanted[i] = i < seats.Length ? seats[i] ?? string.Empty : string.Empty;
                if (!EditorCrew.SameSeats(current, wanted)) toSeat.Add(new KeyValuePair<PartCrewManifest, string[]>(pcm, wanted));
            }

            if (toSeat.Count > 0)
            {
                _applying = true;
                try
                {
                    // Empty the changed parts first, so a kerbal moving from one pod to another is never in two seats.
                    foreach (var kv in toSeat)
                        for (var i = 0; i < kv.Value.Length; i++)
                            kv.Key.RemoveCrewFromSeat(i);
                    foreach (var kv in toSeat)
                        for (var i = 0; i < kv.Value.Length; i++)
                        {
                            var name = kv.Value[i];
                            if (string.IsNullOrEmpty(name)) continue;
                            var kerbal = roster[name];
                            if (kerbal == null || kerbal.rosterStatus != ProtoCrewMember.RosterStatus.Available) continue;
                            manifest.RemoveCrewMember(name); // from a seat the shared crew doesn't name (an undecided pod)
                            kv.Key.AddCrewToSeat(kerbal, i);
                        }
                    ShipConstruction.ShipManifest = manifest;
                    if (dialog != null)
                        dialog.RefreshCrewLists(manifest, false, EditorLogic.fetch.editorScreen == EditorScreen.Crew);
                    GameEvents.onEditorShipCrewModified.Fire(manifest);
                }
                finally
                {
                    _applying = false;
                }
                _crewApplies++;
                LunaLog.Log($"[Coop] Editor: seated the shared crew in {toSeat.Count} part(s)");
            }
        }

        /// <summary>For the status file: this game's seats and the build's, comparable as text.</summary>
        private string CrewStatus()
        {
            var local = ReadLocalCrew(CurrentManifest());
            var shared = SharedCrewView();
            var same = local.All(kv => shared.TryGetValue(kv.Key, out var s) && EditorCrew.SameSeats(s, kv.Value));
            return $"{(same ? "synced" : "differs")} commits={_crewCommits} applies={_crewApplies} " +
                   string.Join(" ", local.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:[{string.Join(",", kv.Value.Select(n => n.Length > 0 ? n.Replace(' ', '_') : "-").ToArray())}]").ToArray());
        }
    }
}
