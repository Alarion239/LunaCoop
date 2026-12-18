using KSP.UI.Screens;
using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.Chat;
using LmpClient.Systems.Coop;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Status;
using LmpClient.Systems.VesselSwitcherSys;
using LmpClient.Systems.Warp;
using LmpClient.Windows.Chat;
using LmpClient.Windows.Options;
using LmpCommon.Enums;
using LmpCommon.Message.Data.Vessel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace LmpClient.Windows.Coop
{
    /// <summary>
    /// LunaCoop window, in co-op in place of Luna Multiplayer's own, showing only what matters in the scene you are in:
    /// in flight the shared time, who flies your ship with take/hand over the controls, the others elsewhere (Join hops
    /// onto their ship), saves and the link; in the VAB/SPH who builds with you and the assemblies; at the Space Center
    /// and the Tracking Station the time, the players, saves and the link. The pilot's throttle, SAS, staging and engines show
    /// on the copilot's own KSP gauges, so the window stays small.
    /// Shown automatically when the server runs in shared (co-op) mode; the "-" button folds it to the essentials.
    /// </summary>
    public class CoopWindow : Window<CoopWindow>
    {
        private const float WindowWidth = 300;
        private const float WindowHeight = 60;
        private const float RefreshInterval = 0.2f;

        private static readonly Color Green = new Color(0.36f, 0.78f, 0.38f);
        private static readonly Color Blue = new Color(0.30f, 0.55f, 0.90f);
        private static readonly Color Amber = new Color(0.95f, 0.70f, 0.25f);
        private static readonly Color Red = new Color(0.90f, 0.35f, 0.30f);
        private static readonly Color Grey = new Color(0.55f, 0.57f, 0.60f);
        private static readonly Color Dim = new Color(0.20f, 0.22f, 0.24f);
        private static readonly Color Line = new Color(0.33f, 0.34f, 0.36f);
        private static readonly Color Background = new Color(0.09f, 0.10f, 0.11f);

        private static bool _compact;
        private static bool _showNet;
        private static float _lastRefresh;

        #region State refreshed a few times a second (drawing only reads it)

        public enum Role { None, Pilot, Copilot, Unflown }

        private class CrewRow
        {
            public string Name;
            public string Where;
            public Color Dot;
            public Guid JoinVessel;
        }

        private static string _timeText = string.Empty;
        private static Color _timeColor = Green;
        private static string _limitText = string.Empty;
        private static bool _warping;

        private static bool _inFlight;
        private static Role _role;
        private static string _shipName = string.Empty;
        private static string _stageText = string.Empty;
        private static string _bannerText = string.Empty;
        private static string _pilotName = string.Empty;
        private static string _copilots = string.Empty;

        private static readonly List<CrewRow> Crew = new List<CrewRow>();

        private static string _netText = string.Empty;
        private static Color _netColor = Green;
        private static string _netDetails = string.Empty;

        /// <summary>The sections drawn last, e.g. "time,flight,crew,saves,net,footer" (read by the test harness).</summary>
        public static string DrawnSections { get; private set; } = string.Empty;
        private static readonly StringBuilder Drawing = new StringBuilder();

        private static void Mark(string section)
        {
            if (Event.current.type == EventType.Repaint) Drawing.Append(section).Append(',');
        }

        /// <summary>What the window shows about the active vessel (read by the test harness).</summary>
        public static Role CurrentRole => _role;
        public static string BannerText => _bannerText;

        #endregion

        private static readonly StringBuilder Sb = new StringBuilder();

        /// <summary>
        /// In co-op this window replaces Luna Multiplayer's own: the toolbar button and the close button show and hide
        /// it, and a vote to go back in time always shows.
        /// </summary>
        public override bool Display
        {
            get => base.Display && (MainSystem.ToolbarShowGui || CoopSaveSystem.Prompt != null) && SharedWarpController.Active &&
                   MainSystem.NetworkState >= ClientState.Running && HighLogic.LoadedScene >= GameScenes.SPACECENTER;
            set => base.Display = value;
        }

        /// <summary>Luna Multiplayer's own window (craft library, screenshots, admin), hidden in co-op unless asked for.</summary>
        public static bool ShowClassic;

        protected override void OnCloseButton()
        {
            RemoveWindowLock();
            MainSystem.ToolbarShowGui = false; // the toolbar button brings it back
        }

        private static bool _autoOpened;
        private static Guid _joinAfterEditor;
        private static float _joinAfterEditorSince;

        protected override void NetworkEventHandler(ClientState data)
        {
            // Open once per connection (see Update): the server's co-op settings can arrive after "Running".
            if (data < ClientState.Running) _autoOpened = false;
        }

        public override void Update()
        {
            base.Update();
            if (!_autoOpened && SharedWarpController.Active && MainSystem.NetworkState >= ClientState.Running)
            {
                _autoOpened = true;
                Display = true;
                MainSystem.ToolbarShowGui = true;
            }
            if (_joinAfterEditor != Guid.Empty && HighLogic.LoadedScene != GameScenes.EDITOR && HighLogic.LoadedScene != GameScenes.LOADING &&
                HighLogic.LoadedScene != GameScenes.LOADINGBUFFER)
            {
                if (HighLogic.LoadedScene != GameScenes.SPACECENTER || MainSystem.NetworkState < ClientState.Running ||
                    Time.realtimeSinceStartup - _joinAfterEditorSince > 15f)
                {
                    LunaLog.Log($"[Coop] Join after leaving the editor dropped (scene {HighLogic.LoadedScene})");
                    _joinAfterEditor = Guid.Empty; // went somewhere else meanwhile, or the ship never showed up
                }
                else if (ApplicationLauncher.Ready && FlightGlobals.FindVessel(_joinAfterEditor) != null)
                {
                    var id = _joinAfterEditor;
                    _joinAfterEditor = Guid.Empty;
                    LunaLog.Log($"[Coop] Left the editor, now joining {id}");
                    Join(id);
                }
            }
            if (!Display || Time.realtimeSinceStartup - _lastRefresh < RefreshInterval) return;
            _lastRefresh = Time.realtimeSinceStartup;
            Refresh();
        }

        private static string Me => SettingsSystem.CurrentSettings.PlayerName;

        private static string SpectatingMe => $"{StatusTexts.Spectating} {Me}";

        private static void Refresh()
        {
            RefreshTime();
            RefreshFlight();
            RefreshBuilding();
            RefreshCrew();
            RefreshNet();
        }

        private static void RefreshTime()
        {
            var shared = WarpSystem.Singleton.Shared;
            _warping = !shared.Level.IsNormal;
            _timeText = shared.StatusText;
            _timeColor = !shared.ClockLoaded || _warping ? Amber : Green;
            _limitText = shared.LocalMaxRails < 7 && !string.IsNullOrEmpty(shared.LocalLimitReason)
                ? $"Your warp limit: {shared.LocalLimitReason}"
                : string.Empty;
        }

        private static void RefreshFlight()
        {
            var v = FlightGlobals.ActiveVessel;
            _inFlight = HighLogic.LoadedSceneIsFlight && v != null;
            _role = Role.None;
            if (!_inFlight) return;

            _shipName = v.vesselName;
            _stageText = v.isEVA ? "on EVA" : $"stage {Math.Max(0, v.currentStage)}";
            _pilotName = CoopControlSystem.PilotOf(v);
            _role = _pilotName == Me ? Role.Pilot : string.IsNullOrEmpty(_pilotName) ? Role.Unflown : Role.Copilot;

            switch (_role)
            {
                case Role.Pilot:
                    _copilots = string.Join(", ", StatusSystem.Singleton.PlayerStatusList
                        .Where(kv => kv.Value != null && kv.Key != Me && kv.Value.StatusText == SpectatingMe)
                        .Select(kv => kv.Key).OrderBy(n => n).ToArray());
                    _bannerText = "You are flying";
                    break;
                case Role.Copilot:
                    _bannerText = $"{_pilotName} is flying";
                    break;
                default:
                    _bannerText = "Nobody is flying";
                    break;
            }
        }

        private static void RefreshCrew()
        {
            // Only the players the scene's own section doesn't already cover: in flight not those on your ship (the
            // banner names them), in the VAB/SPH not those building with you. You are never listed: you know where you are.
            Crew.Clear();
            var active = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            var builders = _building ? new HashSet<string>(CoopEditorSystem.Singleton.Others) : null;

            foreach (var kv in StatusSystem.Singleton.PlayerStatusList.OrderBy(k => k.Key))
            {
                var p = kv.Value;
                if (p == null || kv.Key == Me || (builders != null && builders.Contains(kv.Key))) continue;
                var row = new CrewRow { Name = kv.Key, Dot = Grey };
                var flown = FlownBy(kv.Key);
                if (flown != null)
                {
                    if (flown == active) continue;
                    row.Dot = Green;
                    row.Where = $"flying {flown.vesselName}";
                    if (active != null && flown.mainBody == active.mainBody)
                        row.Where += $" · {Distance(Vector3d.Distance(active.GetWorldPos3D(), flown.GetWorldPos3D()))} away";
                    row.JoinVessel = flown.id;
                }
                else if (active != null && p.StatusText == SpectatingMe)
                {
                    continue;
                }
                else
                {
                    row.Where = !string.IsNullOrEmpty(p.VesselText) ? $"{p.StatusText} ({p.VesselText})" : p.StatusText;
                }
                Crew.Add(row);
            }
        }

        private static bool _building;
        private static string _buildingText = string.Empty;
        private static readonly List<CoopEditorSystem.Assembly> Assemblies = new List<CoopEditorSystem.Assembly>();

        private static void RefreshBuilding()
        {
            var sys = CoopEditorSystem.Singleton;
            _building = CoopEditorSystem.Active && sys.Joined;
            Assemblies.Clear();
            if (!_building) return;
            Assemblies.AddRange(sys.Assemblies());
            var others = sys.Others.OrderBy(n => n).ToArray();
            var where = sys.Facility == 1 ? "SPH" : "VAB";
            _buildingText = others.Length > 0 ? $"Building with {string.Join(", ", others)}" : $"Shared {where} build · only you here";
        }

        /// <summary>The vessel a player flies (holds the control lock of), preferring a loaded one.</summary>
        private static Vessel FlownBy(string player)
        {
            Vessel best = null;
            foreach (var l in LockSystem.LockQuery.GetAllControlLocks(player))
            {
                var v = FlightGlobals.FindVessel(l.VesselId);
                if (v == null) continue;
                if (best == null || (v.loaded && !best.loaded)) best = v;
            }
            return best;
        }

        private static string Distance(double m) =>
            m < 1000 ? $"{m:0} m" : m < 1e6 ? $"{m / 1000:0.#} km" : $"{m / 1e6:0.#} Mm";

        private static void RefreshNet()
        {
            var pingMs = NetworkStatistics.PingSec * 1000;
            var worstDelay = 0.0;
            Sb.Length = 0;
            foreach (var r in CoopReplicaSystem.Singleton.Replicas.Values)
            {
                if (!r.Driving) continue;
                worstDelay = Math.Max(worstDelay, r.Delay.Delay);
                var v = FlightGlobals.FindVessel(r.VesselId);
                Sb.AppendLine($"{(v != null ? v.vesselName : r.VesselId.ToString().Substring(0, 8))}: lag {Math.Round(r.Delay.MeanLag * 1000)} ms, " +
                              $"jitter {Math.Round(r.Delay.LagDeviation * 1000)} ms, drawn {Math.Round(r.Delay.Delay * 1000)} ms behind and projected to now");
            }
            _netDetails = Sb.Length > 0 ? Sb.ToString().TrimEnd() : "No ships are being received right now.";
            var stuck = CoopLinkWatch.Warning != null;
            var quality = stuck ? "stuck" : pingMs < 80 ? "good" : pingMs < 200 ? "ok" : "poor";
            _netColor = stuck ? Red : pingMs < 80 ? Green : pingMs < 200 ? Amber : Red;
            _netText = $"Link {quality} · ping {Math.Round(pingMs)} ms" + (worstDelay > 0 ? $" · smoothing {Math.Round(worstDelay * 1000)} ms" : string.Empty);
        }

        #region Drawing

        protected override void DrawGui()
        {
            if (!_userMoved) Place();
            // Fit the content every frame, so the window shrinks again when a section goes away (scene change, fold).
            WindowRect.height = WindowHeight;
            var before = WindowRect.position;
            var placed = GUILayout.Window(6750 + MainSystem.WindowOffset, WindowRect, DrawContent, "LunaCoop", _windowStyle, LayoutOptions);
            // Unity hands back a dragged position on the next GUI call for this window, whatever event that is (usually
            // Layout or Repaint, not MouseDrag), and only a drag moves it. Once moved, Place() leaves it alone.
            if (placed.position != before) _userMoved = true;
            WindowRect = FixWindowPos(placed);
            _fittedHeight = WindowRect.height;

            var prompt = CoopSaveSystem.Prompt;
            if (prompt != null)
            {
                const float width = 380f;
                if (_voteRect.width <= 0) _voteRect = new Rect((Screen.width - width) / 2f, Screen.height * 0.3f, width, 120f);
                _voteRect = GUILayout.Window(6751 + MainSystem.WindowOffset, _voteRect, DrawVote, "Go back in time?", _windowStyle, GUILayout.Width(width));
                GUI.BringWindowToFront(6751 + MainSystem.WindowOffset);
            }
            else
            {
                _voteRect = default;
            }
        }

        private Rect _voteRect;
        private float _fittedHeight = WindowHeight;

        private void DrawVote(int windowId)
        {
            var prompt = CoopSaveSystem.Prompt;
            GUI.DrawTexture(new Rect(2, 18, _voteRect.width - 4, _voteRect.height - 20), Solid(Background), ScaleMode.StretchToFill, false);
            if (prompt == null) return;
            GUILayout.Space(4);
            GUILayout.Label(prompt.Title, Tinted(_value, Amber));
            GUILayout.Label(prompt.Text, _small);
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Agree", _bigButton)) CoopSaveSystem.Singleton.Vote(prompt.SaveId, true);
            if (GUILayout.Button("Decline", _bigButton)) CoopSaveSystem.Singleton.Vote(prompt.SaveId, false);
            GUILayout.EndHorizontal();
            GUI.DragWindow();
        }

        protected override void DrawWindowContent(int windowId)
        {
            // Paint a solid background under the content (KSP's window frame is see-through).
            if (Event.current.type == EventType.Repaint)
                GUI.DrawTexture(new Rect(2, 18, WindowRect.width - 4, Math.Max(WindowRect.height, _fittedHeight) - 20), Solid(Background), ScaleMode.StretchToFill, false);
            // Fold button, left of the close button.
            if (GUI.Button(new Rect(WindowRect.width - 48, 4, 20, 20), new GUIContent(_compact ? "+" : "-", _compact ? "Show everything" : "Show only the essentials"), _foldStyle))
            {
                _compact = !_compact;
            }
            GUI.DragWindow(MoveRect);

            // What is shown depends on where you are: only what matters there.
            if (Event.current.type == EventType.Repaint) Drawing.Length = 0;
            GUILayout.BeginVertical();
            if (CoopLinkWatch.Warning != null)
            {
                Mark("uplink");
                GUILayout.Label(CoopLinkWatch.Warning, Tinted(_small, Red));
            }
            if (HighLogic.LoadedScene == GameScenes.EDITOR)
            {
                // Building: who builds with you and the assemblies. The clock only when someone warps (it can't be
                // changed from here), saves not at all (they are taken in flight and at the Space Center).
                if (_warping) DrawTime();
                DrawBuilding(_warping);
                if (!_compact)
                {
                    DrawCrew("ELSEWHERE");
                    if (_netColor == Red) DrawNet(); // only a poor link is worth a line here
                }
            }
            else
            {
                DrawTime();
                if (_inFlight) DrawFlight();
                if (!_compact)
                {
                    DrawCrew(_inFlight ? "ELSEWHERE" : "PLAYERS");
                    DrawSaves();
                    DrawNet();
                }
            }
            if (!_compact) DrawFooter();
            GUILayout.EndVertical();
            if (Event.current.type == EventType.Repaint) DrawnSections = Drawing.ToString().TrimEnd(',');
        }

        private void DrawTime()
        {
            Mark("time");
            GUILayout.BeginHorizontal();
            Dot(_timeColor);
            GUILayout.Label(_timeText, _strong);
            GUILayout.FlexibleSpace();
            if (_warping && GUILayout.Button("Stop warp", _smallButton))
                WarpSystem.Singleton.Shared.RequestStop();
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(_limitText))
                GUILayout.Label(_limitText, Tinted(_small, Amber));
        }

        private void DrawFlight()
        {
            Mark("flight");
            Separator();
            GUILayout.BeginHorizontal();
            GUILayout.Label(_shipName, _title);
            GUILayout.FlexibleSpace();
            GUILayout.Label(_stageText, _small);
            GUILayout.EndHorizontal();

            var bannerColor = _role == Role.Pilot ? Green : _role == Role.Copilot ? Blue : Dim;
            _banner.normal.background = Solid(Color.Lerp(bannerColor, Color.black, 0.25f));
            GUILayout.Label(_bannerText, _banner, GUILayout.ExpandWidth(true));

            switch (_role)
            {
                case Role.Pilot:
                    if (!_compact)
                        GUILayout.Label(string.IsNullOrEmpty(_copilots) ? "No copilot aboard yet. Others join from their LunaCoop window." : $"Copilot: {_copilots}", _small);
                    GUI.enabled = !string.IsNullOrEmpty(_copilots);
                    if (GUILayout.Button(new GUIContent("Hand controls to copilot", "Your copilot continues the flight from exactly where it is"), _bigButton))
                        CoopControlSystem.Singleton.ReleaseControl();
                    GUI.enabled = true;
                    break;
                case Role.Copilot:
                case Role.Unflown:
                    if (_role == Role.Copilot && !_compact)
                        GUILayout.Label("Their throttle, SAS and staging show on your gauges. Take over at any time.", _small);
                    var pending = CoopControlSystem.Singleton.TakePending;
                    GUI.enabled = !pending;
                    if (GUILayout.Button(new GUIContent(pending ? "Taking control..." : "Take control", "Fly this ship; the other player becomes copilot"), _bigButton))
                        CoopControlSystem.Singleton.TakeControl();
                    GUI.enabled = true;
                    break;
            }

        }

        private void DrawBuilding(bool separator)
        {
            Mark("build");
            if (separator) Separator();
            if (!_building)
            {
                GUILayout.Label("Joining the shared build...", _value);
                return;
            }
            GUILayout.Label(_buildingText, _value);
            if (Assemblies.Count <= 1 && _compact) return;
            if (Assemblies.Count <= 1)
            {
                GUILayout.Label("Drop a part in empty space to start another assembly.", _small);
                return;
            }
            for (var i = 0; i < Assemblies.Count && i < 6; i++)
            {
                var a = Assemblies[i];
                GUILayout.BeginHorizontal();
                Dot(a.Mine || a.Holder == Me ? Green : a.Holder != null ? Amber : Grey);
                GUILayout.Label($"{a.Name} · {a.Parts} part{(a.Parts == 1 ? "" : "s")}" + (a.Mine ? " (you're on it)" : ""), _small);
                GUILayout.FlexibleSpace();
                if (a.Holder == Me && !a.Mine)
                    GUILayout.Label("in your hand", _small);
                else if (a.Holder != null && !a.Mine)
                    GUILayout.Label($"{a.Holder} has it", Tinted(_small, Amber));
                else if (!a.Mine && GUILayout.Button(new GUIContent("Work on", "Make this the assembly you build on; the one you're on now stays where it is"), _smallButton, GUILayout.Width(62)))
                {
                    var r = CoopEditorSystem.Singleton.WorkOn(a.Root);
                    if (!r.StartsWith("working")) LunaScreenMsg.PostScreenMessage(r, 3f, ScreenMessageStyle.UPPER_CENTER);
                }
                GUILayout.EndHorizontal();
            }
        }

        private void DrawCrew(string title)
        {
            // In flight and in the VAB/SPH the others with you are shown above; say nothing when nobody is elsewhere.
            if (Crew.Count == 0 && title == "ELSEWHERE") return;
            Mark("crew");
            Separator();
            GUILayout.Label(title, _section);
            if (Crew.Count == 0)
                GUILayout.Label("Nobody else is here yet.", _small);
            foreach (var row in Crew)
            {
                GUILayout.BeginHorizontal();
                Dot(row.Dot);
                GUILayout.BeginVertical();
                GUILayout.Label(row.Name, _value);
                if (!string.IsNullOrEmpty(row.Where))
                    GUILayout.Label(row.Where, _small);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                if (row.JoinVessel != Guid.Empty &&
                    GUILayout.Button(new GUIContent("Join", $"Switch to {row.Name}'s ship as copilot"), _smallButton, GUILayout.Width(48)))
                    Join(row.JoinVessel);
                GUILayout.EndHorizontal();
            }
        }

        private bool _showSaves;

        private void DrawSaves()
        {
            Mark("saves");
            Separator();
            var reloading = CoopSaveSystem.ReloadStatus;
            if (reloading != null)
            {
                GUILayout.Label(reloading, Tinted(_small, Amber));
                return;
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label("SAVES", _section);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(new GUIContent("Quicksave", "Save the shared world for everyone (F5)"), _smallButton))
                CoopSaveSystem.Singleton.Quicksave();
            var active = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            var launch = active != null ? CoopSaveSystem.LaunchSaveFor(active.id) : null;
            if (launch.HasValue && GUILayout.Button(new GUIContent("Revert", "Revert to the launch of this ship, for everyone (asks the others first)"), _smallButton))
                CoopSaveSystem.Singleton.RevertToLaunch(active.id);
            if (GUILayout.Button(new GUIContent(_showSaves ? "less" : $"all {CoopSaveSystem.Saves.Count}", "Shared saves on the server"), _smallButton, GUILayout.Width(48)))
                _showSaves = !_showSaves;
            GUILayout.EndHorizontal();
            if (!_showSaves) return;

            if (CoopSaveSystem.Saves.Count == 0)
                GUILayout.Label("No shared saves yet. F5 saves for everyone; every launch is saved too.", _small);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (var i = 0; i < CoopSaveSystem.Saves.Count && i < 8; i++)
            {
                var e = CoopSaveSystem.Saves[i];
                GUILayout.BeginHorizontal();
                GUILayout.BeginVertical();
                var title = e.Kind == (int)CoopSaveKind.Quick ? "Quicksave" : e.Kind == (int)CoopSaveKind.Launch ? $"Launch of {e.Name}" : e.Name;
                GUILayout.Label(title, _value);
                GUILayout.Label($"{Ago(now - e.CreatedUnixSec)} by {e.Player}", _small);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(new GUIContent("Load", "Go back to this save, for everyone (asks the others first)"), _smallButton, GUILayout.Width(48)))
                    CoopSaveSystem.Singleton.Load(e.Id);
                GUILayout.EndHorizontal();
            }
        }

        private static string Ago(long seconds)
        {
            if (seconds < 60) return "just now";
            if (seconds < 3600) return $"{seconds / 60} min ago";
            if (seconds < 86400) return $"{seconds / 3600} h ago";
            return $"{seconds / 86400} d ago";
        }

        private void DrawNet()
        {
            Mark("net");
            Separator();
            GUILayout.BeginHorizontal();
            Dot(_netColor);
            GUILayout.Label(_netText, _small);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(_showNet ? "less" : "more", _smallButton, GUILayout.Width(48)))
                _showNet = !_showNet;
            GUILayout.EndHorizontal();
            if (_showNet)
                GUILayout.Label(_netDetails, _small);
        }

        /// <summary>Chat, settings and disconnect: what is left of Luna Multiplayer's own window that matters in co-op.</summary>
        private void DrawFooter()
        {
            Mark("footer");
            Separator();
            GUILayout.BeginHorizontal();
            var unread = ChatSystem.Singleton.NewMessageReceived && !ChatWindow.Singleton.Display;
            if (GUILayout.Button(new GUIContent(unread ? "Chat (new)" : "Chat", "Open the chat"), unread ? Tinted(_smallButton, Amber) : _smallButton))
                ChatWindow.Singleton.Display = !ChatWindow.Singleton.Display;
            if (GUILayout.Button(new GUIContent("Settings", "Luna Multiplayer settings"), _smallButton))
                OptionsWindow.Singleton.Display = !OptionsWindow.Singleton.Display;
            if (GUILayout.Button(new GUIContent(ShowClassic ? "Hide LMP" : "LMP", "Luna Multiplayer's own window: craft library, screenshots, admin"), _smallButton))
                ShowClassic = !ShowClassic;
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(new GUIContent("Disconnect", "Leave the server"), _smallButton))
                MainSystem.Singleton.DisconnectFromGame();
            GUILayout.EndHorizontal();
        }

        /// <summary>Switch to another player's ship, where this game becomes its copilot.</summary>
        public static void Join(Guid vesselId)
        {
            if (HighLogic.LoadedScene == GameScenes.EDITOR)
            {
                // Flying straight out of the VAB/SPH leaves its parts half torn down and KSP falls back to the Space
                // Center; leave the editor the normal way first and carry on from there (see Update).
                _joinAfterEditor = vesselId;
                _joinAfterEditorSince = Time.realtimeSinceStartup;
                HighLogic.LoadScene(GameScenes.SPACECENTER);
                return;
            }
            var target = FlightGlobals.FindVessel(vesselId);
            var from = FlightGlobals.ActiveVessel;
            if (target == null)
            {
                LunaLog.LogWarning($"[LMP]: [Coop] Join: vessel {vesselId} is not in this game");
                return;
            }
            if (HighLogic.LoadedSceneIsFlight && target.loaded)
            {
                LunaLog.Log($"[LMP]: [Coop] Join: switching from {from?.vesselName ?? "nothing"} to {target.vesselName} ({vesselId}), {Distance(from, target)}");
                VesselSwitcherSystem.Singleton.SwitchToVessel(target);
                return;
            }
            // Far away (or not in flight): what the map view and the Tracking Station do, reload flight focused on it.
            var index = FlightGlobals.Vessels.IndexOf(target);
            if (index < 0) return;
            LunaLog.Log($"[LMP]: [Coop] Join: reloading flight on {target.vesselName} ({vesselId}) from {from?.vesselName ?? HighLogic.LoadedScene.ToString()}, {Distance(from, target)}");
            FlightDriver.StartAndFocusVessel(HighLogic.CurrentGame.Updated(), index);
        }

        private static string Distance(Vessel a, Vessel b) =>
            a == null || b == null || a.mainBody != b.mainBody ? "different place" : $"{(a.GetWorldPos3D() - b.GetWorldPos3D()).magnitude:F0} m apart";

        private static void Dot(Color c)
        {
            var r = GUILayoutUtility.GetRect(10, 16, GUILayout.Width(10), GUILayout.Height(16));
            if (Event.current.type == EventType.Repaint)
                GUI.DrawTexture(new Rect(r.x + 1, r.y + 5, 7, 7), Solid(c));
            GUILayout.Space(2);
        }

        private static void Separator()
        {
            GUILayout.Space(4);
            var r = GUILayoutUtility.GetRect(10, 1, GUILayout.ExpandWidth(true), GUILayout.Height(1));
            if (Event.current.type == EventType.Repaint)
                GUI.DrawTexture(r, Solid(Line));
            GUILayout.Space(3);
        }

        #endregion

        #region Styles

        private GUIStyle _windowStyle, _strong, _title, _value, _small, _section, _banner, _bigButton, _smallButton,
            _foldStyle;
        private readonly Dictionary<GUIStyle, Dictionary<Color, GUIStyle>> _tinted = new Dictionary<GUIStyle, Dictionary<Color, GUIStyle>>();
        private static readonly Dictionary<Color, Texture2D> Textures = new Dictionary<Color, Texture2D>();
        private bool _userMoved;

        private static Texture2D Solid(Color c)
        {
            if (Textures.TryGetValue(c, out var t) && t != null) return t;
            t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            Textures[c] = t;
            return t;
        }

        private GUIStyle Tinted(GUIStyle s, Color c)
        {
            if (!_tinted.TryGetValue(s, out var byColor)) _tinted[s] = byColor = new Dictionary<Color, GUIStyle>();
            if (!byColor.TryGetValue(c, out var t))
            {
                t = new GUIStyle(s);
                t.normal.textColor = c;
                byColor[c] = t;
            }
            return t;
        }

        private static GUIStyle MakeLabel(GUIStyle from, int size, FontStyle font, Color color)
        {
            var s = new GUIStyle(from) { fontSize = size, fontStyle = font, wordWrap = true, richText = false };
            s.normal.textColor = color;
            s.margin = new RectOffset(2, 2, 1, 1);
            s.padding = new RectOffset(1, 1, 1, 1);
            return s;
        }

        public override void SetStyles()
        {
            _windowStyle = new GUIStyle(Skin.window);
            var label = Skin.label;
            _strong = MakeLabel(label, 13, FontStyle.Bold, Color.white);
            _strong.wordWrap = false;
            _title = MakeLabel(label, 15, FontStyle.Bold, Color.white);
            _value = MakeLabel(label, 12, FontStyle.Bold, new Color(0.92f, 0.93f, 0.95f));
            _small = MakeLabel(label, 11, FontStyle.Normal, new Color(0.72f, 0.74f, 0.77f));
            _section = MakeLabel(label, 10, FontStyle.Bold, new Color(0.55f, 0.68f, 0.85f));
            _section.margin = new RectOffset(2, 2, 3, 2);

            _banner = MakeLabel(label, 13, FontStyle.Bold, Color.white);
            _banner.alignment = TextAnchor.MiddleCenter;
            _banner.padding = new RectOffset(4, 4, 5, 5);
            _banner.margin = new RectOffset(2, 2, 4, 3);

            _bigButton = new GUIStyle(Skin.button) { fontSize = 14, fontStyle = FontStyle.Bold, fixedHeight = 30 };
            _bigButton.margin = new RectOffset(2, 2, 3, 3);
            _smallButton = new GUIStyle(Skin.button) { fontSize = 11, fixedHeight = 20, padding = new RectOffset(6, 6, 2, 2) };
            _foldStyle = new GUIStyle(Skin.button) { fontSize = 13, fontStyle = FontStyle.Bold, padding = new RectOffset(0, 0, 0, 2) };

            WindowRect = new Rect(Screen.width * 0.9f - WindowWidth, 45, WindowWidth, WindowHeight);
            MoveRect = new Rect(0, 0, int.MaxValue, TitleHeight);

            LayoutOptions = new GUILayoutOption[2];
            LayoutOptions[0] = GUILayout.MinWidth(WindowWidth);
            LayoutOptions[1] = GUILayout.MaxWidth(WindowWidth);
        }

        #endregion

        /// <summary>
        /// Top right, clear of LMP's status window (otherwise that one draws over this): above it when there is
        /// room, else beside it. Once the player drags this window it stays where they put it.
        /// </summary>
        private void Place()
        {
            var x = Screen.width * 0.9f - WindowWidth;
            var y = 45f;
            var status = Status.StatusWindow.Singleton;
            if (status.Display)
            {
                var s = status.ScreenRect;
                var height = Math.Max(WindowRect.height, 220f);
                if (s.y - y >= height + 5)
                {
                    x = s.xMax - WindowWidth;
                }
                else
                {
                    x = s.x - WindowWidth - 8;
                    y = Math.Max(y, s.y);
                }
            }
            WindowRect.x = Mathf.Max(0, x);
            WindowRect.y = y;
        }

        public override void RemoveWindowLock()
        {
            if (IsWindowLocked)
            {
                IsWindowLocked = false;
                InputLockManager.RemoveControlLock("LMP_CoopWindowLock");
            }
        }

        public override void CheckWindowLock()
        {
            if (Display)
            {
                Vector2 mousePos = Input.mousePosition;
                mousePos.y = Screen.height - mousePos.y;
                var shouldLock = WindowRect.Contains(mousePos) || (CoopSaveSystem.Prompt != null && _voteRect.Contains(mousePos));
                if (shouldLock && !IsWindowLocked)
                {
                    // Only block clicks, never flight controls, so the pilot can fly with the mouse over the window.
                    InputLockManager.SetControlLock(ControlTypes.CAMERACONTROLS | ControlTypes.MAP | ControlTypes.UI_DIALOGS | ControlTypes.ACTIONS_SHIP, "LMP_CoopWindowLock");
                    IsWindowLocked = true;
                }
                if (!shouldLock && IsWindowLocked)
                    RemoveWindowLock();
            }

            if (!Display && IsWindowLocked)
                RemoveWindowLock();
        }
    }
}
