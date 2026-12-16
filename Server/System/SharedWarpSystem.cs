using LmpCommon.Coop;
using LmpCommon.Enums;
using LmpCommon.Message.Data.Warp;
using LmpCommon.Message.Server;
using LmpCommon.Time;
using Server.Client;
using Server.Context;
using Server.Log;
using Server.Server;
using Server.Settings.Structures;
using System.Collections.Concurrent;
using System.Linq;

namespace Server.System
{
    /// <summary>
    /// LunaCoop: server authority for the shared clock (WarpMode = Shared).
    /// Every player stays in the one canonical subspace; any player can request a warp level and
    /// the server applies the request clamped to the lowest limit any connected player reports.
    /// </summary>
    public static class SharedWarpSystem
    {
        private static readonly object Lock = new object();
        private static readonly WarpArbiter Arbiter = new WarpArbiter();
        private static readonly ConcurrentDictionary<string, string> LimitReasons = new ConcurrentDictionary<string, string>();
        private static SharedClock _clock;

        // Stock KSP warp tables (TimeWarp.warpRates / physicsWarpRates).
        private static readonly float[] RailsRates = { 1f, 5f, 10f, 50f, 100f, 1000f, 10000f, 100000f };
        private static readonly float[] PhysicsRates = { 1f, 2f, 3f, 4f };

        public static bool Enabled => WarpSettings.SettingsStore.WarpMode == WarpMode.Shared;

        public static double ServerClockSec => (LunaNetworkTime.UtcNow - TimeContext.StartTime).TotalSeconds;

        private static Subspace Canonical => WarpContext.LatestSubspace;

        private static SharedClock Clock
        {
            get
            {
                if (_clock == null)
                    _clock = new SharedClock(Canonical.Time);
                return _clock;
            }
        }

        public static void HandleRequest(ClientStructure client, WarpSharedRequestMsgData message)
        {
            if (!Enabled || message.PlayerName != client.PlayerName) return;
            lock (Lock)
            {
                var level = message.Physics ? WarpLevel.PhysicsWarp(message.Index) : WarpLevel.Rails(message.Index);
                Arbiter.Request(client.PlayerName, level);
                LunaLog.Debug($"[Coop] {client.PlayerName} requested warp {level}");
                ApplyIfChanged(force: true);
            }
        }

        public static void HandleLimits(ClientStructure client, WarpSharedLimitsMsgData message)
        {
            if (!Enabled || message.PlayerName != client.PlayerName) return;
            lock (Lock)
            {
                Arbiter.SetPlayerLimits(client.PlayerName, message.MaxRails, message.MaxPhysics);
                LimitReasons[client.PlayerName] = message.Reason ?? string.Empty;
                ApplyIfChanged(force: false);
            }
        }

        /// <summary>Called after a client finished syncing subspaces: give it the current shared state.</summary>
        public static void SendStateTo(ClientStructure client)
        {
            if (!Enabled) return;
            lock (Lock)
            {
                MessageQueuer.SendToClient<WarpSrvMsg>(client, BuildState());
            }
        }

        public static void PlayerLeft(ClientStructure client)
        {
            if (!Enabled || string.IsNullOrEmpty(client.PlayerName)) return;
            lock (Lock)
            {
                Arbiter.RemovePlayer(client.PlayerName);
                LimitReasons.TryRemove(client.PlayerName, out _);
                // Nobody left: stop warping so the universe doesn't run away while empty.
                var anyoneLeft = false;
                foreach (var _ in Arbiter.Players) { anyoneLeft = true; break; }
                if (!anyoneLeft) Arbiter.Request("Server", WarpLevel.Normal);
                ApplyIfChanged(force: false);
            }
        }

        /// <summary>Current shared game time (KSP universal time).</summary>
        public static double CurrentGameTime
        {
            get
            {
                lock (Lock)
                {
                    return Clock.GameTimeAt(ServerClockSec);
                }
            }
        }

        /// <summary>
        /// Sets the shared clock to <paramref name="gameTime"/> at normal speed (loading a shared save). Called while
        /// nobody is connected; players get the new clock when they join again.
        /// </summary>
        public static void ResetTo(double gameTime)
        {
            lock (Lock)
            {
                foreach (var player in Arbiter.Players.ToArray()) Arbiter.RemovePlayer(player);
                Arbiter.Request("Server", WarpLevel.Normal);
                Arbiter.Recompute();
                var offset = gameTime - ServerClockSec;
                _clock = new SharedClock(offset);
                _clock.SetRate(1f, ServerClockSec);
                Canonical.Time = _clock.BaseOffset;
                LunaLog.Normal($"[Coop] Shared clock set to {gameTime:F1}");
            }
        }

        /// <summary>Keeps the canonical subspace offset current while warping so backups and new players see the right time.</summary>
        public static void PersistOffset()
        {
            if (!Enabled || _clock == null) return;
            lock (Lock)
            {
                Canonical.Time = Clock.OffsetAt(ServerClockSec);
            }
        }

        private static void ApplyIfChanged(bool force)
        {
            var changed = Arbiter.Recompute();
            if (!changed && !force) return;

            var effective = Arbiter.Effective;
            var rate = RateOf(effective);
            var now = ServerClockSec;
            if (Clock.Rate != rate || changed)
            {
                Clock.SetRate(rate, now);
                Canonical.Time = Clock.BaseOffset;
            }

            LunaLog.Debug($"[Coop] Shared warp now {effective} (x{rate}), requested by {Arbiter.RequestedBy}, limited by {Arbiter.LimitingPlayer ?? "nobody"}");
            MessageQueuer.SendToAllClients<WarpSrvMsg>(BuildState());
        }

        private static WarpSharedStateMsgData BuildState()
        {
            var effective = Arbiter.Effective;
            var msgData = ServerContext.ServerMessageFactory.CreateNewMessageData<WarpSharedStateMsgData>();
            msgData.Physics = effective.Physics;
            msgData.Index = effective.Index;
            msgData.Rate = Clock.Rate;
            msgData.BaseOffset = Clock.BaseOffset;
            msgData.AnchorServerClock = Clock.AnchorServerClock;
            msgData.SubspaceId = Canonical.Id;
            msgData.RequestedBy = Arbiter.RequestedBy ?? string.Empty;
            msgData.LimitingPlayer = Arbiter.LimitingPlayer ?? string.Empty;
            msgData.LimitReason = Arbiter.LimitingPlayer != null && LimitReasons.TryGetValue(Arbiter.LimitingPlayer, out var reason) ? reason : string.Empty;
            return msgData;
        }

        private static float RateOf(WarpLevel level)
        {
            if (level.IsNormal) return 1f;
            var table = level.Physics ? PhysicsRates : RailsRates;
            var i = level.Index < table.Length ? level.Index : table.Length - 1;
            return table[i];
        }
    }
}
