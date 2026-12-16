using LmpClient.Base;
using LmpClient.Network;
using LmpClient.Systems.Coop;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Status;
using LmpClient.Systems.Warp;
using LmpClient.VesselUtilities;
using LmpCommon.Coop;
using LmpCommon.Enums;
using System;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace LmpClient.Windows.Coop
{
    /// <summary>
    /// LunaCoop window: shared time, who flies the current ship, take/release control, the pilot's cockpit, players
    /// and link quality. Shown automatically when the server runs in shared (co-op) mode.
    /// </summary>
    public class CoopWindow : Window<CoopWindow>
    {
        private const float WindowWidth = 270;
        private const float WindowHeight = 60;
        private const float RefreshInterval = 0.25f;

        private static bool _display = true;
        private static bool _showNet;
        private static float _lastRefresh;

        private static string _timeLine = string.Empty;
        private static string _limitLine = string.Empty;
        private static string _shipLine = string.Empty;
        private static string _pilotLine = string.Empty;
        private static string _cockpitLine = string.Empty;
        private static string _playersText = string.Empty;
        private static string _netLine = string.Empty;
        private static string _netDetails = string.Empty;
        private static bool _inFlight;
        private static bool _iAmPilot;
        private static bool _canTake;
        private static bool _warping;

        private static readonly StringBuilder Sb = new StringBuilder();

        public override bool Display
        {
            get => base.Display && _display && SharedWarpController.Active && MainSystem.NetworkState >= ClientState.Running &&
                   HighLogic.LoadedScene >= GameScenes.SPACECENTER;
            set => base.Display = _display = value;
        }

        protected override void NetworkEventHandler(ClientState data)
        {
            // Open automatically once connected to a co-op server.
            if (data == ClientState.Running && SharedWarpController.Active)
                Display = true;
        }

        public override void Update()
        {
            base.Update();
            if (!Display || Time.realtimeSinceStartup - _lastRefresh < RefreshInterval) return;
            _lastRefresh = Time.realtimeSinceStartup;
            Refresh();
        }

        private static void Refresh()
        {
            var inv = CultureInfo.InvariantCulture;
            var shared = WarpSystem.Singleton.Shared;
            _warping = !shared.Level.IsNormal;
            _timeLine = shared.StatusText;
            _limitLine = string.Empty;
            if (shared.LocalMaxRails < 7 && !string.IsNullOrEmpty(shared.LocalLimitReason))
                _limitLine = $"Your warp limit: {shared.LocalLimitReason}";

            _inFlight = HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null;
            _iAmPilot = _canTake = false;
            _shipLine = _pilotLine = _cockpitLine = string.Empty;
            if (_inFlight)
            {
                var v = FlightGlobals.ActiveVessel;
                var pilot = CoopControlSystem.PilotOf(v);
                var me = SettingsSystem.CurrentSettings.PlayerName;
                _iAmPilot = pilot == me;
                _canTake = !_iAmPilot;
                _shipLine = v.vesselName;
                _pilotLine = _iAmPilot ? "You are flying" : string.IsNullOrEmpty(pilot) ? "Nobody is flying" : $"{pilot} is flying - you are copilot";

                var replica = CoopReplicaSystem.Singleton.GetReplica(v.id);
                if (!_iAmPilot && replica?.Cockpit != null)
                {
                    var c = replica.Cockpit;
                    var mode = c.Sas ? ((VesselAutopilot.AutopilotMode)c.SasMode).ToString() : "off";
                    var lit = 0;
                    foreach (var ignited in c.EngineIgnited) if (ignited) lit++;
                    _cockpitLine = $"Throttle {Math.Round(c.MainThrottle * 100)}%   SAS {mode}   RCS {(c.Rcs ? "on" : "off")}\n" +
                                   $"Stick P{c.Pitch.ToString("+0.00;-0.00", inv)} Y{c.Yaw.ToString("+0.00;-0.00", inv)} R{c.Roll.ToString("+0.00;-0.00", inv)}   Engines lit {lit}/{c.EngineIds.Count}";
                }
            }

            Sb.Length = 0;
            foreach (var kv in StatusSystem.Singleton.PlayerStatusList)
            {
                var p = kv.Value;
                if (p == null) continue;
                var where = !string.IsNullOrEmpty(p.VesselText) ? p.VesselText : p.StatusText;
                Sb.AppendLine($"{kv.Key}: {where}");
            }
            _playersText = Sb.ToString().TrimEnd();

            var pingMs = NetworkStatistics.PingSec * 1000;
            Sb.Length = 0;
            var worstDelay = 0.0;
            foreach (var r in CoopReplicaSystem.Singleton.Replicas.Values)
            {
                if (!r.Driving) continue;
                worstDelay = Math.Max(worstDelay, r.Delay.Delay);
                var v = FlightGlobals.FindVessel(r.VesselId);
                Sb.AppendLine($"{(v != null ? v.vesselName : r.VesselId.ToString().Substring(0, 8))}: lag {Math.Round(r.Delay.MeanLag * 1000)}ms " +
                              $"jitter {Math.Round(r.Delay.LagDeviation * 1000)}ms, shown {Math.Round(r.Delay.Delay * 1000)}ms behind then projected ({r.LastKind})");
            }
            _netDetails = Sb.Length > 0 ? Sb.ToString().TrimEnd() : "No ships are being received right now.";
            var quality = pingMs < 80 ? "good" : pingMs < 200 ? "ok" : "poor";
            _netLine = $"Link {quality}: ping {Math.Round(pingMs)}ms" + (worstDelay > 0 ? $", smoothing {Math.Round(worstDelay * 1000)}ms" : string.Empty);
        }

        protected override void DrawGui()
        {
            if (!_userMoved) Place();
            var before = WindowRect.position;
            WindowRect = FixWindowPos(GUILayout.Window(6750 + MainSystem.WindowOffset, WindowRect, DrawContent, "LunaCoop", _windowStyle, LayoutOptions));
            if (Event.current.rawType == EventType.MouseDrag && WindowRect.position != before) _userMoved = true;
        }

        protected override void DrawWindowContent(int windowId)
        {
            // Paint a solid background under the content (KSP's window frame is see-through).
            if (_background != null && Event.current.type == EventType.Repaint)
                GUI.DrawTexture(new Rect(2, 18, WindowRect.width - 4, WindowRect.height - 20), _background, ScaleMode.StretchToFill, false);
            GUI.DragWindow(MoveRect);
            GUILayout.BeginVertical();

            GUILayout.BeginHorizontal();
            GUILayout.Label(_timeLine, BoldGreenLabelStyle);
            GUILayout.FlexibleSpace();
            if (_warping && GUILayout.Button("Stop warp"))
                WarpSystem.Singleton.Shared.RequestStop();
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(_limitLine))
                GUILayout.Label(_limitLine);

            if (_inFlight)
            {
                GUILayout.Space(4);
                GUILayout.Label(_shipLine, BoldGreenLabelStyle);
                GUILayout.Label(_pilotLine);
                if (_iAmPilot)
                {
                    if (GUILayout.Button("Release control to copilot"))
                        CoopControlSystem.Singleton.ReleaseControl();
                }
                else if (_canTake)
                {
                    GUI.enabled = !CoopControlSystem.Singleton.TakePending;
                    if (GUILayout.Button(CoopControlSystem.Singleton.TakePending ? "Taking control..." : "Take control"))
                        CoopControlSystem.Singleton.TakeControl();
                    GUI.enabled = true;
                }
                if (!string.IsNullOrEmpty(_cockpitLine))
                    GUILayout.Label(_cockpitLine);
            }

            if (!string.IsNullOrEmpty(_playersText))
            {
                GUILayout.Space(4);
                GUILayout.Label("Players", BoldGreenLabelStyle);
                GUILayout.Label(_playersText);
            }

            GUILayout.Space(4);
            _showNet = GUILayout.Toggle(_showNet, _netLine);
            if (_showNet)
                GUILayout.Label(_netDetails);

            GUILayout.EndVertical();
        }

        private GUIStyle _windowStyle;
        private Texture2D _background;
        private bool _userMoved;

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

        public override void SetStyles()
        {
            // KSP's window background is see-through; over the busy flight view (and other LMP windows) that is hard
            // to read, so use the same frame with a solid background.
            _background = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _background.SetPixel(0, 0, new Color(0.09f, 0.10f, 0.11f, 1f));
            _background.Apply();
            _windowStyle = new GUIStyle(Skin.window);

            // Top right, above LMP's own status window (which sits centred on the right edge).
            WindowRect = new Rect(Screen.width * 0.9f - WindowWidth, 45, WindowWidth, WindowHeight);
            MoveRect = new Rect(0, 0, int.MaxValue, TitleHeight);

            LayoutOptions = new GUILayoutOption[2];
            LayoutOptions[0] = GUILayout.MinWidth(WindowWidth);
            LayoutOptions[1] = GUILayout.MaxWidth(WindowWidth);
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
                var shouldLock = WindowRect.Contains(mousePos);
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
