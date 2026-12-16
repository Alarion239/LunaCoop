using System;
using LmpClient.Network;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.TimeSync;
using LmpCommon.Coop;
using LmpCommon.Enums;
using LmpCommon.Message.Data.Warp;
using UnityEngine;

namespace LmpClient.Systems.Warp
{
    /// <summary>
    /// LunaCoop: client side of the shared clock (server WarpMode = Shared).
    /// Local warp key presses become requests to the server; the server's decision is applied to KSP here.
    /// </summary>
    public class SharedWarpController
    {
        public static bool Active => SettingsSystem.ServerSettings != null && SettingsSystem.ServerSettings.WarpMode == WarpMode.Shared;

        /// <summary>True while we are applying the server's rate, so the TimeWarp Harmony patches let the call through.</summary>
        public bool Applying { get; private set; }

        public SharedClock Clock { get; } = new SharedClock(0);
        public bool ClockLoaded { get; private set; }

        public WarpLevel Level { get; private set; } = WarpLevel.Normal;
        public string RequestedBy { get; private set; } = string.Empty;
        public string LimitingPlayer { get; private set; } = string.Empty;
        public string LimitReason { get; private set; } = string.Empty;
        public int LocalMaxRails { get; private set; } = 7;
        public int LocalMaxPhysics { get; private set; } = 3;
        public string LocalLimitReason { get; private set; } = string.Empty;

        private readonly object _pendingLock = new object();
        private int _sentMaxRails = -1;
        private int _sentMaxPhysics = -1;
        private string _sentReason;
        private float _lastLimitsSendTime;
        private ScreenMessage _message;

        public void Reset()
        {
            ClockLoaded = false;
            Clock.Load(0, 0, 1);
            Level = WarpLevel.Normal;
            RequestedBy = LimitingPlayer = LimitReason = string.Empty;
            lock (_pendingLock) { _pendingCopy = null; }
            _sentMaxRails = _sentMaxPhysics = -1;
            _sentReason = null;
            Applying = false;
        }

        /// <summary>Game time the shared clock says we should be at right now.</summary>
        public double TargetGameTime => Clock.GameTimeAt(TimeSyncSystem.ServerClockSec);

        #region Network thread

        public void OnStateReceived(WarpSharedStateMsgData data)
        {
            // Copy what we need: the message object is recycled after handling.
            var copy = new WarpSharedStateCopy
            {
                Physics = data.Physics,
                Index = data.Index,
                Rate = data.Rate,
                BaseOffset = data.BaseOffset,
                AnchorServerClock = data.AnchorServerClock,
                SubspaceId = data.SubspaceId,
                RequestedBy = data.RequestedBy ?? string.Empty,
                LimitingPlayer = data.LimitingPlayer ?? string.Empty,
                LimitReason = data.LimitReason ?? string.Empty
            };
            lock (_pendingLock)
            {
                _pendingCopy = copy;
            }
            // The clock itself can be loaded immediately so time math is right even before the Unity thread runs.
            Clock.Load(copy.BaseOffset, copy.AnchorServerClock, copy.Rate);
            ClockLoaded = true;
        }

        private class WarpSharedStateCopy
        {
            public bool Physics;
            public int Index;
            public float Rate;
            public double BaseOffset;
            public double AnchorServerClock;
            public int SubspaceId;
            public string RequestedBy;
            public string LimitingPlayer;
            public string LimitReason;
        }

        private WarpSharedStateCopy _pendingCopy;

        #endregion

        #region Unity thread

        /// <summary>Called every frame from the warp system routine.</summary>
        public void Update()
        {
            WarpSharedStateCopy state;
            lock (_pendingLock)
            {
                state = _pendingCopy;
                _pendingCopy = null;
            }

            if (state != null)
                ApplyState(state);

            if (Time.realtimeSinceStartup - _lastLimitsSendTime > 0.5f)
            {
                _lastLimitsSendTime = Time.realtimeSinceStartup;
                UpdateAndSendLimits();
            }

            // KSP may refuse or drop a rate on its own (e.g. warp-to finishing). Keep KSP on the shared level.
            EnforceLevel();
        }

