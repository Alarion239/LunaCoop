using LmpCommon.Coop;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Server;
using Server.Client;
using Server.Context;
using Server.Log;
using Server.Server;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Server.System
{
    /// <summary>
    /// LunaCoop building together. Keeps one shared build per building (VAB, SPH): every part as a record, which
    /// player holds which part, and which assembly is the craft. Players in the same building send their changes
    /// here; each change is merged entry by entry and sent to everyone in that building in one order.
    /// Saved in Universe/CoopEditor so a build survives leaving the building and server restarts.
    /// </summary>
    public static class CoopEditorSystem
    {
        private static readonly string[] Names = { "VAB", "SPH" };
        private const int SaveDelayMs = 2000;

        private class Building
        {
            public string Name;
            public EditorDoc Doc = new EditorDoc();
            public readonly HashSet<ClientStructure> Members = new HashSet<ClientStructure>();
            public bool SaveScheduled;
        }

        private static readonly object Lock = new object();
        private static Building[] _buildings;

        public static string EditorPath => Path.Combine(ServerContext.UniverseDirectory, "CoopEditor");

        private static Building[] Buildings
        {
            get
            {
                if (_buildings != null) return _buildings;
                _buildings = new Building[Names.Length];
                for (var i = 0; i < Names.Length; i++)
                {
                    _buildings[i] = new Building { Name = Names[i] };
                    var file = Path.Combine(EditorPath, Names[i] + ".txt");
                    try
                    {
                        if (File.Exists(file))
                        {
                            _buildings[i].Doc = EditorDoc.Load(File.ReadAllText(file));
                            LunaLog.Normal($"[Coop] Shared {Names[i]} build loaded: {_buildings[i].Doc.Parts.Count} parts");
                        }
                    }
                    catch (Exception e)
                    {
                        LunaLog.Error($"[Coop] Could not load the shared {Names[i]} build: {e.Message}");
                    }
                }
                return _buildings;
            }
        }

        public static void HandleMessage(ClientStructure client, VesselCoopEditorMsgData data)
        {
            if (!SharedWarpSystem.Enabled) return;
            if (data.Facility < 0 || data.Facility >= Names.Length) return;
            try
            {
                lock (Lock)
                {
                    var b = Buildings[data.Facility];
                    switch ((CoopEditorMsgKind)data.Kind)
                    {
                        case CoopEditorMsgKind.Join:
                            Join(client, b);
                            break;
                        case CoopEditorMsgKind.Leave:
                            Leave(client, b, data.Text);
                            break;
                        case CoopEditorMsgKind.Commit:
                            Commit(client, b, data);
                            break;
                        case CoopEditorMsgKind.Pose:
                            RelayPose(client, b, data);
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                LunaLog.Error($"[Coop] Building together error: {e}");
            }
        }

        /// <summary>A player disconnected: they leave whichever building they were in.</summary>
        public static void PlayerLeft(ClientStructure client)
        {
            lock (Lock)
            {
                if (_buildings == null) return;
                foreach (var b in _buildings)
                    if (b.Members.Contains(client) || b.Doc.Holds.ContainsValue(client.PlayerName))
                        Leave(client, b, string.Empty);
            }
        }

        private static void Join(ClientStructure client, Building b)
        {
            foreach (var other in Buildings)
                if (other != b && other.Members.Contains(client))
                    Leave(client, other, string.Empty);

            b.Members.Add(client);
            // A game that comes back holds nothing.
            if (b.Doc.ReleaseAll(client.PlayerName))
                SendUpdate(b, client.PlayerName, 0, new List<EditorOp>());

            var msg = NewMsg(CoopEditorMsgKind.Snapshot, b);
            msg.Text = string.Join(",", b.Members.Where(m => !Equals(m, client)).Select(m => m.PlayerName));
            msg.OpCount = b.Doc.Parts.Count;
            msg.Ops = b.Doc.Parts.Select(kv => new EditorOp(EditorOpKind.Create, kv.Key, kv.Value.WriteBody())).ToArray();
            MessageQueuer.SendToClient<VesselSrvMsg>(client, msg);

            var others = b.Members.Where(m => !Equals(m, client)).Select(m => m.PlayerName).ToArray();
            LunaLog.Normal($"[Coop] {client.PlayerName} entered the {b.Name} ({b.Doc.Parts.Count} parts; also there: {string.Join(", ", others)})");
            foreach (var m in b.Members)
                if (!Equals(m, client))
                    Notice(m, b, $"{client.PlayerName} entered the {b.Name}");
        }

        private static void Leave(ClientStructure client, Building b, string why)
        {
            var wasMember = b.Members.Remove(client);
            // Holds go by player name: a late disconnect of an old connection must not drop what the new one holds.
            var stillHere = b.Members.Any(m => m.PlayerName == client.PlayerName);
            if (!stillHere && b.Doc.ReleaseAll(client.PlayerName))
            {
                b.Doc.Rev++;
                SendUpdate(b, client.PlayerName, 0, new List<EditorOp>());
                ScheduleSave(b);
            }
            if (!wasMember || stillHere) return;
            LunaLog.Normal($"[Coop] {client.PlayerName} left the {b.Name} {why}");
            var text = string.IsNullOrEmpty(why) ? $"{client.PlayerName} left the {b.Name}" : $"{client.PlayerName} {why}";
            foreach (var m in b.Members)
                Notice(m, b, text);
        }

        private static void Commit(ClientStructure client, Building b, VesselCoopEditorMsgData data)
        {
            var commit = new EditorCommit
            {
                CommitId = data.CommitId,
                SetMain = data.SetMain,
                OldMain = data.OldMain,
                NewMain = data.MainRoot,
                ShipName = data.HasShipName ? data.ShipName : null,
                Crew = data.HasCrew ? data.Crew : null,
                Names = data.HasNames ? data.Names : null
            };
            for (var i = 0; i < data.OpCount; i++) commit.Ops.Add(data.Ops[i]);
            for (var i = 0; i < data.HoldCount; i++) commit.Hold.Add(data.HoldIds[i]);
            for (var i = 0; i < data.ReleaseCount; i++) commit.Release.Add(data.ReleaseIds[i]);

            var result = b.Doc.Apply(commit, client.PlayerName);
            if (!result.Accepted)
            {
                LunaLog.Debug($"[Coop] {b.Name}: refused commit {commit.CommitId} of {client.PlayerName}: {result.Reason}");
                var reject = NewMsg(CoopEditorMsgKind.Reject, b);
                reject.CommitId = commit.CommitId;
                reject.Text = result.Reason;
                var touched = result.Touched.Concat(commit.Hold).Distinct().ToArray();
                reject.OpCount = touched.Length;
                reject.Ops = touched.Select(id => b.Doc.Parts.TryGetValue(id, out var rec)
                    ? new EditorOp(EditorOpKind.Create, id, rec.WriteBody())
                    : new EditorOp(EditorOpKind.Remove, id, string.Empty)).ToArray();
                MessageQueuer.SendToClient<VesselSrvMsg>(client, reject);
                return;
            }

            SendUpdate(b, client.PlayerName, commit.CommitId, result.Applied);
            ScheduleSave(b);
        }

        private static void SendUpdate(Building b, string author, int commitId, List<EditorOp> ops)
        {
            var msg = NewMsg(CoopEditorMsgKind.Update, b);
            msg.Player = author;
            msg.CommitId = commitId;
            msg.OpCount = ops.Count;
            msg.Ops = ops.ToArray();
            foreach (var m in b.Members)
                MessageQueuer.SendToClient<VesselSrvMsg>(m, msg);
        }

        private static void RelayPose(ClientStructure client, Building b, VesselCoopEditorMsgData data)
        {
            if (b.Doc.HolderOf(data.PoseId) != client.PlayerName) return;
            data.Player = client.PlayerName;
            foreach (var m in b.Members)
                if (!Equals(m, client))
                    MessageQueuer.SendToClient<VesselSrvMsg>(m, data);
        }

        private static void Notice(ClientStructure client, Building b, string text)
        {
            var msg = NewMsg(CoopEditorMsgKind.Notice, b);
            msg.Text = text;
            MessageQueuer.SendToClient<VesselSrvMsg>(client, msg);
        }

        /// <summary>A server message carrying the building's current holds, craft root, name and revision.</summary>
        private static VesselCoopEditorMsgData NewMsg(CoopEditorMsgKind kind, Building b)
        {
            var msg = ServerContext.ServerMessageFactory.CreateNewMessageData<VesselCoopEditorMsgData>();
            msg.Kind = (int)kind;
            msg.VesselId = Guid.Empty;
            msg.GameTime = 0;
            msg.Facility = Array.IndexOf(Names, b.Name);
            msg.Player = string.Empty;
            msg.Text = string.Empty;
            msg.CommitId = 0;
            msg.Rev = b.Doc.Rev;
            msg.MainRoot = b.Doc.MainRoot;
            msg.OldMain = 0;
            msg.SetMain = false;
            msg.HasShipName = true;
            msg.ShipName = b.Doc.ShipName ?? string.Empty;
            msg.HasCrew = true;
            msg.Crew = b.Doc.Crew ?? string.Empty;
            msg.HasNames = true;
            msg.Names = b.Doc.Names ?? string.Empty;
            msg.OpCount = 0;
            msg.Ops = new EditorOp[0];
            msg.HoldCount = b.Doc.Holds.Count;
            msg.HoldIds = b.Doc.Holds.Keys.ToArray();
            msg.HoldPlayers = b.Doc.Holds.Values.ToArray();
            msg.ReleaseCount = 0;
            return msg;
        }

        private static void ScheduleSave(Building b)
        {
            if (b.SaveScheduled) return;
            b.SaveScheduled = true;
            Task.Delay(SaveDelayMs).ContinueWith(_ =>
            {
                string text;
                lock (Lock)
                {
                    b.SaveScheduled = false;
                    text = b.Doc.Save();
                }
                try
                {
                    Directory.CreateDirectory(EditorPath);
                    var file = Path.Combine(EditorPath, b.Name + ".txt");
                    File.WriteAllText(file + ".tmp", text);
                    File.Copy(file + ".tmp", file, true);
                    File.Delete(file + ".tmp");
                }
                catch (Exception e)
                {
                    LunaLog.Error($"[Coop] Could not save the shared {b.Name} build: {e.Message}");
                }
            });
        }
    }
}
