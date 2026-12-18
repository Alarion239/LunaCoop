using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: applies a copy of a vessel from the other game to the vessel as it is here, when this game has it
    /// loaded and the copy has exactly the same parts.
    ///
    /// LMP rebuilds a vessel from every copy it receives with a crew change (a kerbal going on EVA or boarding) or a
    /// science change. Rebuilding destroys every part and recreates it where the copy says, at rest: a vessel in
    /// physics here jumps and settles, parts on struts and landing legs jolt, the kerbal sitting in it is thrown out
    /// and back in, and a burst of copies (collecting a ship's experiments) rebuilt it many times a second. KSP
    /// itself never rebuilds a vessel for these changes: it moves the kerbal and changes the science data on the
    /// live parts. So does this.
    ///
    /// What is taken from the copy: which kerbal sits in which part, and the data and state of science experiments
    /// and science containers. Everything else on a live vessel (its motion, fuel, part states) comes from the
    /// game that flies it through the co-op streams and LMP's part sync, and a copy, which can be older, must not
    /// overwrite it.
    /// </summary>
    public static class CoopInPlaceUpdate
    {
        /// <summary>True while a copy is being applied: the crew change it makes is not this game's to send.</summary>
        public static bool Applying { get; private set; }

        private static readonly FieldInfo ExperimentDataField = AccessTools.Field(typeof(ModuleScienceExperiment), "experimentData");
        private static readonly MethodInfo UpdateExperimentUi = AccessTools.Method(typeof(ModuleScienceExperiment), "updateModuleUI");

        /// <summary>
        /// Applies <paramref name="copy"/> to <paramref name="vessel"/> in place. False if that cannot be done (not
        /// loaded here, different parts): the caller then loads the copy as LMP always did.
        /// </summary>
        /// <summary>Test switch (harness "inplace on|off"): off brings back LMP's rebuild of the vessel for every copy.</summary>
        public static bool Enabled = true;

        public static bool TryApply(Vessel vessel, ProtoVessel copy)
        {
            if (!Enabled) return false;
            if (!CoopReplicaSystem.CoopActive || vessel == null || copy == null || !vessel.loaded) return false;
            var snapshots = copy.protoPartSnapshots;
            if (snapshots == null || snapshots.Count != vessel.parts.Count) return false;

            var live = new Dictionary<uint, Part>(vessel.parts.Count);
            foreach (var part in vessel.parts)
            {
                if (part == null || live.ContainsKey(part.flightID)) return false;
                live[part.flightID] = part;
            }
            foreach (var snapshot in snapshots)
                if (snapshot == null || !live.ContainsKey(snapshot.flightID)) return false;

            var changes = new List<string>();
            Applying = true;
            try
            {
                var crewChanged = ApplyCrew(vessel, snapshots, live, changes);
                foreach (var snapshot in snapshots)
                    ApplyScience(live[snapshot.flightID], snapshot, changes);
                if (crewChanged)
                {
                    vessel.CrewListSetDirty();
                    GameEvents.onVesselCrewWasModified.Fire(vessel);
                }
            }
            finally
            {
                Applying = false;
            }

            LunaLog.Log(changes.Count == 0
                ? $"[Coop] {vessel.vesselName}: the other game's copy changes nothing here; the vessel was left as it is"
                : $"[Coop] {vessel.vesselName}: applied the other game's copy in place ({string.Join("; ", changes)})");
            return true;
        }

        private static bool ApplyCrew(Vessel vessel, List<ProtoPartSnapshot> snapshots, Dictionary<uint, Part> live, List<string> changes)
        {
            var roster = HighLogic.CurrentGame?.CrewRoster;
            if (roster == null) return false;
            var changed = false;

            // Out first, so a kerbal who moved between two parts has a free seat to move into.
            foreach (var snapshot in snapshots)
            {
                var part = live[snapshot.flightID];
                var wanted = snapshot.protoCrewNames ?? new List<string>();
                foreach (var crew in part.protoModuleCrew.ToList())
                {
                    if (wanted.Contains(crew.name)) continue;
                    // KSP marks a kerbal taken out of a part as available; one who left on EVA is still assigned (to
                    // the EVA vessel), and LMP's kerbal sync carries any other change of status.
                    var status = crew.rosterStatus;
                    part.RemoveCrewmember(crew);
                    crew.rosterStatus = status;
                    changes.Add($"{crew.name} left {part.partInfo?.title}");
                    changed = true;
                }
            }

            foreach (var snapshot in snapshots)
            {
                var part = live[snapshot.flightID];
                if (snapshot.protoCrewNames == null) continue;
                foreach (var name in snapshot.protoCrewNames)
                {
                    if (part.protoModuleCrew.Any(c => c.name == name)) continue;
                    var crew = roster[name];
                    if (crew == null)
                    {
                        changes.Add($"{name} is not in this game's roster");
                        continue;
                    }
                    // Still seated elsewhere on this vessel (the copy is older than a move made here): leave it.
                    if (vessel.parts.Any(p => p != part && p.protoModuleCrew.Contains(crew))) continue;
                    if (part.AddCrewmember(crew))
                    {
                        changes.Add($"{name} boarded {part.partInfo?.title}");
                        changed = true;
                    }
                }
            }
            return changed;
        }

        private static void ApplyScience(Part part, ProtoPartSnapshot snapshot, List<string> changes)
        {
            if (snapshot.modules == null) return;
            var seen = new Dictionary<string, int>();
            foreach (var moduleSnapshot in snapshot.modules)
            {
                var name = moduleSnapshot?.moduleName;
                if (name == null) continue;
                seen.TryGetValue(name, out var index);
                seen[name] = index + 1;
                var module = part.Modules.Cast<PartModule>().Where(m => m.moduleName == name).Skip(index).FirstOrDefault();
                var node = moduleSnapshot.moduleValues;
                if (module == null || node == null) continue;

                if (module is ModuleScienceExperiment experiment)
                {
                    var wasDeployed = experiment.Deployed;
                    var hadData = ExperimentDataField?.GetValue(experiment) != null;
                    experiment.Load(node);
                    // KSP's OnLoad only ever adds a result: a copy without one means the experiment holds none.
                    if (!node.HasNode("ScienceData")) ExperimentDataField?.SetValue(experiment, null);
                    UpdateExperimentUi?.Invoke(experiment, null);
                    var hasData = ExperimentDataField?.GetValue(experiment) != null;
                    if (wasDeployed != experiment.Deployed || hadData != hasData)
                        changes.Add($"{part.partInfo?.title}: {(experiment.Deployed ? "run" : "reset")}{(hasData ? ", holds data" : "")}");
                }
                else if (module is ModuleScienceContainer container)
                {
                    var before = container.GetData()?.Length ?? 0;
                    container.Load(node);
                    var after = container.GetData()?.Length ?? 0;
                    if (before != after) changes.Add($"{part.partInfo?.title}: {after} result(s) stored");
                }
            }
        }
    }
}
