using KSP.UI.Screens;
using LmpClient.Base;
using LmpClient.Events;
using LmpClient.Network;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Warp;
using LmpCommon.Enums;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop shared saves. The players share one timeline, so saves live on the server as snapshots of the whole
    /// world. F5 saves for everyone. F9, the Saves list and Revert to Launch go back for everyone, once every other
    /// player agrees; then each game reconnects and returns to the ship it was on when the snapshot was taken.
    /// </summary>
    public class CoopSaveSystem : System<CoopSaveSystem>
    {
        public override string SystemName { get; } = nameof(CoopSaveSystem);

        // Needed in the main menu too (reconnecting after a load).
        protected override bool AlwaysEnabled => true;

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        /// <summary>Server's snapshots, newest first.</summary>
        public static readonly List<CoopSaveEntry> Saves = new List<CoopSaveEntry>();

        /// <summary>True when shared saves apply: connected to a co-op server.</summary>
        public static bool Active => MainSystem.NetworkState >= ClientState.Running && SharedWarpController.Active;

        public static IPEndPoint[] LastEndpoints;
        public static string LastPassword;

        private readonly ConcurrentQueue<SaveMsg> _incoming = new ConcurrentQueue<SaveMsg>();

        /// <summary>A received message, copied off the network thread (message data objects are recycled).</summary>
        private class SaveMsg
        {
            public int Kind, SaveKind, Count;
            public string SaveId, Name, Player, Text;
            public bool Agree, SeatPilot;
            public Guid VesselId;
            public double GameTime;
            public CoopSaveEntry[] Entries;

            public SaveMsg(VesselCoopSaveMsgData d)
            {
                Kind = d.Kind; SaveKind = d.SaveKind; Count = d.Count;
                SaveId = d.SaveId; Name = d.Name; Player = d.Player; Text = d.Text;
                Agree = d.Agree; SeatPilot = d.SeatPilot; VesselId = d.VesselId; GameTime = d.GameTime;
                Entries = new CoopSaveEntry[d.Count];
                Array.Copy(d.Entries, Entries, d.Count);
            }
        }
        private string _voteSaveId;

        private class PendingReload
        {
            public string SaveName;
            public Guid SeatVessel;
            public bool SeatPilot;
            public float ReconnectAt;
            public float SeatSince = -1f;
            public float SpaceCenterSince = -1f;
            public float Started;
            /// <summary>"VAB" or "SPH": this game opens the editor with the craft of <see cref="EditorVessel"/>.</summary>
            public string Editor;
            public Guid EditorVessel;
        }

        /// <summary>Crafts this game rolled out, by vessel id, for reverting to the editor.</summary>
        private static readonly Dictionary<Guid, ConfigNode> Crafts = new Dictionary<Guid, ConfigNode>();
        /// <summary>The shared-build assembly each launch came from (0: not from a shared build), for a revert to the editor.</summary>
        private static readonly Dictionary<Guid, uint> CraftAssemblies = new Dictionary<Guid, uint>();

        private static PendingReload _reload;

        private static Texture2D _overlayTexture;
        private static GUIStyle _overlayTitle, _overlayText;

        /// <summary>
        /// A loading screen over everything while a shared save loads, so the trip through the main menu and the
        /// Space Center reads as loading rather than being thrown out of the game. Called from MainSystem.OnGUI.
        /// </summary>
        public static void DrawOverlay()
        {
            var r = _reload;
            if (r == null) return;
            if (_overlayTexture == null)
            {
                _overlayTexture = new Texture2D(1, 1);
                _overlayTexture.SetPixel(0, 0, new Color(0.04f, 0.05f, 0.07f, 0.96f));
                _overlayTexture.Apply();
                _overlayTitle = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = new Color(0.92f, 0.93f, 0.95f) } };
                _overlayText = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleCenter, normal = { textColor = new Color(0.72f, 0.74f, 0.77f) } };
            }
            var screen = new Rect(0, 0, Screen.width, Screen.height);
            GUI.Window(6752 + MainSystem.WindowOffset, screen, id =>
            {
                GUI.DrawTexture(screen, _overlayTexture, ScaleMode.StretchToFill, true);
                var dots = new string('.', 1 + (int)(Time.realtimeSinceStartup * 2) % 3);
                GUI.Label(new Rect(0, Screen.height * 0.42f, Screen.width, 36), $"Going back to {r.SaveName}", _overlayTitle);
                GUI.Label(new Rect(0, Screen.height * 0.42f + 40, Screen.width, 24), OverlayStep(r) + dots, _overlayText);
                var elapsed = Time.realtimeSinceStartup - r.Started;
                GUI.Label(new Rect(0, Screen.height * 0.42f + 66, Screen.width, 24), $"{elapsed:0} s", _overlayText);
                // Never trap the player behind the loading screen: if it drags on, offer a way out.
                if (elapsed > 30f && GUI.Button(new Rect((Screen.width - 160) / 2f, Screen.height * 0.42f + 100, 160, 28), "Stop waiting"))
                    GiveUp("Stopped waiting for the shared save. Connect again from the server list.");
            }, string.Empty, GUIStyle.none);
            GUI.BringWindowToFront(6752 + MainSystem.WindowOffset);
        }

        private static string OverlayStep(PendingReload r)
        {
            if (HighLogic.LoadedScene != GameScenes.MAINMENU && MainSystem.NetworkState <= ClientState.Disconnected) return "Leaving the current game";
            if (MainSystem.NetworkState <= ClientState.Disconnected) return "Waiting for the server to restore the world";
            if (MainSystem.NetworkState < ClientState.Running) return MainSystem.Singleton.Status;
            if (r.Editor != null) return $"Opening the {r.Editor}";
            return r.SeatVessel != Guid.Empty ? (r.SeatPilot ? "Returning to your ship" : "Waiting for the pilot to board") : "Loading the Space Center";
        }

        /// <summary>Shown in the co-op window while a load is in progress.</summary>
        public static string ReloadStatus => _reload == null ? null : $"Loading \"{_reload.SaveName}\"...";

        public CoopSaveSystem()
        {
            SetupRoutine(new RoutineDefinition(0, RoutineExecution.Update, Tick));
            VesselAssemblyEvent.onAssembledVessel.Add(OnAssembledVessel);
        }

        #region Requests

        public void Quicksave() => RequestSave(CoopSaveKind.Quick, string.Empty);

        public void NamedSave()
        {
            var v = FlightGlobals.ActiveVessel;
            var name = HighLogic.LoadedSceneIsFlight && v != null ? $"{v.vesselName}, {KSPUtil.PrintDate(Planetarium.GetUniversalTime(), true)}" : KSPUtil.PrintDate(Planetarium.GetUniversalTime(), true);
            RequestSave(CoopSaveKind.Named, name);
        }

        private void RequestSave(CoopSaveKind kind, string name)
        {
            if (!Active) return;
            if (HighLogic.LoadedSceneIsFlight)
            {
                var status = FlightGlobals.ClearToSave();
                if (status != ClearToSaveStatus.CLEAR)
                {
                    Post($"Can't save now: {Reason(status)}");
                    return;
                }
            }
            var seat = MySeat();
            Send(CoopSaveMsgKind.Save, d =>
            {
                d.SaveKind = (int)kind;
                d.Name = name ?? string.Empty;
                d.VesselId = seat.Key;
                d.SeatPilot = seat.Value;
            });
        }

        public void Quickload()
        {
            if (!Active) return;
            var seat = MySeat();
            Send(CoopSaveMsgKind.Load, d =>
            {
                d.SaveKind = (int)CoopSaveKind.Quick;
                d.Text = SeatText(seat);
            });
        }

        public void Load(string saveId)
        {
            if (!Active) return;
            var seat = MySeat();
            Send(CoopSaveMsgKind.Load, d =>
            {
                d.SaveId = saveId;
                d.Text = SeatText(seat);
            });
        }

        /// <summary>Revert to the launch of the given vessel (the snapshot taken when it rolled out).</summary>
        public void RevertToLaunch(Guid vesselId)
        {
            if (!Active) return;
            var seat = MySeat();
            Send(CoopSaveMsgKind.Load, d =>
            {
                d.SaveKind = (int)CoopSaveKind.Launch;
                d.VesselId = vesselId;
                d.Text = SeatText(seat);
            });
        }

        /// <summary>Revert to the VAB/SPH: the world goes back to the launch without the ship, and its builder gets the editor.</summary>
        public void RevertToEditor(Guid vesselId, EditorFacility facility)
        {
            if (!Active) return;
            var seat = MySeat();
            Send(CoopSaveMsgKind.Load, d =>
            {
                d.SaveKind = (int)CoopSaveKind.Launch;
                d.VesselId = vesselId;
                d.Name = facility == EditorFacility.SPH ? "SPH" : "VAB";
                d.Text = SeatText(seat);
            });
        }

        public void Vote(string saveId, bool agree)
        {
            var seat = MySeat();
            Send(CoopSaveMsgKind.Vote, d =>
            {
                d.SaveId = saveId;
                d.Agree = agree;
                d.VesselId = seat.Key;
                d.SeatPilot = seat.Value;
            });
            CloseVoteDialog();
        }

        /// <summary>The launch snapshot for a vessel, if the server has one.</summary>
        /// <summary>The ship a revert from the pause menu applies to: the one this game launched, else the one it is on.</summary>
        public static Guid RevertTarget()
        {
            var launched = Revert.RevertSystem.Singleton.StartingVesselId;
            if (launched != Guid.Empty && LaunchSaveFor(launched).HasValue) return launched;
            var active = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            return active != null ? active.id : launched;
        }

        public static CoopSaveEntry? LaunchSaveFor(Guid vesselId)
        {
            foreach (var s in Saves)
                if (s.Kind == (int)CoopSaveKind.Launch && s.VesselId == vesselId) return s;
            return null;
        }

        public static string PendingVoteSaveId => Singleton._voteSaveId;

        #endregion

        #region Network

        public void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (msg.Data is VesselCoopSaveMsgData d)
                {
                    // Copy: message data objects are recycled.
                    _incoming.Enqueue(new SaveMsg(d));
                }
            }
            finally
            {
                msg.Recycle();
            }
        }

        private void Send(CoopSaveMsgKind kind, Action<VesselCoopSaveMsgData> fill)
        {
            var d = MessageFactory.CreateNewMessageData<VesselCoopSaveMsgData>();
            d.Kind = (int)kind;
            d.VesselId = Guid.Empty;
            d.GameTime = Planetarium.fetch != null ? Planetarium.GetUniversalTime() : 0;
            d.SaveId = string.Empty;
            d.Name = string.Empty;
            d.Player = Me;
            d.Text = string.Empty;
            d.Agree = false;
            d.SeatPilot = false;
            d.Count = 0;
            fill(d);
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(d));
        }

        #endregion

        #region Unity thread

        private void Tick()
        {
            CoopLinkWatch.Tick();
            while (_incoming.TryDequeue(out var d))
                Handle(d);
            if (_reload != null) DriveReload();
        }

        private void Handle(SaveMsg d)
        {
            switch ((CoopSaveMsgKind)d.Kind)
            {
                case CoopSaveMsgKind.List:
                    Saves.Clear();
                    for (var i = 0; i < d.Count; i++) Saves.Add(d.Entries[i]);
                    break;
                case CoopSaveMsgKind.Notice:
                    if (!string.IsNullOrEmpty(d.SaveId) && d.SaveId == _voteSaveId) CloseVoteDialog();
                    Post(d.Text);
                    break;
                case CoopSaveMsgKind.Saved:
                    switch ((CoopSaveKind)d.SaveKind)
                    {
                        case CoopSaveKind.Quick:
                            Post(d.Player == Me ? "Quicksaved for everyone" : $"{d.Player} quicksaved");
                            break;
                        case CoopSaveKind.Named:
                            Post(d.Player == Me ? $"Saved for everyone: {d.Name}" : $"{d.Player} saved: {d.Name}");
                            break;
                    }
                    if (d.Player != Me)
                    {
                        var seat = MySeat();
                        Send(CoopSaveMsgKind.Seat, m =>
                        {
                            m.SaveId = d.SaveId;
                            m.VesselId = seat.Key;
                            m.SeatPilot = seat.Value;
                        });
                    }
                    break;
                case CoopSaveMsgKind.VotePrompt:
                    ShowVote(d);
                    break;
                case CoopSaveMsgKind.Reload:
                    BeginReload(d);
                    break;
            }
        }

        /// <summary>A vote this game is asked to answer; the co-op window shows it on top of everything.</summary>
        public class VotePrompt
        {
            public string SaveId, Title, Text;
        }

        public static VotePrompt Prompt { get; private set; }

        private void ShowVote(SaveMsg d)
        {
            var what = string.IsNullOrEmpty(d.Text) ? Describe((CoopSaveKind)d.SaveKind, d.Name, d.VesselId) : $"the {d.Text} with {d.Name}, before it rolled out";
            var lost = Planetarium.fetch != null ? KSPUtil.PrintTimeCompact(Math.Max(0, Planetarium.GetUniversalTime() - d.GameTime), false) : "?";
            _voteSaveId = d.SaveId;
            Prompt = new VotePrompt
            {
                SaveId = d.SaveId,
                Title = $"{d.Player} wants to go back to {what}",
                Text = $"The last {lost} of game time are undone for everyone: ships, science, funds and the clock all go back. " +
                       (string.IsNullOrEmpty(d.Text)
                           ? "Both games reload and you return to the ship you were on."
                           : $"{d.Name} is taken off the pad and back into the {d.Text}; both games reload at the Space Center.")
            };
            // KSP's pop-ups draw under the co-op and LMP windows, so the prompt is drawn by the co-op window instead.
            Windows.Coop.CoopWindow.Singleton.Display = true;
        }

        private void CloseVoteDialog()
        {
            _voteSaveId = null;
            Prompt = null;
        }

        private static string Describe(CoopSaveKind kind, string name, Guid vesselId)
        {
            switch (kind)
            {
                case CoopSaveKind.Quick: return "the last quicksave";
                case CoopSaveKind.Launch: return $"the launch of {(string.IsNullOrEmpty(name) ? "the ship" : name)}";
                default: return $"the save \"{name}\"";
            }
        }

        private void BeginReload(SaveMsg d)
        {
            CloseVoteDialog();
            _reload = new PendingReload
            {
                SaveName = string.IsNullOrEmpty(d.Name) ? "the save" : d.Name,
                SeatVessel = d.VesselId,
                SeatPilot = d.SeatPilot,
                // The server restores about a second after both games have left; if it isn't done yet it turns
                // the handshake away and we retry.
                ReconnectAt = Time.realtimeSinceStartup + 2.5f,
                Started = Time.realtimeSinceStartup
            };
            if (!string.IsNullOrEmpty(d.Text))
            {
                _reload.Editor = d.Text;
                _reload.EditorVessel = d.VesselId;
                _reload.SeatVessel = Guid.Empty;
            }
            LunaLog.Log($"[Coop] Loading shared save \"{d.Name}\" requested by {d.Player}; seat {d.VesselId} pilot={d.SeatPilot}");
            Post($"Going back to {Describe((CoopSaveKind)d.SaveKind, d.Name, d.VesselId)}...", 8f);
            NetworkConnection.Disconnect($"Loading the shared save \"{d.Name}\"");
            MainSystem.Singleton.ForceQuit = true;
        }

        private static void GiveUp(string why)
        {
            if (_reload == null) return;
            LunaLog.LogWarning($"[Coop] Gave up returning after loading \"{_reload.SaveName}\": {why}");
            _reload = null;
            Post(why, 10f);
        }

        /// <summary>After a load: reconnect from the main menu, then return to the ship this game was on.</summary>
        private void DriveReload()
        {
            var r = _reload;
            // A server that never comes back (or a lost connection) must not leave the game stuck loading.
            if (Time.realtimeSinceStartup - r.Started > 120f)
            {
                GiveUp("Couldn't get back to the server after loading the shared save. Connect again from the server list.");
                return;
            }
            if (HighLogic.LoadedScene == GameScenes.MAINMENU && MainSystem.NetworkState <= ClientState.Disconnected)
            {
                if (Time.realtimeSinceStartup < r.ReconnectAt || LastEndpoints == null) return;
                r.ReconnectAt = Time.realtimeSinceStartup + 3f; // retry if this attempt fails or is turned away
                LunaLog.Log("[Coop] Reconnecting after loading a shared save");
                NetworkConnection.ConnectToServer(LastEndpoints, LastPassword ?? string.Empty);
                return;
            }

            if (MainSystem.NetworkState < ClientState.Running || HighLogic.LoadedScene != GameScenes.SPACECENTER) return;

            // KSP loads the contract list a few frames into the Space Center (more in a big career), and on every
            // scene change it saves whatever list it has: leaving for the editor or a ship before that saved an
            // empty list, and the shared save's contracts were gone for good. Wait for them (not forever).
            if (r.SpaceCenterSince < 0) r.SpaceCenterSince = Time.realtimeSinceStartup;
            if (HighLogic.CurrentGame?.Mode == Game.Modes.CAREER && !Contracts.ContractSystem.loaded)
            {
                if (Time.realtimeSinceStartup - r.SpaceCenterSince < 30f) return;
                LunaLog.LogWarning("[Coop] Contracts still not loaded after 30 s; leaving the Space Center anyway");
            }

            if (r.Editor != null)
            {
                // Let the Space Center finish setting up its UI first: opening the editor before that leaves stale
                // stock apps (the Engineer's Report) behind that throw on every editor change.
                if (!ApplicationLauncher.Ready) return;
                _reload = null;
                if (Crafts.TryGetValue(r.EditorVessel, out var craft))
                {
                    ShipConstruction.ShipConfig = craft;
                    EditorDriver.StartupBehaviour = EditorDriver.StartupBehaviours.LOAD_FROM_CACHE;
                    // Joining the shared build must keep this craft, not swap it for the build's.
                    CoopEditorSystem.KeepCraftOnJoin = true;
                    CoopEditorSystem.CarriedFromAssembly = CraftAssemblies.TryGetValue(r.EditorVessel, out var assembly) ? assembly : 0;
                }
                else
                {
                    EditorDriver.StartupBehaviour = EditorDriver.StartupBehaviours.START_CLEAN;
                    Post($"Back before \"{r.SaveName}\" rolled out; this game doesn't have its craft, so the {r.Editor} opens empty.");
                }
                LunaLog.Log($"[Coop] Back to the {r.Editor} with {r.SaveName}");
                EditorDriver.StartEditor(r.Editor == "SPH" ? EditorFacility.SPH : EditorFacility.VAB);
                return;
            }

            if (r.SeatVessel == Guid.Empty)
            {
                _reload = null;
                Post($"Back at \"{r.SaveName}\"");
                return;
            }

            if (r.SeatSince < 0) r.SeatSince = Time.realtimeSinceStartup;
            var vessel = FlightGlobals.FindVessel(r.SeatVessel);
            if (vessel == null)
            {
                // Vessels arrive from the server a little after the Space Center opens.
                if (Time.realtimeSinceStartup - r.SeatSince < 30f) return;
                _reload = null;
                Post($"Back at \"{r.SaveName}\"; your ship is gone in that save.");
                return;
            }

            // The pilot takes the seat at once; a copilot gives the pilot a moment to get there first.
            if (!r.SeatPilot && LockSystem.LockQuery.GetControlLockOwner(r.SeatVessel) == null && Time.realtimeSinceStartup - r.SeatSince < 20f)
                return;

            _reload = null;
            var index = FlightGlobals.Vessels.IndexOf(vessel);
            LunaLog.Log($"[Coop] Returning to {vessel.vesselName} after loading \"{r.SaveName}\"");
            FlightDriver.StartAndFocusVessel(HighLogic.CurrentGame.Updated(), index);
        }

        #endregion

        #region Launch snapshots

        private void OnAssembledVessel(Vessel vessel, ShipConstruct construct)
        {
            if (!Active || vessel == null) return;
            if (construct != null) Crafts[vessel.id] = construct.SaveShip();
            CraftAssemblies[vessel.id] = CoopEditorSystem.LastLaunchedAssembly;
            CoopEditorSystem.LastLaunchedAssembly = 0;
            MainSystem.Singleton.StartCoroutine(SendLaunchSave(vessel.id, vessel.vesselName));
        }

        private IEnumerator SendLaunchSave(Guid vesselId, string name)
        {
            yield return new WaitForSecondsRealtime(1f);
            if (!Active) yield break;
            Send(CoopSaveMsgKind.Save, d =>
            {
                d.SaveKind = (int)CoopSaveKind.Launch;
                d.Name = name;
                d.VesselId = vesselId;
                d.SeatPilot = true;
            });
            LunaLog.Log($"[Coop] Asked for a launch save of {name}");
        }

        #endregion

        #region Helpers

        /// <summary>The vessel this game is on right now, and whether it flies it.</summary>
        private static KeyValuePair<Guid, bool> MySeat()
        {
            var v = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            if (v == null) return new KeyValuePair<Guid, bool>(Guid.Empty, false);
            return new KeyValuePair<Guid, bool>(v.id, LockSystem.LockQuery.ControlLockBelongsToPlayer(v.id, Me));
        }

        /// <summary>Where this game is now, sent along with a load request (the VesselId field names the save there).</summary>
        private static string SeatText(KeyValuePair<Guid, bool> seat) => $"{seat.Key}|{seat.Value}";

        private static string Reason(ClearToSaveStatus status)
        {
            switch (status)
            {
                case ClearToSaveStatus.NOT_IN_ATMOSPHERE: return "not while in the atmosphere.";
                case ClearToSaveStatus.NOT_UNDER_ACCELERATION: return "not while accelerating.";
                case ClearToSaveStatus.NOT_WHILE_MOVING_OVER_SURFACE: return "not while moving over the surface.";
                case ClearToSaveStatus.NOT_WHILE_ABOUT_TO_CRASH: return "not while about to crash.";
                case ClearToSaveStatus.NOT_WHILE_ON_A_LADDER: return "not while on a ladder.";
                case ClearToSaveStatus.NOT_WHILE_THROTTLED_UP: return "not while throttled up.";
                case ClearToSaveStatus.ORBIT_EVENT_IMMINENT: return "an orbit change is about to happen.";
                default: return status.ToString();
            }
        }

        private static void Post(string text, float seconds = 5f)
        {
            if (!string.IsNullOrEmpty(text))
                LunaScreenMsg.PostScreenMessage(text, seconds, ScreenMessageStyle.UPPER_CENTER);
        }

        #endregion
    }
}
