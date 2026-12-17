using LmpClient.Network;
using LmpCommon.Enums;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// Notices when this game's own updates stop reaching the server. Lidgren delivers each reliable channel in
    /// order, so one message that never gets through (a large ship upload on a link that drops big packets, for
    /// example) silently holds back everything sent after it: the others stop seeing your ships while you still see
    /// theirs. This makes that visible on screen and in KSP.log instead.
    /// </summary>
    public static class CoopLinkWatch
    {
        /// <summary>A reliable message sent this many times without an answer counts as stuck...</summary>
        public const int StuckSends = 30;

        /// <summary>...when that lasts this many one-second checks in a row (a short server pause is not enough).</summary>
        public const int StuckChecks = 5;

        /// <summary>Shown in the co-op window while uploads are stuck; null otherwise.</summary>
        public static string Warning { get; private set; }

        /// <summary>For the harness status file: ok, slow (resending a lot) or stuck.</summary>
        public static string State { get; private set; } = "ok";

        /// <summary>The packet size the connection uses now (it starts small and grows while packets get through).</summary>
        public static int Mtu { get; private set; }

        private static float _nextCheck;
        private static float _nextLog;
        private static int _badChecks;

        public static void Tick()
        {
            var now = Time.realtimeSinceStartup;
            if (now < _nextCheck) return;
            _nextCheck = now + 1f;

            var conn = NetworkMain.ClientConnection?.ServerConnection;
            if (conn == null || MainSystem.NetworkState < ClientState.Connected)
            {
                Clear();
                return;
            }

            if (conn.CurrentMTU != Mtu)
            {
                Mtu = conn.CurrentMTU;
                LunaLog.Log($"[Coop] Packet size (MTU) now {Mtu}.");
            }

            var sends = conn.GetMostReliableSends();
            _badChecks = sends >= StuckSends ? _badChecks + 1 : 0;
            if (_badChecks < StuckChecks)
            {
                if (Warning != null) LunaLog.Log("[Coop] Uploads are reaching the server again.");
                Warning = null;
                State = sends >= StuckSends ? "slow" : "ok";
                return;
            }

            State = "stuck";
            if (Warning == null || now >= _nextLog)
            {
                _nextLog = now + 30f;
                LunaLog.LogWarning($"[Coop] Uploads are stuck: a message has been sent {sends} times without reaching the server. " +
                                   $"packet size (MTU) {conn.CurrentMTU}, ping {Mathf.RoundToInt(conn.AverageRoundtripTime * 1000)} ms.");
                if (Warning == null)
                    LunaScreenMsg.PostScreenMessage("LunaCoop: your updates aren't reaching the server, so the others can't see your ships. " +
                                                    "Reconnecting usually helps; if not, lower the MTU in Settings.", 15f, ScreenMessageStyle.UPPER_CENTER, Color.red);
            }
            Warning = $"Your updates aren't reaching the server (MTU {conn.CurrentMTU}). The others can't see your ships. " +
                      "Reconnecting usually helps; if not, lower the MTU in Settings.";
        }

        private static void Clear()
        {
            Warning = null;
            State = "ok";
            _badChecks = 0;
            Mtu = 0;
        }
    }
}