        private void ApplyState(WarpSharedStateCopy state)
        {
            var newLevel = state.Physics ? WarpLevel.PhysicsWarp(state.Index) : WarpLevel.Rails(state.Index);
            var changed = newLevel != Level;
            Level = newLevel;
            RequestedBy = state.RequestedBy;
            LimitingPlayer = state.LimitingPlayer;
            LimitReason = state.LimitReason;

            if (WarpSystem.Singleton.CurrentSubspace != state.SubspaceId && state.SubspaceId >= 0)
            {
                WarpSystem.Singleton.SkipSubspaceProcess = true;
                WarpSystem.Singleton.CurrentSubspace = state.SubspaceId;
            }

            ApplyLevelToKsp(Level);

            if (changed)
                ShowLevelMessage();
        }

        private void EnforceLevel()
        {
            if (TimeWarp.fetch == null || !HighLogic.LoadedSceneIsGame) return;
            if (TimeWarp.CurrentRateIndex != Level.Index || (Level.Index > 0 && (TimeWarp.WarpMode == TimeWarp.Modes.LOW) != Level.Physics))
                ApplyLevelToKsp(Level);
        }

        private void ApplyLevelToKsp(WarpLevel level)
        {
            if (TimeWarp.fetch == null) return;
            try
            {
                Applying = true;
                if (!level.IsNormal)
                {
                    var mode = level.Physics ? TimeWarp.Modes.LOW : TimeWarp.Modes.HIGH;
                    if (TimeWarp.WarpMode != mode)
                        TimeWarp.fetch.Mode = mode;
                }
                if (TimeWarp.CurrentRateIndex != level.Index)
                    TimeWarp.SetRate(level.Index, false, false);
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[LunaCoop] Failed to apply shared warp {level}: {e}");
            }
            finally
            {
                Applying = false;
            }
        }

        /// <summary>
        /// Called from the TimeWarp.SetRate Harmony prefix when the local game (player key press, warp-to, KSP itself)
        /// wants a different rate. Turns it into a request to the server and blocks the local change.
        /// </summary>
        public bool InterceptSetRate(int rateIndex)
        {
            if (Applying) return true;

            var physics = TimeWarp.fetch != null && TimeWarp.WarpMode == TimeWarp.Modes.LOW;
            var requested = physics ? WarpLevel.PhysicsWarp(rateIndex) : WarpLevel.Rails(rateIndex);
            if (requested != Level)
                SendRequest(requested);
            return false;
        }

        public void RequestStop()
        {
            SendRequest(WarpLevel.Normal);
        }

        private static void SendRequest(WarpLevel level)
        {
            var msgData = NetworkMain.CliMsgFactory.CreateNewMessageData<WarpSharedRequestMsgData>();
            msgData.PlayerName = SettingsSystem.CurrentSettings.PlayerName;
            msgData.Physics = level.Physics;
            msgData.Index = level.Index;
            WarpSystem.Singleton.MessageSender.SendMessage(msgData);
        }

        private void UpdateAndSendLimits()
        {
            ComputeLocalLimits(out var maxRails, out var maxPhysics, out var reason);
            LocalMaxRails = maxRails;
            LocalMaxPhysics = maxPhysics;
            LocalLimitReason = reason;

            if (maxRails == _sentMaxRails && maxPhysics == _sentMaxPhysics && reason == _sentReason) return;
            _sentMaxRails = maxRails;
            _sentMaxPhysics = maxPhysics;
            _sentReason = reason;

            var msgData = NetworkMain.CliMsgFactory.CreateNewMessageData<WarpSharedLimitsMsgData>();
            msgData.PlayerName = SettingsSystem.CurrentSettings.PlayerName;
            msgData.MaxRails = maxRails;
            msgData.MaxPhysics = maxPhysics;
            msgData.Reason = reason;
            WarpSystem.Singleton.MessageSender.SendMessage(msgData);
        }

