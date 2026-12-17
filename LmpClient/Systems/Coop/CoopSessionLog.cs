using LmpClient.Systems.SettingsSys;
using LmpClient.Utilities;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// Session log for finding bugs after a real game: one folder per KSP run under GameData/LunaMultiplayer/Logs,
    /// kept across restarts (KSP.log is overwritten on every start). It holds:
    /// <list type="bullet">
    /// <item>events.log: every LMP / co-op log line and every error or exception (with its stack), stamped with the
    /// UTC clock (the two players' logs line up even across time zones) and the game time;</item>
    /// <item>status.log: a snapshot every 2 s (scene, network and uplink, game time and warp, the vessel flown and who
    /// controls it, every loaded vessel, each replica's delay and lag), the same text as the test harness's status;</item>
    /// <item>track.csv: 5 times a second in flight, the position of every loaded vessel and whether it is replayed
    /// (the same columns as the harness's coop-track.csv), so both players' tracks can be compared afterwards.</item>
    /// </list>
    /// On by default ("Co-op session log" in Options); the newest <see cref="KeepSessions"/> folders are kept.
    /// </summary>
    public static class CoopSessionLog
    {
        public const int KeepSessions = 10;
        private const float StatusEvery = 2f;
        private const double TrackEvery = 0.2;

        private static readonly ConcurrentQueue<string> Pending = new ConcurrentQueue<string>();
        private static StreamWriter _events;
        private static StreamWriter _status;
        private static StreamWriter _track;
        private static bool _hooked;
        private static float _lastStatus = -100f;
        private static float _lastFlush;
        private static double _lastTrackUt;
        private static volatile string _ut = "-";

        public static string Folder { get; private set; }

        public static bool On => SettingsSystem.CurrentSettings?.CoopSessionLog ?? false;

        private static string LogsDir => CommonUtil.CombinePaths(MainSystem.KspPath, "GameData", "LunaMultiplayer", "Logs");

        /// <summary>Call from the Unity thread a few times a second. (LMP keys routines by method name: keep it unique.)</summary>
        public static void SessionTick()
        {
            if (string.IsNullOrEmpty(MainSystem.KspPath)) return;
            if (!On)
            {
                if (_events != null) Close("turned off in Options");
                return;
            }

            try
            {
                if (_events == null) Open();
                if (HighLogic.LoadedSceneIsGame || HighLogic.LoadedScene == GameScenes.TRACKSTATION)
                    _ut = Planetarium.GetUniversalTime().ToString("F2", CultureInfo.InvariantCulture);
                else
                    _ut = "-";

                while (Pending.TryDequeue(out var line))
                    _events.WriteLine(line);

                if (Time.realtimeSinceStartup - _lastStatus >= StatusEvery)
                {
                    _lastStatus = Time.realtimeSinceStartup;
                    _status.WriteLine($"==== {Stamp()} ut={_ut}");
                    _status.Write(CoopDev.CoopDevSystem.StatusText());
                }

                if (Time.realtimeSinceStartup - _lastFlush >= 1f)
                {
                    _lastFlush = Time.realtimeSinceStartup;
                    _events.Flush();
                    _status.Flush();
                    _track.Flush();
                }
            }
            catch (Exception e)
            {
                // Never break the game over a log file: stop logging for this run.
                Debug.LogWarning($"[Coop] Session log stopped: {e.Message}");
                Close("error");
                SettingsSystem.CurrentSettings.CoopSessionLog = false;
            }
        }

        /// <summary>Call from LateUpdate: positions of the loaded vessels, a few times a second, in flight.</summary>
        public static void SessionTrack()
        {
            if (_track == null || !HighLogic.LoadedSceneIsFlight) return;
            var ut = Planetarium.GetUniversalTime();
            if (ut - _lastTrackUt < TrackEvery && ut >= _lastTrackUt) return;
            _lastTrackUt = ut;
            try
            {
                foreach (var v in FlightGlobals.VesselsLoaded)
                {
                    if (v == null || v.mainBody == null) continue;
                    _track.WriteLine(CoopDev.CoopDevSystem.TrackRow(v, ut));
                }
            }
            catch (Exception e)
            {
                Pending.Enqueue($"{Stamp()} ut={_ut} [ERR] track row failed: {e.Message}");
            }
        }

        private static void Open()
        {
            Directory.CreateDirectory(LogsDir);
            Prune();
            Folder = Path.Combine(LogsDir, $"Session-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}");
            Directory.CreateDirectory(Folder);
            _events = new StreamWriter(Path.Combine(Folder, "events.log"), true);
            _status = new StreamWriter(Path.Combine(Folder, "status.log"), true);
            _track = new StreamWriter(Path.Combine(Folder, "track.csv"), true);
            _track.WriteLine(CoopDev.CoopDevSystem.TrackHeader);

            var dll = typeof(CoopSessionLog).Assembly.Location;
            _events.WriteLine($"{Stamp()} LunaCoop session log. Player {SettingsSystem.CurrentSettings.PlayerName}, " +
                              $"KSP {Versioning.version_major}.{Versioning.version_minor}.{Versioning.Revision}, {SystemInfo.operatingSystem}, " +
                              $"client built {(File.Exists(dll) ? File.GetLastWriteTimeUtc(dll).ToString("yyyy-MM-dd HH:mm") + "Z" : "?")}, " +
                              $"MTU setting {SettingsSystem.CurrentSettings.Mtu}, local time is UTC{UtcOffset()}");

            if (!_hooked)
            {
                Application.logMessageReceivedThreaded += OnUnityLog;
                _hooked = true;
            }
            Debug.Log($"[Coop] Session log: {Folder}");
        }

        private static void Close(string why)
        {
            try
            {
                _events?.WriteLine($"{Stamp()} session log closed ({why})");
                _events?.Dispose();
                _status?.Dispose();
                _track?.Dispose();
            }
            catch (Exception)
            {
                // ignored
            }
            _events = _status = _track = null;
        }

        /// <summary>Keeps the newest sessions (one is about to be added).</summary>
        private static void Prune()
        {
            var old = new DirectoryInfo(LogsDir).GetDirectories("Session-*")
                .OrderByDescending(d => d.Name).Skip(KeepSessions - 1).ToList();
            foreach (var d in old)
            {
                try { d.Delete(true); }
                catch (Exception) { /* in use or read-only: leave it */ }
            }
        }

        private static string UtcOffset()
        {
            var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
            return (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm");
        }

        private static string Stamp() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z";

        /// <summary>Any thread. Keeps LMP and co-op lines, and every error, warning about it, or exception.</summary>
        private static void OnUnityLog(string text, string stack, LogType type)
        {
            if (_events == null || text == null) return;
            string tag;
            switch (type)
            {
                case LogType.Exception: tag = "EXC"; break;
                case LogType.Error: case LogType.Assert: tag = "ERR"; break;
                case LogType.Warning:
                    if (!IsOurs(text)) return;
                    tag = "WRN"; break;
                default:
                    if (!IsOurs(text)) return;
                    tag = "LOG"; break;
            }
            var line = $"{Stamp()} ut={_ut} [{tag}] {text}";
            if (type == LogType.Exception && !string.IsNullOrEmpty(stack))
                line += "\n    " + stack.Trim().Replace("\n", "\n    ");
            Pending.Enqueue(line);
        }

        private static bool IsOurs(string text) => text.Contains("[LMP") || text.Contains("[Coop") || text.Contains("[Luna");
    }
}
