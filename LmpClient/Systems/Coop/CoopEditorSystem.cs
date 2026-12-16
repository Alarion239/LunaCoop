using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Warp;
using LmpCommon.Coop;
using LmpCommon.Enums;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop building together. Everyone in the same VAB (or SPH) edits one shared build: changes go to the
    /// server as entry-level patches of part records and come back, merged and in one order, to everyone. Each
    /// game works on one assembly (its EditorLogic.ship); the other assemblies are loose parts. A part someone is
    /// holding follows their cursor in the other games and can't be touched there. See docs/coop/editor-design.md.
    /// </summary>
    public class CoopEditorSystem : System<CoopEditorSystem>
    {
        public override string SystemName { get; } = nameof(CoopEditorSystem);

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        public static readonly Color PartnerColor = new Color(0.95f, 0.70f, 0.25f);

        /// <summary>True in an editor of a co-op server.</summary>
        public static bool Active => MainSystem.NetworkState >= ClientState.Running && SharedWarpController.Active &&
                                     HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null;

        /// <summary>The server's shared build, as last received.</summary>
        public readonly EditorDoc Shared = new EditorDoc();

        /// <summary>True once the shared build of this building arrived.</summary>
        public bool Joined { get; private set; }

        public int Facility { get; private set; } = -1;

        /// <summary>Root id of the assembly this game works on (EditorLogic.ship).</summary>
        public uint FocusRoot => _focusRoot;

        /// <summary>Other players in the same building, from the server's notices (for the window).</summary>
        public readonly HashSet<string> Others = new HashSet<string>();

        #region State

        private enum Scope { Focus, Held, Loose }

        private class Ghost
        {
            public Part Root;
            public string Holder;
            public Vector3 Pos;
            public Quaternion Rot;
            public bool HasPose;
            public bool IsShip;
        }

        private class Msg
        {
            public CoopEditorMsgKind Kind;
            public int Facility, CommitId;
            public long Rev;
            public string Player, Text, ShipName;
            public uint MainRoot;
            public bool HasShipName;
            public EditorOp[] Ops;
            public Dictionary<uint, string> Holds;
            public uint PoseId;
            public Vector3 Pos;
            public Quaternion Rot;

            public Msg(VesselCoopEditorMsgData d)
            {
                Kind = (CoopEditorMsgKind)d.Kind;
                Facility = d.Facility;
                Player = d.Player;
                if (d.IsPose)
                {
                    PoseId = d.PoseId;
                    Pos = new Vector3(d.Px, d.Py, d.Pz);
                    Rot = new Quaternion(d.Rx, d.Ry, d.Rz, d.Rw);
                    return;
                }
                CommitId = d.CommitId;
                Rev = d.Rev;
                Text = d.Text;
                MainRoot = d.MainRoot;
                HasShipName = d.HasShipName;
                ShipName = d.ShipName;
                Ops = new EditorOp[d.OpCount];
                Array.Copy(d.Ops, Ops, d.OpCount);
                Holds = new Dictionary<uint, string>();
                for (var i = 0; i < d.HoldCount; i++) Holds[d.HoldIds[i]] = d.HoldPlayers[i];
            }
        }

        private readonly ConcurrentQueue<Msg> _incoming = new ConcurrentQueue<Msg>();

        /// <summary>Each part as this game last wrote or built it: the base of the next patch.</summary>
        private readonly Dictionary<uint, CfgNode> _known = new Dictionary<uint, CfgNode>();
        private readonly Dictionary<uint, Scope> _scope = new Dictionary<uint, Scope>();
        /// <summary>Parts with a change of ours the server hasn't confirmed yet: commit id per part.</summary>
        private readonly Dictionary<uint, int> _pending = new Dictionary<uint, int>();
        private readonly Dictionary<int, List<uint>> _commitParts = new Dictionary<int, List<uint>>();
        private readonly Dictionary<int, uint> _commitHold = new Dictionary<int, uint>();
        /// <summary>Pending parts another player changed meanwhile: rebuilt once our change is confirmed.</summary>
        private readonly HashSet<uint> _foreign = new HashSet<uint>();
        private readonly HashSet<uint> _dirty = new HashSet<uint>();
        private readonly Dictionary<uint, Ghost> _ghosts = new Dictionary<uint, Ghost>();
        private readonly HashSet<uint> _rebase = new HashSet<uint>();

        private uint _focusRoot;
        private uint _myHold;
        private int _commitSerial;
        private bool _changed;
        private bool _applying;
        private int _quietUntilFrame;
        private int _rebaseFrame;
        private float _sceneSince;
        private float _lastPublish, _lastPoll, _lastPose;
        private string _leaveText = string.Empty;

        /// <summary>Last publish/rebuild timings (ms) and counts, for the test harness.</summary>
        public string Stats = string.Empty;
        private int _rebuilds, _commits, _rejects;

        #endregion

        #region Lifecycle

        public CoopEditorSystem()
        {
            CoopEditorCommands.Register();
        }

        protected override void OnEnabled()
        {
            base.OnEnabled();
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, Tick));
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.LateUpdate, Late));
            GameEvents.onEditorShipModified.Add(OnShipModified);
            GameEvents.onEditorPartEvent.Add(OnPartEvent);
            GameEvents.onLevelWasLoadedGUIReady.Add(OnSceneReady);
            GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
            GameEvents.onEditorLoad.Add(OnEditorLoad);
            GameEvents.StageManager.OnGUIStageSequenceModified.Add(OnStaging);
            GameEvents.StageManager.OnGUIStageAdded.Add(OnStagingInt);
            GameEvents.StageManager.OnGUIStageRemoved.Add(OnStagingInt);
            if (HighLogic.LoadedSceneIsEditor) OnSceneReady(GameScenes.EDITOR);
        }

        protected override void OnDisabled()
        {
            base.OnDisabled();
            GameEvents.onEditorShipModified.Remove(OnShipModified);
            GameEvents.onEditorPartEvent.Remove(OnPartEvent);
            GameEvents.onLevelWasLoadedGUIReady.Remove(OnSceneReady);
            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onEditorLoad.Remove(OnEditorLoad);
            GameEvents.StageManager.OnGUIStageSequenceModified.Remove(OnStaging);
            GameEvents.StageManager.OnGUIStageAdded.Remove(OnStagingInt);
            GameEvents.StageManager.OnGUIStageRemoved.Remove(OnStagingInt);
            Reset();
        }

        private void Reset()
        {
            Joined = false;
            Facility = -1;
            Shared.Clear();
            _known.Clear();
            _scope.Clear();
            _pending.Clear();
            _commitParts.Clear();
            _commitHold.Clear();
            _foreign.Clear();
            _dirty.Clear();
            _ghosts.Clear();
            _rebase.Clear();
            Others.Clear();
            _focusRoot = 0;
            _myHold = 0;
            _changed = false;
            _applying = false;
            while (_incoming.TryDequeue(out _)) { }
        }

        private void OnSceneReady(GameScenes scene)
        {
            Reset();
            _sceneSince = Time.realtimeSinceStartup;
        }

        private void OnSceneLoadRequested(GameScenes target)
        {
            if (!Joined || Facility < 0) return;
            // Send what changed last, then leave. Whatever this game holds stays in the build, loose.
            Publish(force: true);
            var why = target == GameScenes.FLIGHT ? $"launched {EditorLogic.fetch?.ship?.shipName}" : _leaveText;
            Send(CoopEditorMsgKind.Leave, d => d.Text = why ?? string.Empty);
            LunaLog.Log($"[Coop] Editor: left the {Name(Facility)} ({why})");
            Reset();
        }

        private void OnShipModified(ShipConstruct ship) => MarkChanged();
        private void OnPartEvent(ConstructionEventType type, Part part) => MarkChanged();
        private void OnEditorLoad(ShipConstruct ship, KSP.UI.Screens.CraftBrowserDialog.LoadType type) => MarkChanged();
        private void OnStaging() => MarkChanged();
        private void OnStagingInt(int stage) => MarkChanged();

        private void MarkChanged()
        {
            if (_applying) return;
            _changed = true;
        }

        #endregion

        #region Network

        public void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (msg.Data is VesselCoopEditorMsgData d)
                    _incoming.Enqueue(new Msg(d));
            }
            finally
            {
                msg.Recycle();
            }
        }

        private void Send(CoopEditorMsgKind kind, Action<VesselCoopEditorMsgData> fill)
        {
            var d = MessageFactory.CreateNewMessageData<VesselCoopEditorMsgData>();
            d.Kind = (int)kind;
            d.VesselId = Guid.Empty;
            d.GameTime = 0;
            d.Facility = Facility;
            d.Player = Me;
            d.Text = string.Empty;
            d.CommitId = 0;
            d.Rev = 0;
            d.MainRoot = 0;
            d.OldMain = 0;
            d.SetMain = false;
            d.HasShipName = false;
            d.ShipName = string.Empty;
            d.OpCount = 0;
            d.HoldCount = 0;
            d.ReleaseCount = 0;
            fill(d);
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(d));
        }

        #endregion

        #region Main loop

        private void Tick()
        {
            if (!Active)
            {
                while (_incoming.TryDequeue(out _)) { }
                return;
            }

            if (Facility < 0)
            {
                // Join once the editor has settled (it loads the last craft as it opens).
                if (Time.realtimeSinceStartup - _sceneSince < 1.5f || CoopEditorParts.Fsm == null || !CoopEditorParts.Fsm.Started) return;
                Facility = EditorDriver.editorFacility == EditorFacility.SPH ? 1 : 0;
                Send(CoopEditorMsgKind.Join, d => { });
                LunaLog.Log($"[Coop] Editor: joining the shared {Name(Facility)} build");
                return;
            }

            while (_incoming.TryDequeue(out var m))
            {
                if (m.Facility != Facility) continue;
                try
                {
                    Handle(m);
                }
                catch (Exception e)
                {
                    LunaLog.LogError($"[Coop] Editor: {m.Kind} failed: {e}");
                }
            }

            MoveGhosts();
            SendPose();
        }

        private void Late()
        {
            PublishStatus();
            if (!Active || !Joined) return;
            try
            {
                if (_rebase.Count > 0 && Time.frameCount >= _rebaseFrame) Rebase();
                if (_dirty.Count > 0 && !_applying) Reconcile();

                if (Time.frameCount < _quietUntilFrame) return;
                var now = Time.realtimeSinceStartup;
                if (_changed && now - _lastPublish > 0.1f)
                {
                    Publish(force: false);
                }
                else if (now - _lastPoll > 2f && CoopEditorParts.SelectedPart == null)
                {
                    // Safety net for changes KSP fires no event for (action groups, some part windows).
                    _lastPoll = now;
                    Publish(force: false);
                }
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[Coop] Editor: {e}");
            }
        }

        private void Handle(Msg m)
        {
            switch (m.Kind)
            {
                case CoopEditorMsgKind.Snapshot:
                    OnSnapshot(m);
                    break;
                case CoopEditorMsgKind.Update:
                    if (Joined) OnUpdate(m);
                    break;
                case CoopEditorMsgKind.Reject:
                    if (Joined) OnReject(m);
                    break;
                case CoopEditorMsgKind.Pose:
                    if (_ghosts.TryGetValue(m.PoseId, out var g))
                    {
                        g.Pos = m.Pos;
                        g.Rot = m.Rot;
                        if (!g.HasPose && g.Root != null)
                        {
                            g.Root.transform.position = m.Pos;
                            g.Root.transform.rotation = m.Rot;
                        }
                        g.HasPose = true;
                    }
                    break;
                case CoopEditorMsgKind.Notice:
                    Post(m.Text);
                    if (m.Text.Contains(" entered the ")) Others.Add(m.Text.Substring(0, m.Text.IndexOf(" entered the ", StringComparison.Ordinal)));
                    else if (m.Text.Contains(" left the ") || m.Text.Contains(" launched ")) Others.RemoveWhere(o => m.Text.StartsWith(o + " "));
                    break;
            }
        }

        private void ApplyHeader(Msg m)
        {
            Shared.Holds.Clear();
            foreach (var kv in m.Holds) Shared.Holds[kv.Key] = kv.Value;
            Shared.MainRoot = m.MainRoot;
            if (m.HasShipName) Shared.ShipName = m.ShipName ?? string.Empty;
            Shared.Rev = m.Rev;
            foreach (var kv in m.Holds)
                if (kv.Value != Me) Others.Add(kv.Value);
        }

        private void OnSnapshot(Msg m)
        {
            Shared.Clear();
            foreach (var op in m.Ops) Shared.ApplyOp(op);
            ApplyHeader(m);
            Joined = true;
            Others.Clear();
            foreach (var name in (m.Text ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                if (name != Me) Others.Add(name);
            _known.Clear();
            _scope.Clear();
            _pending.Clear();
            _foreign.Clear();
            _dirty.Clear();

            if (Shared.Parts.Count == 0)
            {
                // Nobody has built anything here yet: this game's craft becomes the shared build.
                LunaLog.Log("[Coop] Editor: shared build is empty, sharing this craft");
                _focusRoot = 0;
                Publish(force: true);
                return;
            }

            LunaLog.Log($"[Coop] Editor: loading the shared build ({Shared.Parts.Count} parts, {Shared.Roots().Count} assemblies)");
            FullRebuild();
            Post(Others.Count > 0 ? $"Building together with {string.Join(", ", Others.ToArray())}" : "Loaded the shared build");
        }

        private void OnUpdate(Msg m)
        {
            var mine = m.Player == Me && m.CommitId != 0;
            var oldHolds = new Dictionary<uint, string>(Shared.Holds);
            foreach (var op in m.Ops)
            {
                Shared.ApplyOp(op);
                if (mine) continue;
                if (_pending.ContainsKey(op.Id)) _foreign.Add(op.Id);
                else _dirty.Add(op.Id);
            }
            ApplyHeader(m);

            // Holds that changed: an assembly someone picked up becomes a ghost here, one put down becomes normal again.
            foreach (var kv in oldHolds)
                if (kv.Value != Me && (!Shared.Holds.TryGetValue(kv.Key, out var now) || now != kv.Value))
                    _dirty.Add(kv.Key);
            foreach (var kv in Shared.Holds)
                if (kv.Value != Me && (!oldHolds.TryGetValue(kv.Key, out var before) || before != kv.Value))
                    _dirty.Add(kv.Key);

            if (mine) Confirm(m.CommitId);
            ApplyShipName();
        }

        /// <summary>The server applied our commit: parts it touched are ours no more; rebuild those someone else changed meanwhile.</summary>
        private void Confirm(int commitId)
        {
            if (!_commitParts.TryGetValue(commitId, out var ids)) return;
            _commitParts.Remove(commitId);
            _commitHold.Remove(commitId);
            foreach (var id in ids)
            {
                if (!_pending.TryGetValue(id, out var c) || c != commitId) continue;
                _pending.Remove(id);
                if (_foreign.Remove(id)) _dirty.Add(id);
            }
        }

        private void OnReject(Msg m)
        {
            _rejects++;
            LunaLog.Log($"[Coop] Editor: commit {m.CommitId} refused: {m.Text}");
            foreach (var op in m.Ops)
            {
                if (op.OpKind == EditorOpKind.Remove) Shared.Parts.Remove(op.Id);
                else Shared.ApplyOp(op);
                Shared.Invalidate();
                _dirty.Add(op.Id);
            }
            ApplyHeader(m);
            if (_commitParts.TryGetValue(m.CommitId, out var ids))
                foreach (var id in ids)
                {
                    if (_pending.TryGetValue(id, out var c) && c == m.CommitId) _pending.Remove(id);
                    _foreign.Remove(id);
                    _dirty.Add(id);
                }
            _commitParts.Remove(m.CommitId);

            // We tried to pick up something another player got first: let go of it.
            if (_commitHold.TryGetValue(m.CommitId, out var held) && held == _myHold && _myHold != 0)
            {
                DropHeld();
                _dirty.Add(held);
            }
            _commitHold.Remove(m.CommitId);
            Post(string.IsNullOrEmpty(m.Text) ? "Your change didn't go through" : m.Text);
        }

        #endregion

        #region Publishing local changes

        private struct LocalPart
        {
            public Part Part;
            public Scope Scope;
        }

        /// <summary>The parts this game owns the state of: the ship, the part in hand and loose parts (not other players' held parts).</summary>
        private Dictionary<uint, LocalPart> ScanLocal()
        {
            var result = new Dictionary<uint, LocalPart>();
            var e = EditorLogic.fetch;
            var root = CoopEditorParts.RootPart;
            var selected = CoopEditorParts.SelectedPart;
            void Add(Part p, Scope s)
            {
                if (p == null || p.partInfo == null || result.ContainsKey(p.persistentId)) return;
                var holder = Shared.HolderOf(p.persistentId);
                if (holder != null && holder != Me) return;
                result[p.persistentId] = new LocalPart { Part = p, Scope = s };
            }

            if (root != null && e.ship != null)
                foreach (var p in e.ship.parts) Add(p, Scope.Focus);
            if (selected != null && (e.ship == null || !e.ship.Contains(selected)))
                foreach (var p in CoopEditorParts.Subtree(selected)) Add(p, Scope.Held);
            foreach (var p in Part.allParts)
            {
                if (p == null || p.parent != null || p == root || p == selected || !p.frozen) continue;
                if (e.ship != null && e.ship.Contains(p)) continue;
                if (IsGhostRoot(p)) continue;
                foreach (var q in CoopEditorParts.Subtree(p)) Add(q, Scope.Loose);
            }
            return result;
        }

        private bool IsGhostRoot(Part p)
        {
            foreach (var g in _ghosts.Values)
                if (g.Root == p) return true;
            return false;
        }

        private void Publish(bool force)
        {
            if (!Joined || _applying || Facility < 0 || EditorLogic.fetch == null) return;
            _changed = false;
            _lastPublish = _lastPoll = Time.realtimeSinceStartup;
            var watch = Stopwatch.StartNew();

            var local = ScanLocal();
            var ops = new List<EditorOp>();
            foreach (var kv in local)
            {
                var id = kv.Key;
                var rec = CoopEditorParts.Record(kv.Value.Part);
                if (_known.TryGetValue(id, out var known) && (Shared.Parts.ContainsKey(id) || _pending.ContainsKey(id)))
                {
                    var patch = EditorRecord.MakePatch(known, rec);
                    if (patch != null) ops.Add(new EditorOp(EditorOpKind.Patch, id, patch.WriteBody()));
                }
                else if (!_known.ContainsKey(id) || !Shared.Parts.ContainsKey(id))
                {
                    ops.Add(new EditorOp(EditorOpKind.Create, id, rec.WriteBody()));
                }
                _known[id] = rec;
                _scope[id] = kv.Value.Scope;
            }

            foreach (var id in _known.Keys.ToArray())
            {
                if (local.ContainsKey(id)) continue;
                var holder = Shared.HolderOf(id);
                if (holder != null && holder != Me) { _known.Remove(id); continue; }
                _scope.TryGetValue(id, out var scope);
                _known.Remove(id);
                _scope.Remove(id);
                if (scope == Scope.Loose)
                {
                    // Stock KSP throws loose parts away on Load and New; they still belong to the shared build.
                    if (Shared.Parts.ContainsKey(id)) _dirty.Add(id);
                    continue;
                }
                if (Shared.Parts.ContainsKey(id) || _pending.ContainsKey(id))
                    ops.Add(new EditorOp(EditorOpKind.Remove, id, string.Empty));
            }

            // The part in hand.
            var selected = CoopEditorParts.SelectedPart;
            var held = selected != null && local.ContainsKey(selected.persistentId) ? selected.persistentId : 0u;
            uint release = 0, hold = 0;
            if (held != _myHold)
            {
                release = _myHold;
                hold = held;
                _myHold = held;
            }

            // The craft's root moved (load, new, re-root) while this game works on the craft.
            var rootPart = CoopEditorParts.RootPart;
            var focus = rootPart != null ? rootPart.persistentId : 0u;
            var setMain = false;
            var oldMain = Shared.MainRoot;
            if (focus != _focusRoot)
            {
                var wasMain = _focusRoot == 0 || _focusRoot == Shared.MainRoot || Shared.MainRoot == 0 || !Shared.Parts.ContainsKey(Shared.MainRoot);
                if (wasMain && focus != 0) setMain = true;
                _focusRoot = focus;
            }

            string shipName = null;
            var nameField = EditorLogic.fetch.shipNameField;
            if (nameField != null && focus != 0 && IsMainFocus() && nameField.text != Shared.ShipName)
                shipName = nameField.text;

            if (ops.Count == 0 && hold == 0 && release == 0 && !setMain && shipName == null)
            {
                Stats = $"scan {watch.ElapsedMilliseconds} ms, {local.Count} parts";
                return;
            }

            var commitId = ++_commitSerial;
            var touched = new List<uint>();
            foreach (var op in ops)
            {
                _pending[op.Id] = commitId;
                touched.Add(op.Id);
            }
            _commitParts[commitId] = touched;
            if (hold != 0) _commitHold[commitId] = hold;

            Send(CoopEditorMsgKind.Commit, d =>
            {
                d.CommitId = commitId;
                d.OpCount = ops.Count;
                d.Ops = ops.ToArray();
                if (hold != 0)
                {
                    d.HoldCount = 1;
                    d.HoldIds = new[] { hold };
                    d.HoldPlayers = new[] { Me };
                }
                if (release != 0)
                {
                    d.ReleaseCount = 1;
                    d.ReleaseIds = new[] { release };
                }
                d.SetMain = setMain;
                d.OldMain = oldMain;
                d.MainRoot = focus;
                if (shipName != null)
                {
                    d.HasShipName = true;
                    d.ShipName = shipName;
                }
            });
            _commits++;
            Stats = $"commit {commitId}: {ops.Count} ops, scan {watch.ElapsedMilliseconds} ms, {local.Count} parts";
            if (ops.Count > 0 || hold != 0 || release != 0)
                LunaLog.Log($"[Coop] Editor: commit {commitId}: {ops.Count(o => o.OpKind == EditorOpKind.Create)} new, " +
                            $"{ops.Count(o => o.OpKind == EditorOpKind.Patch)} changed, {ops.Count(o => o.OpKind == EditorOpKind.Remove)} removed" +
                            (hold != 0 ? $", holding {hold}" : string.Empty) + (release != 0 ? $", put down {release}" : string.Empty) +
                            (setMain ? $", craft root {oldMain}->{focus}" : string.Empty) + $" ({watch.ElapsedMilliseconds} ms)");
        }

        private bool IsMainFocus() =>
            Shared.MainRoot == 0 || !Shared.Parts.ContainsKey(Shared.MainRoot) || !Shared.Parts.ContainsKey(_focusRoot) ||
            Shared.RootOf(_focusRoot) == Shared.MainRoot;

        private void SendPose()
        {
            if (_myHold == 0) return;
            var sel = CoopEditorParts.SelectedPart;
            if (sel == null || sel.persistentId != _myHold) return;
            if (Time.realtimeSinceStartup - _lastPose < 0.1f) return;
            _lastPose = Time.realtimeSinceStartup;
            var p = sel.transform.position;
            var r = sel.transform.rotation;
            Send(CoopEditorMsgKind.Pose, d =>
            {
                d.PoseId = _myHold;
                d.Px = p.x; d.Py = p.y; d.Pz = p.z;
                d.Rx = r.x; d.Ry = r.y; d.Rz = r.z; d.Rw = r.w;
            });
        }

        #endregion

        #region Applying the shared build

        /// <summary>Builds the whole editor from the shared build (on joining).</summary>
        private void FullRebuild()
        {
            _applying = true;
            var watch = Stopwatch.StartNew();
            try
            {
                var e = EditorLogic.fetch;
                foreach (var p in Part.allParts.ToArray())
                    if (p != null && p.parent == null && p != CoopEditorParts.RootPart && (e.ship == null || !e.ship.Contains(p)))
                        UnityEngine.Object.DestroyImmediate(p.gameObject);
                _ghosts.Clear();

                var roots = Shared.Roots();
                var focus = Shared.Parts.ContainsKey(Shared.MainRoot) ? Shared.RootOf(Shared.MainRoot) : roots.OrderByDescending(r => Shared.Tree(r).Count).First();
                BuildShip(focus, freshHistory: true);
                foreach (var r in roots)
                    if (r != focus) BuildLoose(r);
                ApplyShipName();
            }
            finally
            {
                _applying = false;
            }
            AfterRebuild(watch);
        }

        /// <summary>Rebuilds the assemblies that changed (and those sharing parts with them).</summary>
        private void Reconcile()
        {
            var watch = Stopwatch.StartNew();
            var dirty = _dirty.ToArray();
            _dirty.Clear();

            var e = EditorLogic.fetch;
            var shipRoot = CoopEditorParts.RootPart;
            var selected = CoopEditorParts.SelectedPart;
            var heldRoot = selected != null && (e.ship == null || !e.ship.Contains(selected)) ? selected : null;
            var movingShip = selected != null && selected == shipRoot;

            // Where each part is here.
            var localRootOf = new Dictionary<uint, Part>();
            var localTrees = new Dictionary<Part, List<Part>>();
            void Index(Part root)
            {
                if (root == null || localTrees.ContainsKey(root)) return;
                var tree = CoopEditorParts.Subtree(root);
                localTrees[root] = tree;
                foreach (var p in tree)
                    if (!localRootOf.ContainsKey(p.persistentId)) localRootOf[p.persistentId] = root;
            }
            if (shipRoot != null) Index(shipRoot);
            foreach (var p in Part.allParts)
                if (p != null && p.parent == null && p != heldRoot && p != shipRoot && (e.ship == null || !e.ship.Contains(p)) && (p.frozen || IsGhostRoot(p)))
                    Index(p);

            // Close over trees: a rebuilt shared tree replaces every local tree holding one of its parts, and the reverse.
            var docRoots = new HashSet<uint>();
            var localRoots = new HashSet<Part>();
            var queue = new Queue<uint>(dirty);
            var seen = new HashSet<uint>();
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!seen.Add(id)) continue;
                if (Shared.Parts.ContainsKey(id) && Shared.HolderOf(id) != Me)
                {
                    var r = Shared.RootOf(id);
                    if (docRoots.Add(r))
                        foreach (var t in Shared.Tree(r)) queue.Enqueue(t);
                }
                if (localRootOf.TryGetValue(id, out var lr) && localRoots.Add(lr))
                    foreach (var p in localTrees[lr]) queue.Enqueue(p.persistentId);
            }
            if (docRoots.Count == 0 && localRoots.Count == 0) return;

            var shipAffected = shipRoot != null && localRoots.Contains(shipRoot);
            if (shipAffected && movingShip)
            {
                // We are carrying the whole ship: we own it until we put it down.
                localRoots.Remove(shipRoot);
                shipAffected = false;
                foreach (var id in Shared.Tree(Shared.RootOf(shipRoot.persistentId))) docRoots.Remove(id);
            }

            // Which shared tree is the ship now.
            var newFocus = _focusRoot;
            if (shipAffected || (shipRoot == null && _focusRoot != 0))
            {
                if (Shared.Parts.ContainsKey(_focusRoot)) newFocus = Shared.RootOf(_focusRoot);
                else
                {
                    // Our root is gone: follow most of our old parts, else the craft.
                    newFocus = 0;
                    if (shipRoot != null)
                    {
                        var votes = localTrees[shipRoot].Where(p => Shared.Parts.ContainsKey(p.persistentId))
                            .GroupBy(p => Shared.RootOf(p.persistentId)).OrderByDescending(g => g.Count()).FirstOrDefault();
                        if (votes != null) newFocus = votes.Key;
                    }
                    if (newFocus == 0 && Shared.Parts.ContainsKey(Shared.MainRoot)) newFocus = Shared.RootOf(Shared.MainRoot);
                }
                if (newFocus != 0 && Shared.HolderOf(newFocus) == Me) newFocus = 0;
                if (newFocus != 0 && !docRoots.Contains(newFocus))
                {
                    // It must not exist anywhere else here: drop the local trees holding its parts too.
                    docRoots.Add(newFocus);
                    foreach (var id in Shared.Tree(newFocus))
                        if (localRootOf.TryGetValue(id, out var lr)) localRoots.Add(lr);
                }
                shipAffected = true;
            }

            _applying = true;
            try
            {
                // 1. Drop the local copies (loose and ghost trees; the ship is replaced in step 2).
                foreach (var lr in localRoots)
                {
                    if (lr == shipRoot) continue;
                    foreach (var p in localTrees[lr]) Forget(p.persistentId);
                    foreach (var key in _ghosts.Where(kv => kv.Value.Root == lr).Select(kv => kv.Key).ToArray()) _ghosts.Remove(key);
                    UnityEngine.Object.DestroyImmediate(lr.gameObject);
                }
                if (shipAffected && shipRoot != null)
                    foreach (var p in localTrees[shipRoot]) Forget(p.persistentId);

                // 2. The ship.
                if (shipAffected)
                {
                    foreach (var key in _ghosts.Where(kv => kv.Value.IsShip).Select(kv => kv.Key).ToArray()) _ghosts.Remove(key);
                    if (newFocus != 0) BuildShip(newFocus, freshHistory: false);
                    else if (shipRoot != null)
                    {
                        CoopEditorParts.ClearShip();
                        _focusRoot = 0;
                    }
                }

                // 3. Everything else.
                foreach (var r in docRoots)
                    if (r != newFocus || !shipAffected) BuildLoose(r);
                ApplyShipName();
            }
            finally
            {
                _applying = false;
            }
            _rebuilds++;
            LunaLog.Log($"[Coop] Editor: rebuilt {docRoots.Count} assemblies{(shipAffected ? " (incl. the ship)" : string.Empty)} in {watch.ElapsedMilliseconds} ms");
            AfterRebuild(watch);
        }

        private void Forget(uint id)
        {
            _known.Remove(id);
            _scope.Remove(id);
        }

        private void BuildShip(uint root, bool freshHistory)
        {
            var ids = Shared.Tree(root);
            CoopEditorParts.LoadAsShip(CoopEditorParts.Craft(Shared, root, Shared.ShipName), freshHistory);
            var ship = EditorLogic.fetch.ship;
            if (ship != null) CoopEditorParts.KeepIds(ship.parts, ids);
            _focusRoot = root;
            if (ship != null)
                foreach (var p in ship.parts) Remember(p, Scope.Focus);
            var holder = Shared.HolderOf(root);
            if (holder != null && holder != Me && CoopEditorParts.RootPart != null)
            {
                foreach (var p in CoopEditorParts.Subtree(CoopEditorParts.RootPart)) Forget(p.persistentId);
                _ghosts[root] = new Ghost { Root = CoopEditorParts.RootPart, Holder = holder, IsShip = true };
                CoopEditorParts.Tint(CoopEditorParts.RootPart, PartnerColor, true);
            }
        }

        private void BuildLoose(uint root)
        {
            if (!Shared.Parts.ContainsKey(root)) return;
            var ids = Shared.Tree(root);
            var part = CoopEditorParts.SpawnLoose(CoopEditorParts.Craft(Shared, root, Shared.ShipName));
            if (part == null)
            {
                LunaLog.LogError($"[Coop] Editor: could not build assembly {root}");
                return;
            }
            var parts = CoopEditorParts.Subtree(part);
            CoopEditorParts.KeepIds(OrderLike(parts, ids), ids);
            var holder = Shared.HolderOf(root);
            if (holder != null && holder != Me)
            {
                _ghosts[root] = new Ghost { Root = part, Holder = holder };
                CoopEditorParts.Tint(part, PartnerColor, true);
                return;
            }
            foreach (var p in parts) Remember(p, Scope.Loose);
        }

        /// <summary>Parts of a freshly loaded tree in the order of the records they came from.</summary>
        private static List<Part> OrderLike(List<Part> parts, List<uint> ids)
        {
            var byId = new Dictionary<uint, Part>();
            foreach (var p in parts) byId[p.persistentId] = p;
            var ordered = new List<Part>();
            foreach (var id in ids)
                ordered.Add(byId.TryGetValue(id, out var p) ? p : null);
            // Parts whose id KSP changed: fill the gaps in order.
            var rest = new Queue<Part>(parts.Where(p => !ids.Contains(p.persistentId)));
            for (var i = 0; i < ordered.Count; i++)
                if (ordered[i] == null && rest.Count > 0) ordered[i] = rest.Dequeue();
            return ordered;
        }

        private void Remember(Part p, Scope scope)
        {
            if (p == null) return;
            _known[p.persistentId] = CoopEditorParts.Record(p);
            _scope[p.persistentId] = scope;
            _rebase.Add(p.persistentId);
        }

        private void AfterRebuild(Stopwatch watch)
        {
            // Parts finish starting over the next frames; take their state as the new base then, without sending it.
            _quietUntilFrame = Time.frameCount + 6;
            _rebaseFrame = Time.frameCount + 5;
            _changed = false;
            Stats = $"rebuild {watch.ElapsedMilliseconds} ms, {Shared.Parts.Count} parts";
        }

        private void Rebase()
        {
            var local = ScanLocal();
            foreach (var id in _rebase)
                if (local.TryGetValue(id, out var lp))
                {
                    _known[id] = CoopEditorParts.Record(lp.Part);
                    _scope[id] = lp.Scope;
                }
            _rebase.Clear();
            _changed = false;
        }

        private void ApplyShipName()
        {
            var e = EditorLogic.fetch;
            if (e == null || string.IsNullOrEmpty(Shared.ShipName) || !IsMainFocus()) return;
            if (e.shipNameField != null && e.shipNameField.text != Shared.ShipName)
            {
                _applying = true;
                try
                {
                    e.shipNameField.text = Shared.ShipName;
                    if (e.ship != null) e.ship.shipName = Shared.ShipName;
                }
                finally
                {
                    _applying = false;
                }
            }
        }

        /// <summary>Let go of the part in hand (the server gave it to someone else).</summary>
        private void DropHeld()
        {
            var sel = CoopEditorParts.SelectedPart;
            _myHold = 0;
            if (sel == null) return;
            _applying = true;
            try
            {
                if (sel != CoopEditorParts.RootPart)
                {
                    foreach (var p in CoopEditorParts.Subtree(sel)) Forget(p.persistentId);
                    UnityEngine.Object.DestroyImmediate(sel.gameObject);
                }
                CoopEditorParts.SelectedPart = null; // the editor notices ("part lost") and goes back to idle
            }
            finally
            {
                _applying = false;
            }
        }

        private void MoveGhosts()
        {
            if (_ghosts.Count == 0) return;
            // Stock Load and New destroy every loose part, other players' held parts too: build them again.
            foreach (var kv in _ghosts.Where(kv => kv.Value.Root == null).ToArray())
            {
                _ghosts.Remove(kv.Key);
                _dirty.Add(kv.Key);
            }
            var k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 18f);
            foreach (var g in _ghosts.Values)
            {
                if (g.Root == null || !g.HasPose) continue;
                var t = g.Root.transform;
                t.position = Vector3.Lerp(t.position, g.Pos, k);
                t.rotation = Quaternion.Slerp(t.rotation, g.Rot, k);
            }
        }

        #endregion

        #region Queries and actions (window, harness)

        /// <summary>The player holding this part, if it's someone else.</summary>
        public string HeldByOther(Part p)
        {
            if (p == null || !Joined) return null;
            var holder = Shared.HolderOf(p.persistentId);
            if (holder != null && holder != Me) return holder;
            foreach (var g in _ghosts.Values)
                if (g.Root != null && (g.Root == p || p.localRoot == g.Root)) return g.Holder;
            return null;
        }

        public struct Assembly
        {
            public uint Root;
            public string Name;
            public int Parts;
            public string Holder;
            public bool Mine;
            public bool Craft;
        }

        public List<Assembly> Assemblies()
        {
            var list = new List<Assembly>();
            if (!Joined) return list;
            var focus = Shared.Parts.ContainsKey(_focusRoot) ? Shared.RootOf(_focusRoot) : 0;
            foreach (var r in Shared.Roots())
            {
                var rec = Shared.Parts[r];
                var name = KSPUtil.GetPartName(rec.GetValue("part") ?? string.Empty);
                var info = PartLoader.getPartInfoByName(name);
                var holder = Shared.HolderOf(r);
                list.Add(new Assembly
                {
                    Root = r,
                    Name = r == Shared.MainRoot && !string.IsNullOrEmpty(Shared.ShipName) ? Shared.ShipName : info != null ? info.title : name,
                    Parts = Shared.Tree(r).Count,
                    Holder = holder,
                    Mine = r == focus,
                    Craft = r == Shared.MainRoot
                });
            }
            return list.OrderByDescending(a => a.Craft).ThenByDescending(a => a.Parts).ToList();
        }

        public IEnumerable<KeyValuePair<string, Vector3>> GhostLabels()
        {
            foreach (var g in _ghosts.Values)
                if (g.Root != null) yield return new KeyValuePair<string, Vector3>(g.Holder, g.Root.transform.position);
        }

        /// <summary>Work on another assembly: it becomes this game's ship; the current one is left loose.</summary>
        public string WorkOn(uint root)
        {
            if (!Joined) return "not in a shared build";
            if (!Shared.Parts.ContainsKey(root)) return "no such assembly";
            root = Shared.RootOf(root);
            if (CoopEditorParts.SelectedPart != null) return "put down the part you are holding first";
            var holder = Shared.HolderOf(root);
            if (holder != null && holder != Me) return $"{holder} is holding it";
            if (Shared.Parts.ContainsKey(_focusRoot) && Shared.RootOf(_focusRoot) == root) return "already working on it";

            Publish(force: true);
            var watch = Stopwatch.StartNew();
            var oldFocus = _focusRoot;
            _applying = true;
            try
            {
                // Remove the loose copy of the target, then load it as the ship (this destroys the old ship) and leave the old one loose.
                foreach (var p in Part.allParts.ToArray())
                    if (p != null && p.parent == null && p.frozen && p.persistentId == root)
                    {
                        foreach (var q in CoopEditorParts.Subtree(p)) Forget(q.persistentId);
                        UnityEngine.Object.DestroyImmediate(p.gameObject);
                    }
                if (CoopEditorParts.RootPart != null)
                    foreach (var p in CoopEditorParts.Subtree(CoopEditorParts.RootPart)) Forget(p.persistentId);
                BuildShip(root, freshHistory: true);
                if (oldFocus != 0 && Shared.Parts.ContainsKey(oldFocus))
                    BuildLoose(Shared.RootOf(oldFocus));
            }
            finally
            {
                _applying = false;
            }
            AfterRebuild(watch);
            LunaLog.Log($"[Coop] Editor: now working on assembly {root} ({watch.ElapsedMilliseconds} ms)");
            return "working on " + root;
        }

        /// <summary>Order-independent hash of the parts here (id, name, parent, position to 1 cm, resources) and of the shared build.</summary>
        public string Signature()
        {
            if (!Joined) return "-";
            var local = new List<string>();
            var e = EditorLogic.fetch;
            var all = new List<Part>();
            if (e.ship != null) all.AddRange(e.ship.parts);
            foreach (var p in Part.allParts)
                if (p != null && (e.ship == null || !e.ship.Contains(p)) && p != CoopEditorParts.SelectedPart &&
                    (p.localRoot == null || p.localRoot != CoopEditorParts.SelectedPart) && (p.frozen || IsGhostRoot(p.localRoot)))
                    all.Add(p);
            foreach (var p in all.Distinct())
                local.Add(Line(p.persistentId, p.partInfo.name, p.parent != null ? p.parent.persistentId : 0, p.transform.position,
                    string.Join(";", p.Resources.Cast<PartResource>().Select(r => r.resourceName + "=" + r.amount.ToString("F1")).ToArray())));
            var doc = new List<string>();
            foreach (var kv in Shared.Parts)
            {
                if (Shared.HolderOf(kv.Key) != null) continue;
                var pos = KSPUtil.ParseVector3(kv.Value.GetValue("pos") ?? "0,0,0");
                var res = string.Join(";", kv.Value.Nodes.Where(n => n.Name == "RESOURCE")
                    .Select(n => n.GetValue("name") + "=" + double.Parse(n.GetValue("amount") ?? "0", System.Globalization.CultureInfo.InvariantCulture).ToString("F1")).ToArray());
                doc.Add(Line(kv.Key, KSPUtil.GetPartName(kv.Value.GetValue("part")), Shared.ParentOf(kv.Key), pos, res));
            }
            var localHeldFree = local.Where(l => !IsHeldLine(l)).ToList();
            return $"local={Hash(localHeldFree)}/{localHeldFree.Count} doc={Hash(doc)}/{doc.Count}";
        }

        private bool IsHeldLine(string line)
        {
            var id = uint.Parse(line.Substring(0, line.IndexOf('|')));
            return Shared.HolderOf(id) != null;
        }

        private static string Line(uint id, string name, uint parent, Vector3 pos, string res) =>
            $"{id}|{name}|{parent}|{Mathf.RoundToInt(pos.x * 100)},{Mathf.RoundToInt(pos.y * 100)},{Mathf.RoundToInt(pos.z * 100)}|{res}";

        private static string Hash(List<string> lines)
        {
            lines.Sort(StringComparer.Ordinal);
            unchecked
            {
                var h = 17L;
                foreach (var l in lines)
                    foreach (var c in l)
                        h = h * 31 + c;
                return (h & 0xFFFFFFFF).ToString("x8");
            }
        }

        public string Status()
        {
            if (!Active) return $"off scene={HighLogic.LoadedScene}";
            var asm = string.Join(" ", Assemblies().Select(a => $"[{a.Root}:{a.Parts}{(a.Craft ? ":craft" : "")}{(a.Mine ? ":mine" : "")}{(a.Holder != null ? ":held-" + a.Holder : "")}]").ToArray());
            return $"facility={Name(Facility)} joined={Joined} rev={Shared.Rev} parts={Shared.Parts.Count} focus={_focusRoot} hold={_myHold} " +
                   $"pending={_pending.Count} ghosts={_ghosts.Count} commits={_commits} rebuilds={_rebuilds} rejects={_rejects} " +
                   $"ship={EditorLogic.fetch?.ship?.parts.Count} sel={CoopEditorParts.SelectedPart?.persistentId} {Signature()} {asm} | {Stats}";
        }

        public void RequestPublish() => _changed = true;

        /// <summary>These parts are being deleted on purpose (harness): send their removal rather than restore them.</summary>
        public void MarkDeleted(IEnumerable<uint> ids)
        {
            foreach (var id in ids)
                if (_scope.ContainsKey(id)) _scope[id] = Scope.Held;
        }

        private float _lastStatus;

        private void PublishStatus()
        {
            if (!CoopDev.CoopDevSystem.HarnessOn || Time.realtimeSinceStartup - _lastStatus < 0.5f) return;
            _lastStatus = Time.realtimeSinceStartup;
            var text = Status();
            lock (CoopDev.CoopDevSystem.Extra) CoopDev.CoopDevSystem.Extra["build"] = text;
        }

        private static string Name(int facility) => facility == 1 ? "SPH" : "VAB";

        private static void Post(string text, float seconds = 4f)
        {
            if (!string.IsNullOrEmpty(text))
                LunaScreenMsg.PostScreenMessage(text, seconds, ScreenMessageStyle.UPPER_CENTER);
        }

        #endregion
    }
}