        /// <summary>
        /// The fastest warp KSP would allow for our active vessel right now. Mirrors KSP's own rules:
        /// altitude limits per body, no rails warp under thrust or while moving on the surface.
        /// </summary>
        private static void ComputeLocalLimits(out int maxRails, out int maxPhysics, out string reason)
        {
            maxRails = 7;
            maxPhysics = 3;
            reason = string.Empty;

            if (!HighLogic.LoadedSceneIsFlight) return;
            var vessel = FlightGlobals.ActiveVessel;
            if (vessel == null || vessel.mainBody == null) return;

            if (TimeWarp.fetch != null)
            {
                maxRails = Math.Min(maxRails, TimeWarp.fetch.warpRates.Length - 1);
                maxPhysics = Math.Min(maxPhysics, TimeWarp.fetch.physicsWarpRates.Length - 1);
            }

            if (vessel.LandedOrSplashed)
            {
                if (vessel.srfSpeed > 0.5)
                {
                    maxRails = 0;
                    reason = "moving on the surface";
                }
                return;
            }

            var limits = vessel.mainBody.timeWarpAltitudeLimits;
            if (limits != null)
            {
                for (var i = Math.Min(maxRails, limits.Length - 1); i > 0; i--)
                {
                    if (vessel.altitude > limits[i])
                        break;
                    maxRails = i - 1;
                }
                if (maxRails < 7)
                    reason = vessel.mainBody.atmosphere && vessel.altitude < vessel.mainBody.atmosphereDepth ? "in atmosphere" : "too low";
            }

            if (IsUnderThrust(vessel))
            {
                maxRails = 0;
                reason = "under thrust";
            }
        }

        private static bool IsUnderThrust(Vessel vessel)
        {
            if (!vessel.loaded) return false;
            for (var i = 0; i < vessel.parts.Count; i++)
            {
                var engines = vessel.parts[i].FindModulesImplementing<ModuleEngines>();
                for (var j = 0; j < engines.Count; j++)
                {
                    if (engines[j].EngineIgnited && engines[j].finalThrust > 0.01f)
                        return true;
                }
            }
            return false;
        }

        private void ShowLevelMessage()
        {
            if (_message != null) _message.duration = 0;
            string text;
            if (Level.IsNormal)
                text = string.IsNullOrEmpty(LimitingPlayer) ? $"Shared warp stopped{By(RequestedBy)}" : $"Warp held at 1x by {LimitingPlayer}{Reason()}";
            else
            {
                var rate = Level.Physics ? TimeWarp.fetch.physicsWarpRates[Math.Min(Level.Index, TimeWarp.fetch.physicsWarpRates.Length - 1)]
                                         : TimeWarp.fetch.warpRates[Math.Min(Level.Index, TimeWarp.fetch.warpRates.Length - 1)];
                text = $"Shared warp {rate:0.#}x{(Level.Physics ? " (physics)" : string.Empty)}{By(RequestedBy)}";
                if (!string.IsNullOrEmpty(LimitingPlayer))
                    text += $" - limited by {LimitingPlayer}{Reason()}";
            }
            _message = LunaScreenMsg.PostScreenMessage(text, 4f, ScreenMessageStyle.UPPER_CENTER);
        }

        private string Reason() => string.IsNullOrEmpty(LimitReason) ? string.Empty : $" ({LimitReason})";
        private static string By(string player) => string.IsNullOrEmpty(player) || player == "Server" ? string.Empty : $" by {player}";

        public string StatusText
        {
            get
            {
                if (!ClockLoaded) return "Shared time: waiting for server";
                var text = Level.IsNormal ? "Shared time 1x" : $"Shared warp {Clock.Rate:0.#}x";
                if (!string.IsNullOrEmpty(LimitingPlayer)) text += $" (limited by {LimitingPlayer}{Reason()})";
                return text;
            }
        }

        #endregion
    }
}
