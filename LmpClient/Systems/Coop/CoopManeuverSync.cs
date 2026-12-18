using LmpClient.Base;
using LmpClient.Network;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: shares maneuver nodes. Whoever edits the plan of the vessel they are on (pilot or copilot) sends the
    /// whole plan a few times a second while it changes; the other game rebuilds the same nodes. LMP's own way (the
    /// whole ship resent on each change) is switched off while co-op runs: the other game ignores ship data for a
    /// vessel it is replaying, and only the update-lock owner could send it.
    ///
    /// A plan belongs to its vessel and lives where KSP keeps it: in the conic solver of the vessel this game flies,
    /// and in the stored flight plan of any other vessel (KSP loads that into the solver when the vessel becomes the
    /// active one, and saves it with the game). A solver loads its stored nodes one per frame after it is attached;
    /// until it has, what it holds is not the vessel's plan and is neither sent nor changed.
    /// </summary>
    public static class CoopManeuverSync
    {
        private const float SendInterval = 0.2f;
        private const double UtTolerance = 0.05;
        private const double DvTolerance = 0.005;

        public struct Node
        {
            public double Ut;
            public Vector3d Dv;
        }

        private class Plan
        {
            public Guid VesselId;
            /// <summary>Game time of the edit this plan is the result of (repeats carry the same time).</summary>
            public double EditedUt;
            public readonly List<Node> Nodes = new List<Node>();
        }

        private static readonly ConcurrentQueue<Plan> Incoming = new ConcurrentQueue<Plan>();
        /// <summary>Plans received for vessels that are not here yet, or whose solver is still loading its nodes.</summary>
        private static readonly Dictionary<Guid, Plan> Pending = new Dictionary<Guid, Plan>();
        /// <summary>The plan both games agree on per vessel: what we last sent or applied.</summary>
        private static readonly Dictionary<Guid, List<Node>> Known = new Dictionary<Guid, List<Node>>();
        private static readonly Dictionary<Guid, float> LastChange = new Dictionary<Guid, float>();
        /// <summary>
        /// Game time of the newest edit per vessel, here or in the other game. A plan from an older edit is stale:
        /// it was sent before that game saw the newer one (a deleted node must not come back from a message that
        /// crossed the deletion on the way).
        /// </summary>
        private static readonly Dictionary<Guid, double> EditedUt = new Dictionary<Guid, double>();
        private static float _lastSendCheck;
        /// <summary>The pilot repeats an unchanged plan this often, for a player who joins the ship later.</summary>
        private const float KeepAlive = 5f;

        /// <summary>True while this class changes nodes, so LMP's maneuver events don't resend the ship.</summary>
        public static bool Applying { get; private set; }

        public static void Reset()
        {
            while (Incoming.TryDequeue(out _)) { }
            Pending.Clear();
            Known.Clear();
            LastChange.Clear();
            EditedUt.Clear();
        }

        /// <summary>Network thread. Recycles the message.</summary>
        public static void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (!(msg.Data is VesselCoopManeuversMsgData d)) return;
                var plan = new Plan { VesselId = d.VesselId, EditedUt = d.GameTime };
                for (var i = 0; i < d.Count; i++)
                    plan.Nodes.Add(new Node { Ut = d.Ut[i], Dv = new Vector3d(d.DvX[i], d.DvY[i], d.DvZ[i]) });
                Incoming.Enqueue(plan);
            }
            finally
            {
                msg.Recycle();
            }
        }

        /// <summary>Unity thread, every frame while co-op runs.</summary>
        public static void ManeuverTick()
        {
            if (!CoopReplicaSystem.CoopActive)
            {
                Reset();
                return;
            }

            while (Incoming.TryDequeue(out var plan))
            {
                EditedUt.TryGetValue(plan.VesselId, out var newest);
                // A clock that went back (a loaded save) makes every remembered edit look newer: forget them then.
                if (newest > Planetarium.GetUniversalTime() + 60) newest = 0;
                if (plan.EditedUt < newest)
                {
                    LunaLog.Log($"[LMP]: [Coop] Ignored an older maneuver plan ({Describe(plan.Nodes)}, edited {newest - plan.EditedUt:F1} s before the current one)");
                    continue;
                }
                EditedUt[plan.VesselId] = plan.EditedUt;
                Pending[plan.VesselId] = plan;
            }

            if (!HighLogic.LoadedSceneIsFlight) return;

            if (Pending.Count > 0)
            {
                List<Guid> done = null;
                foreach (var plan in Pending.Values)
                {
                    var vessel = FlightGlobals.FindVessel(plan.VesselId);
                    if (vessel == null) continue;
                    var solver = vessel == FlightGlobals.ActiveVessel ? vessel.patchedConicSolver : null;
                    if (solver != null && !PlanLoaded(solver)) continue;
                    try
                    {
                        if (solver != null) Apply(vessel, plan.Nodes);
                        else Store(vessel, plan.Nodes);
                    }
                    catch (Exception e)
                    {
                        LunaLog.LogError($"[LMP]: [Coop] Could not apply the maneuver plan of {vessel.vesselName}: {e}");
                    }
                    (done ?? (done = new List<Guid>())).Add(plan.VesselId);
                }
                if (done != null)
                    foreach (var id in done) Pending.Remove(id);
            }

            if (Time.realtimeSinceStartup - _lastSendCheck < SendInterval) return;
            _lastSendCheck = Time.realtimeSinceStartup;
            SendIfChanged(FlightGlobals.ActiveVessel);
        }

        private static readonly FieldInfo LoadListField =
            typeof(PatchedConicSolver).GetField("flightPlanLoadList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static PatchedConicSolver _loadedSolver;

        /// <summary>
        /// The solver holds its vessel's whole plan: KSP has added every node it loaded from the stored flight plan
        /// (one per frame, after the solver is attached when the vessel becomes the active one).
        /// </summary>
        private static bool PlanLoaded(PatchedConicSolver solver)
        {
            if (ReferenceEquals(solver, _loadedSolver)) return true;
            if (LoadListField?.GetValue(solver) is List<ManeuverNode> toLoad)
                foreach (var node in toLoad)
                    if (!solver.maneuverNodes.Contains(node)) return false;
            _loadedSolver = solver;
            return true;
        }

        private static List<Node> Read(Vessel vessel)
        {
            var list = new List<Node>();
            var nodes = vessel?.patchedConicSolver?.maneuverNodes;
            if (nodes == null) return list;
            for (var i = 0; i < nodes.Count && i < VesselCoopManeuversMsgData.MaxNodes; i++)
                list.Add(new Node { Ut = nodes[i].UT, Dv = nodes[i].DeltaV });
            return list;
        }

        private static bool Same(List<Node> a, List<Node> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
            {
                if (Math.Abs(a[i].Ut - b[i].Ut) > UtTolerance) return false;
                if ((a[i].Dv - b[i].Dv).magnitude > DvTolerance) return false;
            }
            return true;
        }

        private static void SendIfChanged(Vessel vessel)
        {
            if (vessel == null || vessel.patchedConicSolver == null || !PlanLoaded(vessel.patchedConicSolver)) return;
            var current = Read(vessel);
            if (!Known.TryGetValue(vessel.id, out var known))
            {
                // First look at this vessel: an empty plan is nothing to share; a plan made before co-op was is.
                Known[vessel.id] = current;
                if (current.Count == 0) return;
            }
            else if (Same(current, known))
            {
                // Quiet for a while: the pilot repeats a non-empty plan, so a player who joined later gets it.
                LastChange.TryGetValue(vessel.id, out var last);
                if (current.Count == 0 || VesselUtilities.VesselCommon.IsSpectating || Time.realtimeSinceStartup - last < KeepAlive) return;
                Send(vessel, current, false);
                return;
            }

            Known[vessel.id] = current;
            EditedUt[vessel.id] = Planetarium.GetUniversalTime();
            Send(vessel, current, true);
        }

        private static void Send(Vessel vessel, List<Node> current, bool changed)
        {
            LastChange[vessel.id] = Time.realtimeSinceStartup;
            var data = SystemBase.MessageFactory.CreateNewMessageData<VesselCoopManeuversMsgData>();
            data.VesselId = vessel.id;
            // The edit's time, not the send time: a repeat must not look newer than an edit the other game made since.
            data.GameTime = EditedUt.TryGetValue(vessel.id, out var edited) ? edited : Planetarium.GetUniversalTime();
            data.EnsureCapacity(current.Count);
            data.Count = current.Count;
            for (var i = 0; i < current.Count; i++)
            {
                data.Ut[i] = current[i].Ut;
                data.DvX[i] = current[i].Dv.x;
                data.DvY[i] = current[i].Dv.y;
                data.DvZ[i] = current[i].Dv.z;
            }
            NetworkSender.QueueOutgoingMessage(SystemBase.MessageFactory.CreateNew<VesselCliMsg>(data));
            if (changed) LunaLog.Log($"[LMP]: [Coop] Sent the maneuver plan of {vessel.vesselName}: {Describe(current)}");
        }

        private static void Apply(Vessel vessel, List<Node> plan)
        {
            var solver = vessel.patchedConicSolver;
            var nodes = solver.maneuverNodes;
            LastChange[vessel.id] = Time.realtimeSinceStartup;
            if (Same(Read(vessel), plan))
            {
                Known[vessel.id] = Read(vessel);
                return;
            }

            Applying = true;
            try
            {
                // Same number of nodes: move them (keeps the node the player has open). Otherwise rebuild the list.
                if (nodes.Count == plan.Count)
                {
                    for (var i = 0; i < plan.Count; i++)
                    {
                        nodes[i].UT = plan[i].Ut;
                        nodes[i].DeltaV = plan[i].Dv;
                    }
                }
                else
                {
                    for (var i = nodes.Count - 1; i >= 0; i--)
                        solver.RemoveManeuverNode(nodes[i]);
                    for (var i = 0; i < plan.Count; i++)
                    {
                        var node = solver.AddManeuverNode(plan[i].Ut);
                        node.DeltaV = plan[i].Dv;
                    }
                }
                solver.UpdateFlightPlan();
            }
            finally
            {
                Applying = false;
            }

            // Remember what KSP made of it, so its own rounding is not sent back as a change.
            Known[vessel.id] = Read(vessel);
            LastChange[vessel.id] = Time.realtimeSinceStartup;
            LunaLog.Log($"[LMP]: [Coop] Applied the maneuver plan of {vessel.vesselName}: {Describe(plan)}");
        }

        /// <summary>
        /// The plan of a vessel this game does not fly: kept in its stored flight plan, as KSP keeps it, so the vessel
        /// has it when it becomes the active one and a save written here has it too.
        /// </summary>
        private static void Store(Vessel vessel, List<Node> plan)
        {
            LastChange[vessel.id] = Time.realtimeSinceStartup;
            if (Known.TryGetValue(vessel.id, out var known) && Same(known, plan)) return;
            var stored = vessel.flightPlanNode ?? (vessel.flightPlanNode = new ConfigNode("FLIGHTPLAN"));
            stored.ClearData();
            foreach (var n in plan)
                new ManeuverNode { UT = n.Ut, DeltaV = n.Dv }.Save(stored.AddNode("MANEUVER"));
            if (!vessel.loaded && vessel.protoVessel != null)
            {
                vessel.protoVessel.flightPlan = new ConfigNode("FLIGHTPLAN");
                stored.CopyTo(vessel.protoVessel.flightPlan);
            }
            Known[vessel.id] = new List<Node>(plan);
            LastChange[vessel.id] = Time.realtimeSinceStartup;
            LunaLog.Log($"[LMP]: [Coop] Stored the maneuver plan of {vessel.vesselName} (not flown here): {Describe(plan)}");
        }

        private static string Describe(List<Node> nodes)
        {
            if (nodes.Count == 0) return "no nodes";
            var now = Planetarium.GetUniversalTime();
            var parts = new string[nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
                parts[i] = $"T{(nodes[i].Ut - now >= 0 ? "-" : "+")}{Math.Abs(nodes[i].Ut - now):F0}s {nodes[i].Dv.magnitude:F1} m/s";
            return string.Join(", ", parts);
        }
    }
}
