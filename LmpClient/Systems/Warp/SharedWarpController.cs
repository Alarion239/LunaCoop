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

        // KSP never changes the warp rate at once: it eases from the old rate to the new one over one second, while
        // the shared clock switches at once. So every game falls behind the clock while warp speeds up (by about
        // half a second times the rate change) and gets ahead again while it slows down. That is expected, the same
        // in every game, and evens out back at 1x. RampLagSec is how far behind the clock this game should be
        // right now because of it, so the time sync only corrects real drift instead of jerking the clock.
        private double _rampLag;
        private double _pendingJumpLag;

        /// <summary>Seconds of game time this game is expected to be behind the shared clock while KSP eases the warp rate.</summary>
        public double RampLagSec => _rampLag;

        /// <summary>Called when the game time is set straight to the shared clock.</summary>
        public void ResetRampLag() => _rampLag = 0;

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
            _warpToUT = double.NaN;
            _rampLag = 0;
            lock (_pendingLock) { _pendingJumpLag = 0; }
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
                // The new rate counts from the server's moment of the change, a little in the past: the shared
                // clock jumps by that bit at once, which this game cannot have followed yet.
                if (ClockLoaded)
                {
                    var late = Math.Min(Math.Max(TimeSyncSystem.ServerClockSec - copy.AnchorServerClock, 0), 2);
                    _pendingJumpLag += (Math.Max(copy.Rate, 1f) - Clock.Rate) * late;
                }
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
            double jumpLag;
            lock (_pendingLock)
            {
                state = _pendingCopy;
                _pendingCopy = null;
                jumpLag = _pendingJumpLag;
                _pendingJumpLag = 0;
            }
            TrackRampLag(jumpLag);

            if (state != null)
                ApplyState(state);

            if (Time.realtimeSinceStartup - _lastLimitsSendTime > 0.5f)
            {
                _lastLimitsSendTime = Time.realtimeSinceStartup;
                UpdateAndSendLimits();
            }

            UpdateWarpTo();

            // KSP may refuse or drop a rate on its own (e.g. warp-to finishing). Keep KSP on the shared level.
            EnforceLevel();
        }

        private void ApplyState(WarpSharedStateCopy state)
        {
            var newLevel = state.Physics ? WarpLevel.PhysicsWarp(state.Index) : WarpLevel.Rails(state.Index);
            var changed = newLevel != Level;
            if (WarpToActive && changed && !string.IsNullOrEmpty(state.RequestedBy) && state.RequestedBy != "Server" &&
                state.RequestedBy != SettingsSystem.CurrentSettings.PlayerName)
            {
                LunaLog.Log($"[LMP]: [Coop] Warp-to cancelled: {state.RequestedBy} changed the shared warp");
                _warpToUT = double.NaN;
            }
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

        private void TrackRampLag(double jumpLag)
        {
            if (!ClockLoaded || TimeWarp.fetch == null || !HighLogic.LoadedSceneIsGame)
            {
                _rampLag = 0;
                return;
            }
            var dt = Time.unscaledDeltaTime;
            _rampLag += jumpLag + (Clock.Rate - TimeWarp.CurrentRate) * dt;
            // Back at 1x the two ramps have cancelled out; let what is left go (the time sync handles real drift).
            if (Level.IsNormal && Math.Abs(TimeWarp.CurrentRate - 1f) < 0.01f)
                _rampLag *= Math.Exp(-dt);
            var limit = 2d * Math.Max(Clock.Rate, TimeWarp.CurrentRate);
            _rampLag = Math.Max(-limit, Math.Min(limit, _rampLag));
        }

        private void EnforceLevel()
        {
            if (TimeWarp.fetch == null || !HighLogic.LoadedSceneIsGame) return;
            if (TimeWarp.CurrentRateIndex != Level.Index || (Level.Index > 0 && (TimeWarp.WarpMode == TimeWarp.Modes.LOW) != Level.Physics)
                || TimeWarp.CurrentRate < 0.01f)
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
                if (TimeWarp.CurrentRateIndex != level.Index || TimeWarp.CurrentRate < 0.01f)
                {
                    if (TimeWarp.CurrentRate < 0.01f)
                        LunaLog.Log($"[LMP]: [Coop] KSP's warp rate was 0, setting it to the shared {level}");
                    TimeWarp.SetRate(level.Index, false, false);
                }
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
            // Not a change of the shared level (KSP's own start-up call that sets 1x, or a key press at the end of the
            // range): let KSP run it. Blocking it left KSP's clock rate at 0 after a scene load, so the clock only
            // moved when LMP snapped it forward, and each snap put the ship on rails and back (jolts, orbit drift).
            if (requested == Level) return true;

            if (WarpToActive)
            {
                LunaLog.Log("[LMP]: [Coop] Warp-to cancelled: warp changed by hand");
                _warpToUT = double.NaN;
            }

            SendRequest(requested);
            return false;
        }

        public void RequestStop()
        {
            SendRequest(WarpLevel.Normal);
        }

        #region Warp to a time (warp to morning, warp to a maneuver node...)

        // KSP's own TimeWarp.WarpTo ramps the rate locally and at the end sets the clock back to the exact time, which
        // the shared clock can't follow, and every rate change here is a round trip to the server (at 100,000x a
        // 0.1 s delay is almost 3 hours). Instead: ask the server for the fastest rate that still leaves a margin
        // of real seconds before the target, and step down as it gets close, so a late step never overshoots.
        private double _warpToUT = double.NaN;
        private int _warpToSentIndex = -1;
        private ScreenMessage _warpToMessage;
        private float _warpToMessageTime;

        public bool WarpToActive => !double.IsNaN(_warpToUT);

        /// <summary>Called instead of TimeWarp.WarpTo while the clock is shared.</summary>
        public void StartWarpTo(double ut)
        {
            var remaining = ut - Planetarium.GetUniversalTime();
            if (remaining <= 1) return;
            _warpToUT = ut;
            _warpToSentIndex = -1;
            LunaLog.Log($"[LMP]: [Coop] Warp-to: {KSPUtil.PrintTime(remaining, 3, false)} ahead (UT {ut:F0})");
            UpdateWarpTo();
        }

        /// <summary>Called instead of TimeWarp.CancelAutoWarp: true if a warp-to was running and is now stopped.</summary>
        public bool CancelWarpTo()
        {
            if (!WarpToActive) return false;
            _warpToUT = double.NaN;
            if (_warpToMessage != null) _warpToMessage.duration = 0;
            if (!Level.IsNormal) SendRequest(WarpLevel.Normal);
            LunaLog.Log("[LMP]: [Coop] Warp-to cancelled");
            return true;
        }

        private void UpdateWarpTo()
        {
            if (!WarpToActive) return;
            if (TimeWarp.fetch == null || !HighLogic.LoadedSceneIsGame)
            {
                _warpToUT = double.NaN;
                return;
            }

            var remaining = _warpToUT - Planetarium.GetUniversalTime();
            var margin = 1.0 + 2 * NetworkStatistics.PingSec; // real seconds left at the chosen rate
            var rates = TimeWarp.fetch.warpRates;
            var max = Math.Min(rates.Length - 1, LocalMaxRails);
            var index = 0;
            for (var i = max; i > 0; i--)
            {
                if (remaining / rates[i] >= margin)
                {
                    index = i;
                    break;
                }
            }

            if (index == 0)
            {
                // A few seconds of game time left: carry on at 1x.
                _warpToUT = double.NaN;
                if (_warpToMessage != null) _warpToMessage.duration = 0;
                if (!Level.IsNormal) SendRequest(WarpLevel.Normal);
                LunaLog.Log($"[LMP]: [Coop] Warp-to done, {remaining:F1} s of game time to go at 1x");
                return;
            }

            if (index != _warpToSentIndex)
            {
                _warpToSentIndex = index;
                SendRequest(WarpLevel.Rails(index));
            }

            // KSP draws a screen message's text once, so post a fresh one each second.
            if (Time.realtimeSinceStartup - _warpToMessageTime >= 1f)
            {
                _warpToMessageTime = Time.realtimeSinceStartup;
                if (_warpToMessage != null) _warpToMessage.duration = 0;
                _warpToMessage = LunaScreenMsg.PostScreenMessage($"Warping ahead: {KSPUtil.PrintTime(remaining, 3, false)} to go", 1.5f, ScreenMessageStyle.LOWER_CENTER);
            }
        }

        #endregion

        private WarpLevel _lastRequest = WarpLevel.Normal;
        private float _lastRequestTime = -10f;

        private void SendRequest(WarpLevel level)
        {
            // KSP can ask for the same rate every frame (its own altitude limits); one request per half second is plenty.
            if (level == _lastRequest && Time.realtimeSinceStartup - _lastRequestTime < 0.5f) return;
            _lastRequest = level;
            _lastRequestTime = Time.realtimeSinceStartup;
            LunaLog.Log($"[LMP]: [Coop] Asking the server for shared warp {level}");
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
                // Not in a scene with warp yet (joining while the others warp): use the shared clock's rate.
                var rate = TimeWarp.fetch == null ? Clock.Rate
                    : Level.Physics ? TimeWarp.fetch.physicsWarpRates[Math.Min(Level.Index, TimeWarp.fetch.physicsWarpRates.Length - 1)]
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
