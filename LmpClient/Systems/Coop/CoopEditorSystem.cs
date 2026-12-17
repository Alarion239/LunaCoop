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
    public partial class CoopEditorSystem : System<CoopEditorSystem>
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
            public bool HasShipName, HasCrew, HasNames;
            public string Crew, Names;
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
                HasCrew = d.HasCrew;
                Crew = d.Crew;
                HasNames = d.HasNames;
                Names = d.Names;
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
        /// <summary>Changes that landed under the part in this game's hand: rebuilt once it is put down.</summary>
        private readonly HashSet<uint> _deferred = new HashSet<uint>();
        private readonly Dictionary<uint, Ghost> _ghosts = new Dictionary<uint, Ghost>();
        private readonly HashSet<uint> _rebase = new HashSet<uint>();
        /// <summary>Our commits the server hasn't answered yet, oldest first: laid over the shared build whenever we rebuild.</summary>
        private readonly List<EditorCommit> _unconfirmed = new List<EditorCommit>();
        /// <summary>Holds to let go of again: their release was in a commit the server refused.</summary>
        private readonly HashSet<uint> _releaseAgain = new HashSet<uint>();

        /// <summary>
        /// Set when the editor opens with a craft the player brought back (revert to VAB/SPH): joining the shared
        /// build keeps it, instead of swapping it for the build's craft.
        /// </summary>
        public static bool KeepCraftOnJoin;
        /// <summary>The assembly the craft brought back was launched from (0: unknown or not from this build).</summary>
        public static uint CarriedFromAssembly;
        /// <summary>The assembly this game launched last; the launch save records it.</summary>
        public static uint LastLaunchedAssembly;
        /// <summary>The test harness launches a craft file, not the editor's ship: it isn't from the build.</summary>
        public static bool LaunchingCraftFile;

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
            _deferred.Clear();
            _ghosts.Clear();
            _rebase.Clear();
            _unconfirmed.Clear();
            _releaseAgain.Clear();
            Others.Clear();
            _focusRoot = 0;
            _myHold = 0;
            _changed = false;
            _applying = false;
            ResetCrew();
            while (_incoming.TryDequeue(out _)) { }
        }

        private void OnSceneReady(GameScenes scene)
        {
            // The editor reports itself ready more than once; leaving it (OnSceneLoadRequested) is what ends a visit.
            if (Facility >= 0 && scene == GameScenes.EDITOR) return;
            // A late "ready" from the scene before (the Space Center, when a revert opens the editor right after it
            // loads) is not a new visit.
            if (scene != HighLogic.LoadedScene) return;
            Reset();
            _sceneSince = Time.realtimeSinceStartup;
        }

        private void OnSceneLoadRequested(GameScenes target)
        {
            if (Facility < 0) return; // a Join went out: always say goodbye, even if the build hasn't arrived yet
            if (target == GameScenes.FLIGHT) LastLaunchedAssembly = Joined && Shared.Parts.ContainsKey(_focusRoot) && !LaunchingCraftFile ? _focusRoot : 0;
            LaunchingCraftFile = false;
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
            d.HasCrew = false;
            d.Crew = string.Empty;
            d.HasNames = false;
            d.Names = string.Empty;
            d.OpCount = 0;
            d.HoldCount = 0;
            d.ReleaseCount = 0;
            fill(d);
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(d));
        }

        #endregion

        #region Main loop

        private float _lastTickError = -10f;
        private int _pollLogs;

        /// <summary>
        /// LMP disconnects on any exception that leaves a system's routine, and the reload after that can leave KSP
        /// broken: an error in the shared build is logged (at most once a second) and the game goes on.
        /// </summary>
        private void Tick()
        {
            try
            {
                TickInner();
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _lastTickError < 1f) return;
                _lastTickError = Time.realtimeSinceStartup;
                LunaLog.LogError($"[Coop] Editor: {e}");
            }
        }

        private void TickInner()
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
            try
            {
                PublishStatus();
            }
            catch (Exception e)
            {
                // The test harness's status: never worth a disconnect.
                LunaLog.LogError($"[Coop] Editor: status: {e.Message}");
            }
            if (!Active || !Joined) return;
            try
            {
                if (_rebase.Count > 0 && Time.frameCount >= _rebaseFrame) Rebase();
                if (Time.frameCount < _quietUntilFrame) return;
                if (_deferred.Count > 0 && CoopEditorParts.SelectedPart == null)
                {
                    _dirty.UnionWith(_deferred);
                    _deferred.Clear();
                }
                if (_dirty.Count == 0) CrewTick();
                if (_dirty.Count > 0 && !_applying)
                {
                    // Our own changes go out first: the rebuild lays them over the shared build, so it can't undo them.
                    Publish(force: true);
                    Reconcile();
                    return;
                }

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
            if (m.HasNames) Shared.Names = m.Names ?? string.Empty;
            if (m.HasCrew && (m.Crew ?? string.Empty) != Shared.Crew)
            {
                CrewUpdateArriving();
                Shared.Crew = m.Crew ?? string.Empty;
            }
            Shared.Rev = m.Rev;
            foreach (var kv in m.Holds)
                if (kv.Value != Me) Others.Add(kv.Value);
        }

        private void OnSnapshot(Msg m)
        {
            ResetCrew();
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
            _unconfirmed.Clear();
            _commitParts.Clear();
            _commitHold.Clear();

            var keepCraft = KeepCraftOnJoin;
            var carriedFrom = CarriedFromAssembly;
            KeepCraftOnJoin = false;
            CarriedFromAssembly = 0;

            if (Shared.Parts.Count == 0)
            {
                // Nobody has built anything here yet: this game's craft becomes the shared build.
                LunaLog.Log("[Coop] Editor: shared build is empty, sharing this craft");
                _focusRoot = 0;
                Publish(force: true);
                return;
            }

            LunaLog.Log($"[Coop] Editor: loading the shared build ({Shared.Parts.Count} parts, {Shared.Roots().Count} assemblies)");
            var carried = keepCraft ? CoopEditorParts.RootPart : null;
            if (carried != null)
            {
                // Back from a revert with a craft: keep working on it.
                // Launching can give parts new ids (when a vessel in the world uses theirs), so go by the assembly
                // recorded at launch first, and by shared part ids only for a craft launched some other way.
                var inBuild = carriedFrom != 0 && Shared.Parts.ContainsKey(carriedFrom) ? carriedFrom
                    : CoopEditorParts.Subtree(carried).Select(p => p.persistentId).FirstOrDefault(Shared.Parts.ContainsKey);
                if (inBuild != 0)
                {
                    // It was launched from this build: work on that assembly again (the build has the latest of it).
                    var launchedAs = EditorLogic.fetch.ship != null ? EditorLogic.fetch.ship.shipName : null;
                    FullRebuild(Shared.RootOf(inBuild));
                    // An assembly with no name of its own keeps the name it flew under (the next publish shares it).
                    if (!IsMainFocus() && Shared.NameOf(_focusRoot) == null && !string.IsNullOrEmpty(launchedAs))
                        SetNameField(launchedAs, share: true);
                    LunaLog.Log($"[Coop] Editor: back on assembly {_focusRoot}, the craft that was launched");
                }
                else
                {
                    // A craft from outside the build: it joins the build as an assembly of its own.
                    KeepShipAndBuildAround(carried);
                    LunaLog.Log($"[Coop] Editor: added the craft brought back ({CoopEditorParts.Subtree(carried).Count} parts) as an assembly");
                }
                Post(Others.Count > 0 ? $"Back in the shared build with {string.Join(", ", Others.ToArray())}; your craft is the one you're on" : "Back in the shared build; your craft is the one you're on");
                return;
            }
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
            ConfirmCrew(commitId);
            _unconfirmed.RemoveAll(c => c.CommitId == commitId);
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
            ConfirmCrew(m.CommitId);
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

            // A refused commit that put something down leaves it held on the server: put it down again.
            var refused = _unconfirmed.FirstOrDefault(c => c.CommitId == m.CommitId);
            _unconfirmed.RemoveAll(c => c.CommitId == m.CommitId);
            if (refused != null)
                foreach (var r in refused.Release)
                    if (r != _myHold)
                    {
                        _releaseAgain.Add(r);
                        _changed = true;
                    }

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
            var wasChanged = _changed;
            _changed = false;
            _lastPublish = _lastPoll = Time.realtimeSinceStartup;
            var watch = Stopwatch.StartNew();

            var local = ScanLocal();
            var ops = new List<EditorOp>();
            foreach (var kv in local)
            {
                var id = kv.Key;
                if (kv.Value.Scope == Scope.Held && _known.ContainsKey(id) && (Shared.Parts.ContainsKey(id) || _pending.ContainsKey(id)))
                {
                    // In hand it moves every frame; the pose stream shows that. Its new state goes out when it is put down.
                    _scope[id] = Scope.Held;
                    continue;
                }
                var rec = CoopEditorParts.Record(kv.Value.Part);
                if (_known.TryGetValue(id, out var known))
                {
                    if (!Shared.Parts.ContainsKey(id) && !_pending.ContainsKey(id))
                    {
                        // Someone else removed it (or the server refused it): the rebuild takes it away here too.
                        _dirty.Add(id);
                        continue;
                    }
                    var patch = EditorRecord.MakePatch(known, rec);
                    if (patch != null)
                    {
                        ops.Add(new EditorOp(EditorOpKind.Patch, id, patch.WriteBody()));
                        if (!force && !wasChanged && _pollLogs++ < 200)
                            LunaLog.Log($"[Coop] Editor: scan found {id} changed without an event: {patch.WriteBody().Replace('\n', ' ').Substring(0, Math.Min(300, patch.WriteBody().Length))}");
                    }
                }
                else
                {
                    ops.Add(new EditorOp(EditorOpKind.Create, id, rec.WriteBody()));
                    _placedHere.Add(id);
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
            uint hold = 0;
            var releases = new List<uint>();
            if (held != _myHold)
            {
                if (_myHold != 0) releases.Add(_myHold);
                hold = held;
                _myHold = held;
            }
            foreach (var r in _releaseAgain)
                if (r != _myHold && !releases.Contains(r)) releases.Add(r);
            _releaseAgain.Clear();

            // The craft's root moved (load, new, re-root) while this game works on the craft.
            var rootPart = CoopEditorParts.RootPart;
            var focus = rootPart != null ? rootPart.persistentId : 0u;
            var setMain = false;
            var oldMain = Shared.MainRoot;
            var focusMoved = focus != _focusRoot;
            if (focus != _focusRoot)
            {
                var wasMain = _focusRoot == 0 || _focusRoot == Shared.MainRoot || Shared.MainRoot == 0 || !Shared.Parts.ContainsKey(Shared.MainRoot);
                if (wasMain && focus != 0) setMain = true;
                _focusRoot = focus;
            }

            string shipName = null;
            var nameField = EditorLogic.fetch.shipNameField;
            string names = null;
            if (nameField != null && focus != 0 && (setMain || IsMainFocus()))
            {
                if (nameField.text != Shared.ShipName) shipName = nameField.text;
            }
            else if (nameField != null && focus != 0 && !string.IsNullOrEmpty(nameField.text) && nameField.text != DisplayName(focus) &&
                     (focusMoved || Shared.Parts.ContainsKey(focus)))
            {
                // Another assembly than the craft: its own name (typed in, loaded, or the craft brought back by a revert).
                names = EditorCrew.Format(new Dictionary<uint, string[]> { [focus] = new[] { nameField.text } });
            }

            if (ops.Count == 0 && hold == 0 && releases.Count == 0 && !setMain && shipName == null && names == null)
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
            var commit = new EditorCommit { CommitId = commitId, SetMain = setMain, OldMain = oldMain, NewMain = focus, ShipName = shipName, Names = names };
            commit.Ops.AddRange(ops);
            if (hold != 0) commit.Hold.Add(hold);
            commit.Release.AddRange(releases);
            _unconfirmed.Add(commit);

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
                if (releases.Count > 0)
                {
                    d.ReleaseCount = releases.Count;
                    d.ReleaseIds = releases.ToArray();
                }
                d.SetMain = setMain;
                d.OldMain = oldMain;
                d.MainRoot = focus;
                if (shipName != null)
                {
                    d.HasShipName = true;
                    d.ShipName = shipName;
                }
                if (names != null)
                {
                    d.HasNames = true;
                    d.Names = names;
                }
            });
            _commits++;
            Stats = $"commit {commitId}: {ops.Count} ops, scan {watch.ElapsedMilliseconds} ms, {local.Count} parts";
            if (ops.Count > 0 || hold != 0 || releases.Count > 0)
                LunaLog.Log($"[Coop] Editor: commit {commitId}: {ops.Count(o => o.OpKind == EditorOpKind.Create)} new, " +
                            $"{ops.Count(o => o.OpKind == EditorOpKind.Patch)} changed, {ops.Count(o => o.OpKind == EditorOpKind.Remove)} removed" +
                            (hold != 0 ? $", holding {hold}" : string.Empty) + (releases.Count > 0 ? $", put down {string.Join(",", releases.Select(r => r.ToString()).ToArray())}" : string.Empty) +
                            (setMain ? $", craft root {oldMain}->{focus}" : string.Empty) + $" ({watch.ElapsedMilliseconds} ms)" +
                            (ops.Any(o => o.OpKind == EditorOpKind.Remove) ? " removed: " + string.Join(",", ops.Where(o => o.OpKind == EditorOpKind.Remove).Select(o => o.Id.ToString()).ToArray()) : string.Empty));
        }

        /// <summary>
        /// Whether this game works on the build's craft. An assembly the server doesn't have yet counts only when
        /// this game's publish makes it the craft (a load or New while on the craft): see setMain in Publish.
        /// </summary>
        private bool IsMainFocus() =>
            Shared.MainRoot == 0 || !Shared.Parts.ContainsKey(Shared.MainRoot) ||
            (Shared.Parts.ContainsKey(_focusRoot) && Shared.RootOf(_focusRoot) == Shared.MainRoot);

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

        /// <summary>
        /// Keeps this game's ship (a craft brought back from a revert) and builds every shared assembly loose around
        /// it; the next publish adds the ship to the build as an assembly of its own.
        /// </summary>
        private void KeepShipAndBuildAround(Part shipRoot)
        {
            _applying = true;
            var watch = Stopwatch.StartNew();
            try
            {
                var e = EditorLogic.fetch;
                foreach (var p in Part.allParts.ToArray())
                    if (p != null && p.parent == null && p != shipRoot && (e.ship == null || !e.ship.Contains(p)))
                        UnityEngine.Object.DestroyImmediate(p.gameObject);
                if (CoopEditorParts.SelectedPart == null) CoopEditorParts.SelectedPart = null;
                _ghosts.Clear();

                var doc = View();
                foreach (var r in doc.Roots()) BuildLoose(doc, r);
                _focusRoot = shipRoot.persistentId;
            }
            finally
            {
                _applying = false;
            }
            AfterRebuild(watch);
            Publish(force: true);
        }

        /// <summary>Builds the whole editor from the shared build (on joining), working on focusRoot's assembly if given.</summary>
        private void FullRebuild(uint focusRoot = 0)
        {
            _applying = true;
            var watch = Stopwatch.StartNew();
            try
            {
                var e = EditorLogic.fetch;
                foreach (var p in Part.allParts.ToArray())
                    if (p != null && p.parent == null && p != CoopEditorParts.RootPart && (e.ship == null || !e.ship.Contains(p)))
                        UnityEngine.Object.DestroyImmediate(p.gameObject);
                // A part picked from the parts list before the build arrived was among them: let go of it.
                if (CoopEditorParts.SelectedPart == null) CoopEditorParts.SelectedPart = null;
                _ghosts.Clear();

                var doc = View();
                var roots = doc.Roots();
                var focus = focusRoot != 0 && doc.Parts.ContainsKey(focusRoot) ? doc.RootOf(focusRoot)
                    : doc.Parts.ContainsKey(doc.MainRoot) ? doc.RootOf(doc.MainRoot) : roots.OrderByDescending(r => doc.Tree(r).Count).First();
                BuildShip(doc, focus, freshHistory: true);
                foreach (var r in roots)
                    if (r != focus) BuildLoose(doc, r);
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
            var doc = View();
            var dirty = _dirty.ToArray();
            _dirty.Clear();

            var e = EditorLogic.fetch;
            var shipRoot = CoopEditorParts.RootPart;
            var selected = CoopEditorParts.SelectedPart;
            var heldRoot = selected != null && (e.ship == null || !e.ship.Contains(selected)) ? selected : null;
            var movingShip = selected != null && selected == shipRoot;
            // What this game holds right now is its own until it puts it down; a hold the server still lists for
            // us on anything else is stale (its release is on the way) and doesn't protect it.
            var heldIds = new HashSet<uint>();
            if (heldRoot != null)
                foreach (var p in CoopEditorParts.Subtree(heldRoot)) heldIds.Add(p.persistentId);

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

            // A change that hangs under the part in hand (someone attached to it just before we picked it up) waits:
            // the part in hand is ours until we put it down, then its tree is rebuilt with the change.
            foreach (var id in dirty)
            {
                if (heldIds.Count == 0 || !doc.Parts.ContainsKey(id)) continue;
                for (var a = id; a != 0; a = doc.ParentOf(a))
                    if (heldIds.Contains(a))
                    {
                        _deferred.Add(id);
                        break;
                    }
            }
            if (_deferred.Count > 0)
            {
                dirty = dirty.Where(id => !_deferred.Contains(id)).ToArray();
                LunaLog.Log($"[Coop] Editor: {_deferred.Count} changes under the part in hand wait until it is put down");
            }

            // Close over trees: a rebuilt shared tree replaces every local tree holding one of its parts, and the reverse.
            var docRoots = new HashSet<uint>();
            var localRoots = new HashSet<Part>();
            var queue = new Queue<uint>(dirty);
            var seen = new HashSet<uint>();
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!seen.Add(id)) continue;
                if (doc.Parts.ContainsKey(id) && !heldIds.Contains(id))
                {
                    var r = doc.RootOf(id);
                    if (docRoots.Add(r))
                        foreach (var t in doc.Tree(r)) queue.Enqueue(t);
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
                foreach (var id in doc.Tree(doc.RootOf(shipRoot.persistentId))) docRoots.Remove(id);
            }

            // Which shared tree is the ship now.
            var newFocus = _focusRoot;
            if (shipRoot == null && _focusRoot == 0 && selected == null && doc.Parts.ContainsKey(doc.MainRoot))
            {
                // Nothing on this game's stand: the craft that just arrived becomes what it works on.
                var main = doc.RootOf(doc.MainRoot);
                if (docRoots.Contains(main) && doc.HolderOf(main) == null) _focusRoot = main;
            }
            if (shipAffected || (shipRoot == null && _focusRoot != 0))
            {
                if (doc.Parts.ContainsKey(_focusRoot)) newFocus = doc.RootOf(_focusRoot);
                else
                {
                    // Our root is gone: follow most of our old parts, else the craft.
                    newFocus = 0;
                    if (shipRoot != null)
                    {
                        var votes = localTrees[shipRoot].Where(p => doc.Parts.ContainsKey(p.persistentId))
                            .GroupBy(p => doc.RootOf(p.persistentId)).OrderByDescending(g => g.Count()).FirstOrDefault();
                        if (votes != null) newFocus = votes.Key;
                    }
                    if (newFocus == 0 && doc.Parts.ContainsKey(doc.MainRoot)) newFocus = doc.RootOf(doc.MainRoot);
                }
                if (newFocus != 0 && heldIds.Contains(newFocus)) newFocus = 0;
                if (newFocus != 0 && !docRoots.Contains(newFocus))
                {
                    // It must not exist anywhere else here: drop the local trees holding its parts too.
                    docRoots.Add(newFocus);
                    foreach (var id in doc.Tree(newFocus))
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
                    if (newFocus != 0) BuildShip(doc, newFocus, freshHistory: false);
                    else if (shipRoot != null)
                    {
                        CoopEditorParts.ClearShip();
                        _focusRoot = 0;
                    }
                }

                // 3. Everything else.
                foreach (var r in docRoots)
                    if (r != newFocus || !shipAffected) BuildLoose(doc, r);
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

        /// <summary>The shared build with our commits the server hasn't answered yet laid over it.</summary>
        private EditorDoc View()
        {
            if (_unconfirmed.Count == 0) return Shared;
            var view = Shared.Fork();
            foreach (var c in _unconfirmed) view.ApplyUnchecked(c, Me);
            return view;
        }

        private void Forget(uint id)
        {
            _known.Remove(id);
            _scope.Remove(id);
        }

        private void BuildShip(EditorDoc doc, uint root, bool freshHistory)
        {
            var ids = doc.Tree(root);
            CoopEditorParts.LoadAsShip(CoopEditorParts.Craft(doc, root, doc.NameOf(root) ?? DisplayName(root) ?? doc.ShipName), freshHistory);
            var ship = EditorLogic.fetch.ship;
            if (ship != null) CoopEditorParts.KeepIds(ship.parts, ids);
            _focusRoot = root;
            // Loading a ship this way (as Undo does) leaves the name box as it was: show this assembly's name.
            SetNameField(root == doc.MainRoot && !string.IsNullOrEmpty(doc.ShipName) ? doc.ShipName : doc.NameOf(root) ?? DisplayName(root));
            if (ship != null)
                foreach (var p in ship.parts) Remember(p, Scope.Focus);
            var holder = doc.HolderOf(root);
            if (holder != null && holder != Me && CoopEditorParts.RootPart != null)
            {
                foreach (var p in CoopEditorParts.Subtree(CoopEditorParts.RootPart)) Forget(p.persistentId);
                _ghosts[root] = new Ghost { Root = CoopEditorParts.RootPart, Holder = holder, IsShip = true };
                CoopEditorParts.Tint(CoopEditorParts.RootPart, PartnerColor, true);
            }
        }

        private void BuildLoose(EditorDoc doc, uint root)
        {
            if (!doc.Parts.ContainsKey(root)) return;
            var ids = doc.Tree(root);
            var part = CoopEditorParts.SpawnLoose(CoopEditorParts.Craft(doc, root, doc.NameOf(root) ?? doc.ShipName));
            if (part == null)
            {
                LunaLog.LogError($"[Coop] Editor: could not build assembly {root}");
                return;
            }
            var parts = CoopEditorParts.Subtree(part);
            CoopEditorParts.KeepIds(OrderLike(parts, ids), ids);
            var holder = doc.HolderOf(root);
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
            ScheduleCrewApply(6, refill: true); // KSP refilled the seats with its default crew: put the shared crew back
            _changed = false;
            Stats = $"rebuild {watch.ElapsedMilliseconds} ms, {Shared.Parts.Count} parts";
        }

        private void Rebase()
        {
            // Parts settle their module state over the first frames: take that in as the base, so it isn't sent back.
            // How parts hang together is never taken in: a part the player attached meanwhile must still go out.
            // Nor are fuel amounts or placement: they never settle by themselves (measured: what settles is staging
            // order and module state), so a change there is the player's, e.g. a fuel slider moved right after a rebuild.
            var local = ScanLocal();
            foreach (var id in _rebase)
                if (local.TryGetValue(id, out var lp) && _known.TryGetValue(id, out var built))
                {
                    var drift = EditorRecord.MakePatch(built, CoopEditorParts.Record(lp.Part), key => !IsTopology(key) && !IsPlayerEdit(key));
                    if (drift != null) _known[id] = EditorRecord.ApplyPatch(built, drift);
                    _scope[id] = lp.Scope;
                }
            _rebase.Clear();
        }

        private static bool IsPlayerEdit(string key) =>
            key.StartsWith("RESOURCE:", StringComparison.Ordinal) || key == "pos" || key == "rot" || key == "attRot" || key == "attRot0";

        private static bool IsTopology(string key) =>
            key.StartsWith("link:", StringComparison.Ordinal) || key.StartsWith("sym:", StringComparison.Ordinal) ||
            key.StartsWith("attN:", StringComparison.Ordinal) || key.StartsWith("srfN", StringComparison.Ordinal) ||
            key == "part" || key == "attm";

        /// <summary>The assembly's name, or its top part's title if it has none.</summary>
        private string DisplayName(uint root)
        {
            var name = Shared.NameOf(root);
            if (!string.IsNullOrEmpty(name)) return name;
            if (!Shared.Parts.TryGetValue(root, out var rec)) return null;
            var part = KSPUtil.GetPartName(rec.GetValue("part") ?? string.Empty);
            var info = PartLoader.getPartInfoByName(part);
            return info != null ? info.title : part;
        }

        /// <param name="share">Leave it for the next publish to share (a name of the player's); else it's shown as the build's.</param>
        private void SetNameField(string name, bool share = false)
        {
            var e = EditorLogic.fetch;
            if (e == null || e.shipNameField == null || string.IsNullOrEmpty(name) || e.shipNameField.text == name) return;
            var was = _applying;
            _applying = !share || was;
            try
            {
                e.shipNameField.text = name;
                if (e.ship != null) e.ship.shipName = name;
            }
            finally
            {
                _applying = was;
            }
        }

        /// <summary>Shows the name of the assembly this game works on: the craft's, or that assembly's own.</summary>
        private void ApplyShipName()
        {
            var e = EditorLogic.fetch;
            if (e == null) return;
            var name = IsMainFocus() ? Shared.ShipName : Shared.Parts.ContainsKey(_focusRoot) ? Shared.NameOf(Shared.RootOf(_focusRoot)) : null;
            if (string.IsNullOrEmpty(name)) return;
            if (e.shipNameField != null && e.shipNameField.text != name)
            {
                _applying = true;
                try
                {
                    e.shipNameField.text = name;
                    if (e.ship != null) e.ship.shipName = name;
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
                    Name = Shared.NameOf(r) ?? (info != null ? info.title : name),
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
                var doc = View();
                BuildShip(doc, root, freshHistory: true);
                if (oldFocus != 0 && doc.Parts.ContainsKey(oldFocus))
                    BuildLoose(doc, doc.RootOf(oldFocus));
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
            if (e.ship != null) all.AddRange(e.ship.parts.Where(p => p != null)); // a destroyed part compares equal to null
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
            var crew = Joined ? CrewStatus() : string.Empty;
            lock (CoopDev.CoopDevSystem.Extra)
            {
                CoopDev.CoopDevSystem.Extra["build"] = text;
                CoopDev.CoopDevSystem.Extra["crew"] = crew;
            }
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
