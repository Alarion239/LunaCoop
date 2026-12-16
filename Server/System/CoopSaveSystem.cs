using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Server;
using LmpCommon.Time;
using Server.Client;
using Server.Context;
using Server.Log;
using Server.Server;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Server.System
{
    /// <summary>
    /// LunaCoop shared saves. Players share one timeline, so a save is a snapshot of the whole universe (vessels,
    /// scenarios, kerbals and the shared clock). Anyone can save. Going back (load, quickload, revert to launch) replaces
    /// the universe for everyone, so every connected player must agree first. Then each game reconnects and takes the
    /// seat it had when the snapshot was taken.
    /// </summary>
    public static class CoopSaveSystem
    {
        public static string SavesPath => Path.Combine(ServerContext.UniverseDirectory, "CoopSaves");

        private const int KeepQuick = 5;
        private const int KeepLaunch = 10;
        private const int VoteTimeoutMs = 60000;

        private static readonly object Lock = new object();
        private static Vote _vote;
        private static volatile bool _restoring;

        private class Seat
        {
            public string Player;
            public Guid VesselId;
            public bool Pilot;
        }

        private class Save
        {
            public string Id;
            public string Name;
            public CoopSaveKind Kind;
            public double Ut;
            public string Player;
            public long CreatedUnixSec;
            public Guid VesselId;
            public List<Seat> Seats = new List<Seat>();
            public string Dir => Path.Combine(SavesPath, Id);
        }

        private class Vote
        {
            public Save Save;
            public string Requester;
            public HashSet<string> Waiting;
            public int Serial;
            /// <summary>Where each player is right now (sent with the request and the votes).</summary>
            public Dictionary<string, Seat> Now = new Dictionary<string, Seat>();
            /// <summary>"VAB" or "SPH" when this is a revert to the editor: the ship is taken out of the world.</summary>
            public string Editor;
        }

        private static int _voteSerial;

        /// <summary>True while the universe is being replaced: world updates from players are ignored.</summary>
        public static bool Restoring => _restoring;

        public static void HandleMessage(ClientStructure client, VesselCoopSaveMsgData data)
        {
            if (!SharedWarpSystem.Enabled) return;
            try
            {
                switch ((CoopSaveMsgKind)data.Kind)
                {
                    case CoopSaveMsgKind.Save:
                        HandleSave(client, data);
                        break;
                    case CoopSaveMsgKind.Load:
                        HandleLoad(client, data);
                        break;
                    case CoopSaveMsgKind.Vote:
                        HandleVote(client, data);
                        break;
                    case CoopSaveMsgKind.Seat:
                        HandleSeat(client, data);
                        break;
                    case CoopSaveMsgKind.List:
                        SendList(client);
                        break;
                }
            }
            catch (Exception e)
            {
                LunaLog.Error($"[Coop] Shared save error: {e}");
                Notice(client, "Shared save failed on the server, see its log.");
            }
        }

        /// <summary>A player finished joining: tell them which saves exist.</summary>
        public static void PlayerJoined(ClientStructure client)
        {
            if (!SharedWarpSystem.Enabled) return;
            SendList(client);
        }

        /// <summary>A player left: a vote they were part of can't finish.</summary>
        public static void PlayerLeft(ClientStructure client)
        {
            lock (Lock)
            {
                if (_vote == null || _restoring) return;
                if (_vote.Requester == client.PlayerName || _vote.Waiting.Contains(client.PlayerName))
                {
                    _vote = null;
                    NoticeAll($"Going back was cancelled: {client.PlayerName} left.");
                }
            }
        }

        #region Saving

        private static void HandleSave(ClientStructure client, VesselCoopSaveMsgData data)
        {
            var kind = (CoopSaveKind)data.SaveKind;
            var save = new Save
            {
                Id = NewId(kind),
                Kind = kind,
                Name = string.IsNullOrWhiteSpace(data.Name) ? DefaultName(kind) : data.Name.Trim(),
                Player = client.PlayerName,
                VesselId = data.VesselId,
                CreatedUnixSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            save.Seats.Add(new Seat { Player = client.PlayerName, VesselId = data.VesselId, Pilot = data.SeatPilot });

            if (kind == CoopSaveKind.Launch)
            {
                // The launching game sends the vessel a moment after it rolls out; snapshot once the server has it.
                _ = Task.Run(async () =>
                {
                    for (var i = 0; i < 60 && !VesselStoreSystem.VesselExists(save.VesselId); i++)
                        await Task.Delay(250);
                    await Task.Delay(500);
                    TakeSnapshot(save);
                });
            }
            else
            {
                TakeSnapshot(save);
            }
        }

        private static void TakeSnapshot(Save save)
        {
            if (_restoring) return;
            lock (Lock)
            {
                save.Ut = SharedWarpSystem.CurrentGameTime;
                BackupSystem.RunBackup();
                lock (BackupSystem.FilesLock)
                {
                    Directory.CreateDirectory(save.Dir);
                    CopyDir(VesselStoreSystem.VesselsPath, Path.Combine(save.Dir, "Vessels"));
                    CopyDir(ScenarioSystem.ScenariosPath, Path.Combine(save.Dir, "Scenarios"));
                    CopyDir(KerbalSystem.KerbalsPath, Path.Combine(save.Dir, "Kerbals"));
                }
                WriteMeta(save);
                Prune(save.Kind);
            }
            LunaLog.Normal($"[Coop] {save.Player} saved \"{save.Name}\" ({save.Kind}) at game time {save.Ut:F1}");

            // Everyone else tells us where they are, so loading this puts them back there.
            var saved = NewMsg(CoopSaveMsgKind.Saved);
            saved.SaveId = save.Id;
            saved.SaveKind = (int)save.Kind;
            saved.Name = save.Name;
            saved.Player = save.Player;
            saved.VesselId = save.VesselId;
            saved.GameTime = save.Ut;
            MessageQueuer.SendToAllClients<VesselSrvMsg>(saved);
            SendListToAll();
        }

        private static void HandleSeat(ClientStructure client, VesselCoopSaveMsgData data)
        {
            lock (Lock)
            {
                var save = LoadMeta(data.SaveId);
                if (save == null) return;
                save.Seats.RemoveAll(s => s.Player == client.PlayerName);
                save.Seats.Add(new Seat { Player = client.PlayerName, VesselId = data.VesselId, Pilot = data.SeatPilot });
                WriteMeta(save);
            }
        }

        private static void Prune(CoopSaveKind kind)
        {
            var keep = kind == CoopSaveKind.Quick ? KeepQuick : kind == CoopSaveKind.Launch ? KeepLaunch : int.MaxValue;
            foreach (var old in AllSaves().Where(s => s.Kind == kind).OrderByDescending(s => s.CreatedUnixSec).ThenByDescending(s => s.Id).Skip(keep))
            {
                try { Directory.Delete(old.Dir, true); }
                catch (Exception e) { LunaLog.Error($"[Coop] Could not delete old save {old.Id}: {e.Message}"); }
            }
        }

        #endregion

        #region Going back

        private static void HandleLoad(ClientStructure client, VesselCoopSaveMsgData data)
        {
            lock (Lock)
            {
                if (_restoring) return;
                if (_vote != null)
                {
                    Notice(client, $"{_vote.Requester} is already asking to go back; wait for that vote to finish.");
                    return;
                }

                var save = Resolve(data);
                if (save == null)
                {
                    Notice(client, (CoopSaveKind)data.SaveKind == CoopSaveKind.Launch
                        ? "There is no shared launch save for this vessel, so it can't be reverted."
                        : (CoopSaveKind)data.SaveKind == CoopSaveKind.Quick ? "There is no shared quicksave yet." : "That save no longer exists.");
                    return;
                }

                var others = ClientRetriever.GetAuthenticatedClients().Where(c => c.PlayerName != client.PlayerName).Select(c => c.PlayerName).ToList();
                var editor = save.Kind == CoopSaveKind.Launch && (data.Name == "VAB" || data.Name == "SPH") ? data.Name : null;
                var vote = new Vote { Save = save, Requester = client.PlayerName, Waiting = new HashSet<string>(others), Serial = ++_voteSerial, Editor = editor };
                var requesterSeat = ParseSeat(client.PlayerName, data.Text);
                if (requesterSeat != null) vote.Now[client.PlayerName] = requesterSeat;
                if (others.Count == 0)
                {
                    Execute(save, client.PlayerName, vote.Now, editor);
                    return;
                }

                _vote = vote;
                var prompt = NewMsg(CoopSaveMsgKind.VotePrompt);
                prompt.SaveId = save.Id;
                prompt.SaveKind = (int)save.Kind;
                prompt.Name = save.Name;
                prompt.Player = client.PlayerName;
                prompt.GameTime = save.Ut;
                prompt.VesselId = save.VesselId;
                prompt.Text = editor ?? string.Empty;
                foreach (var other in ClientRetriever.GetAuthenticatedClients().Where(c => others.Contains(c.PlayerName)))
                    MessageQueuer.SendToClient<VesselSrvMsg>(other, prompt);
                Notice(client, $"Waiting for {string.Join(", ", others)} to agree...");
                LunaLog.Normal($"[Coop] {client.PlayerName} asks to load \"{save.Name}\"; waiting for {string.Join(", ", others)}");

                _ = Task.Run(async () =>
                {
                    await Task.Delay(VoteTimeoutMs);
                    lock (Lock)
                    {
                        if (_vote == null || _vote.Serial != vote.Serial) return;
                        _vote = null;
                    }
                    NoticeAll($"Going back to \"{save.Name}\" was cancelled: no answer from {string.Join(", ", vote.Waiting)}.", save.Id);
                });
            }
        }

        private static void HandleVote(ClientStructure client, VesselCoopSaveMsgData data)
        {
            lock (Lock)
            {
                var vote = _vote;
                if (vote == null || vote.Save.Id != data.SaveId || !vote.Waiting.Contains(client.PlayerName)) return;
                if (!data.Agree)
                {
                    _vote = null;
                    NoticeAll($"{client.PlayerName} declined going back to \"{vote.Save.Name}\".", vote.Save.Id);
                    return;
                }
                vote.Waiting.Remove(client.PlayerName);
                vote.Now[client.PlayerName] = new Seat { Player = client.PlayerName, VesselId = data.VesselId, Pilot = data.SeatPilot };
                if (vote.Waiting.Count > 0) return;
                _vote = null;
                Execute(vote.Save, vote.Requester, vote.Now, vote.Editor);
            }
        }

        private static Save Resolve(VesselCoopSaveMsgData data)
        {
            if (!string.IsNullOrEmpty(data.SaveId)) return LoadMeta(data.SaveId);
            var all = AllSaves().OrderByDescending(s => s.CreatedUnixSec).ThenByDescending(s => s.Id);
            switch ((CoopSaveKind)data.SaveKind)
            {
                case CoopSaveKind.Quick:
                    return all.FirstOrDefault(s => s.Kind == CoopSaveKind.Quick);
                case CoopSaveKind.Launch:
                    return all.FirstOrDefault(s => s.Kind == CoopSaveKind.Launch && s.VesselId == data.VesselId);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Everyone agreed: tell each game where to go after reconnecting, let them disconnect, replace the universe and
        /// the clock, and let them back in.
        /// </summary>
        private static void Execute(Save save, string requester, Dictionary<string, Seat> now, string editor)
        {
            _restoring = true;
            var clients = ClientRetriever.GetAuthenticatedClients();
            // Revert to the editor: the ship goes back to whoever built it (they have the craft), or to the requester.
            var builder = editor == null ? null : clients.Any(c => c.PlayerName == save.Player) ? save.Player : requester;
            LunaLog.Normal($"[Coop] Loading shared save \"{save.Name}\" ({save.Id}), requested by {requester}" +
                           (editor != null ? $"; {save.Name} goes back to the {editor} with {builder}" : string.Empty));
            foreach (var client in clients)
            {
                if (editor != null)
                {
                    var toKsc = NewMsg(CoopSaveMsgKind.Reload);
                    toKsc.SaveId = save.Id;
                    toKsc.SaveKind = (int)save.Kind;
                    toKsc.Name = save.Name;
                    toKsc.Player = requester;
                    toKsc.GameTime = save.Ut;
                    // The builder's game opens the editor with the craft; the vessel id says which craft.
                    toKsc.VesselId = client.PlayerName == builder ? save.VesselId : Guid.Empty;
                    toKsc.Text = client.PlayerName == builder ? editor : string.Empty;
                    MessageQueuer.SendToClient<VesselSrvMsg>(client, toKsc);
                    continue;
                }

                var seat = save.Seats.FirstOrDefault(s => s.Player == client.PlayerName && s.VesselId != Guid.Empty);
                // Not aboard anything when the save was taken (e.g. boarded after the launch): if the ship this player
                // is on now exists in the save, come back aboard it as copilot.
                if (seat == null && now.TryGetValue(client.PlayerName, out var current) && current.VesselId != Guid.Empty &&
                    File.Exists(Path.Combine(save.Dir, "Vessels", $"{current.VesselId}.txt")))
                    seat = new Seat { Player = client.PlayerName, VesselId = current.VesselId, Pilot = false };
                var reload = NewMsg(CoopSaveMsgKind.Reload);
                reload.SaveId = save.Id;
                reload.SaveKind = (int)save.Kind;
                reload.Name = save.Name;
                reload.Player = requester;
                reload.GameTime = save.Ut;
                reload.VesselId = seat?.VesselId ?? Guid.Empty;
                reload.SeatPilot = seat?.Pilot ?? false;
                MessageQueuer.SendToClient<VesselSrvMsg>(client, reload);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // Games disconnect by themselves on Reload; whoever is still here after a few seconds is let go.
                    for (var i = 0; i < 40 && ClientRetriever.GetAuthenticatedClients().Length > 0; i++)
                        await Task.Delay(100);
                    if (ClientRetriever.GetAuthenticatedClients().Length > 0)
                        MessageQueuer.SendConnectionEndToAll($"Loading the shared save \"{save.Name}\"");
                    // Let world updates already on their way land before the universe is replaced.
                    await Task.Delay(1000);
                    Restore(save, editor != null ? save.VesselId : Guid.Empty);
                }
                catch (Exception e)
                {
                    LunaLog.Error($"[Coop] Loading shared save {save.Id} failed: {e}");
                }
                finally
                {
                    _restoring = false;
                }
            });
        }

        private static void Restore(Save save, Guid removeVessel)
        {
            lock (BackupSystem.FilesLock)
            {
                VesselStoreSystem.CurrentVessels.Clear();
                VesselContext.RemovedVessels.Clear();
                ReplaceDir(Path.Combine(save.Dir, "Vessels"), VesselStoreSystem.VesselsPath);
                var crew = removeVessel != Guid.Empty ? TakeOutVessel(removeVessel) : new List<string>();
                VesselStoreSystem.LoadExistingVessels();

                ScenarioStoreSystem.CurrentScenarios.Clear();
                ReplaceDir(Path.Combine(save.Dir, "Scenarios"), ScenarioSystem.ScenariosPath);
                ScenarioStoreSystem.LoadExistingScenarios(false);

                ReplaceDir(Path.Combine(save.Dir, "Kerbals"), KerbalSystem.KerbalsPath);
                foreach (var name in crew) MakeAvailable(name);
            }
            SharedWarpSystem.ResetTo(save.Ut);
            LunaLog.Normal($"[Coop] Universe restored to \"{save.Name}\" ({VesselStoreSystem.CurrentVessels.Count} vessels, game time {save.Ut:F1})");
        }

        /// <summary>Revert to the editor: the ship never rolled out. Returns its crew.</summary>
        private static List<string> TakeOutVessel(Guid vesselId)
        {
            var file = Path.Combine(VesselStoreSystem.VesselsPath, $"{vesselId}.txt");
            if (!File.Exists(file)) return new List<string>();
            var crew = CrewOf(File.ReadAllLines(file));
            File.Delete(file);
            return crew;
        }

        internal static List<string> CrewOf(IEnumerable<string> vesselLines) =>
            vesselLines.Select(l => l.Trim()).Where(l => l.StartsWith("crew = ")).Select(l => l.Substring("crew = ".Length).Trim())
                .Where(n => n.Length > 0).Distinct().ToList();

        private static void MakeAvailable(string kerbal)
        {
            var file = Path.Combine(KerbalSystem.KerbalsPath, $"{kerbal}.txt");
            if (!File.Exists(file)) return;
            File.WriteAllLines(file, Unassign(File.ReadAllLines(file)));
        }

        /// <summary>The kerbal file with its top-level roster state set back to Available.</summary>
        internal static string[] Unassign(string[] kerbalLines)
        {
            var lines = (string[])kerbalLines.Clone();
            for (var i = 0; i < lines.Length; i++)
            {
                // Only the kerbal's own state line (not indented into a sub-node).
                if (lines[i].StartsWith("state = ") && lines[i].Trim() == "state = Assigned")
                {
                    lines[i] = "state = Available";
                    break;
                }
            }
            return lines;
        }

        private static Seat ParseSeat(string player, string text)
        {
            var parts = (text ?? string.Empty).Split('|');
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var vessel)) return null;
            return new Seat { Player = player, VesselId = vessel, Pilot = parts[1] == "True" };
        }

        #endregion

        #region Messages

        private static VesselCoopSaveMsgData NewMsg(CoopSaveMsgKind kind)
        {
            var msg = ServerContext.ServerMessageFactory.CreateNewMessageData<VesselCoopSaveMsgData>();
            msg.Kind = (int)kind;
            msg.VesselId = Guid.Empty;
            msg.GameTime = 0;
            msg.SaveId = string.Empty;
            msg.Name = string.Empty;
            msg.Player = string.Empty;
            msg.Text = string.Empty;
            msg.Count = 0;
            return msg;
        }

        private static void Notice(ClientStructure client, string text)
        {
            var msg = NewMsg(CoopSaveMsgKind.Notice);
            msg.Text = text;
            MessageQueuer.SendToClient<VesselSrvMsg>(client, msg);
        }

        /// <summary>A notice for everyone; <paramref name="closesVote"/> names a vote that is over, so its prompt closes.</summary>
        private static void NoticeAll(string text, string closesVote = null)
        {
            var msg = NewMsg(CoopSaveMsgKind.Notice);
            msg.Text = text;
            msg.SaveId = closesVote ?? string.Empty;
            MessageQueuer.SendToAllClients<VesselSrvMsg>(msg);
        }

        private static VesselCoopSaveMsgData BuildList()
        {
            var saves = AllSaves().OrderByDescending(s => s.CreatedUnixSec).ThenByDescending(s => s.Id).ToArray();
            var msg = NewMsg(CoopSaveMsgKind.List);
            msg.Count = saves.Length;
            msg.Entries = saves.Select(s => new CoopSaveEntry
            {
                Id = s.Id,
                Name = s.Name,
                Kind = (int)s.Kind,
                Ut = s.Ut,
                Player = s.Player,
                CreatedUnixSec = s.CreatedUnixSec,
                VesselId = s.VesselId
            }).ToArray();
            return msg;
        }

        private static void SendList(ClientStructure client) => MessageQueuer.SendToClient<VesselSrvMsg>(client, BuildList());

        private static void SendListToAll() => MessageQueuer.SendToAllClients<VesselSrvMsg>(BuildList());

        #endregion

        #region Files

        private static string NewId(CoopSaveKind kind) =>
            $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{kind.ToString().ToLowerInvariant()}";

        private static string DefaultName(CoopSaveKind kind) =>
            kind == CoopSaveKind.Quick ? "Quicksave" : kind == CoopSaveKind.Launch ? "Launch" : $"Save {DateTime.Now:MMM d HH:mm}";

        private static IEnumerable<Save> AllSaves()
        {
            if (!Directory.Exists(SavesPath)) yield break;
            foreach (var dir in Directory.GetDirectories(SavesPath))
            {
                var save = LoadMeta(Path.GetFileName(dir));
                if (save != null) yield return save;
            }
        }

        private static void WriteMeta(Save save)
        {
            var lines = new List<string>
            {
                "name=" + save.Name.Replace("\n", " "),
                "kind=" + save.Kind,
                "ut=" + save.Ut.ToString("R", CultureInfo.InvariantCulture),
                "player=" + save.Player,
                "created=" + save.CreatedUnixSec,
                "vessel=" + save.VesselId
            };
            lines.AddRange(save.Seats.Select(s => $"seat={s.Player}|{s.VesselId}|{s.Pilot}"));
            File.WriteAllLines(Path.Combine(save.Dir, "meta.txt"), lines);
        }

        private static Save LoadMeta(string id)
        {
            if (string.IsNullOrEmpty(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var file = Path.Combine(SavesPath, id, "meta.txt");
            if (!File.Exists(file)) return null;
            var save = new Save { Id = id };
            foreach (var line in File.ReadAllLines(file))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq);
                var value = line.Substring(eq + 1);
                switch (key)
                {
                    case "name": save.Name = value; break;
                    case "kind": Enum.TryParse(value, out save.Kind); break;
                    case "ut": double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out save.Ut); break;
                    case "player": save.Player = value; break;
                    case "created": long.TryParse(value, out save.CreatedUnixSec); break;
                    case "vessel": Guid.TryParse(value, out save.VesselId); break;
                    case "seat":
                        var parts = value.Split('|');
                        if (parts.Length == 3 && Guid.TryParse(parts[1], out var seatVessel))
                            save.Seats.Add(new Seat { Player = parts[0], VesselId = seatVessel, Pilot = parts[2] == "True" });
                        break;
                }
            }
            return save;
        }

        private static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            if (!Directory.Exists(from)) return;
            foreach (var file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        }

        private static void ReplaceDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(to))
                File.Delete(file);
            CopyDir(from, to);
        }

        #endregion
    }
}
