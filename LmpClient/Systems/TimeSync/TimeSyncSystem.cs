using LmpClient.Base;
using LmpClient.Events;
using LmpClient.Extensions;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.Warp;
using LmpCommon.Time;
using System;
using UniLinq;
using UnityEngine;
using UnityEngine.Profiling;

namespace LmpClient.Systems.TimeSync
{
    /// <inheritdoc />
    /// <summary>
    /// This system syncs the game time with the UTC time.
    /// Your game time may shift, for example when you computer hangs or there are lots of vessels etc.
    /// Those "micro hangs" should be corrected so all the players are in the same time as the UTC
    /// </summary>
    public class TimeSyncSystem : System<TimeSyncSystem>
    {
        #region Fields & properties

        #region Public

        public TimeSyncEvents TimerSyncEvents { get; } = new TimeSyncEvents();

        public static long ServerStartTime { get; set; }

        private static double _universalTime;

        /// <summary>
        /// Thread safe way of accessing Planetarium.GetUniversalTime()
        /// </summary>
        public static double UniversalTime
        {
            get => MainSystem.IsUnityThread ? Planetarium.GetUniversalTime() : _universalTime;
            private set => _universalTime = value;
        }

        /// <summary>
        /// Gets the server clock in seconds.
        /// </summary>
        public static double ServerClockSec => TimeUtil.TicksToSeconds(LunaNetworkTime.UtcNow.Ticks - ServerStartTime);

        /// <summary>
        /// Gets the current time error between the server time and the game time
        /// </summary>
        public static double CurrentErrorSec => UniversalTime - WarpSystem.Singleton.CurrentSubspaceTime;

        /// <summary>
        /// LunaCoop: the error the shared clock should correct: <see cref="CurrentErrorSec"/> without the part that only
        /// comes from KSP easing the warp rate (see <see cref="SharedWarpController.RampLagSec"/>).
        /// </summary>
        public static double SharedErrorSec => CurrentErrorSec + WarpSystem.Singleton.Shared.RampLagSec;

        #endregion

        #region Constants

        /// <summary>
        /// If the time between UTC and game is greater than this, the game time will be fixed using the phisics clock (makes game go faster/slower)
        /// </summary>
        private const int MinPhysicsClockMsError = 25;
        /// <summary>
        /// Minimum speed that the game can go
        /// </summary>
        private const float MinPhysicsClockRate = 0.85f;
        /// <summary>
        /// Max speed that the game can go. If you put this number too high the game will lag a lot.
        /// </summary>
        private const float MaxPhysicsClockRate = 1.20f;
        /// <summary>
        /// Limit at which we won't fix the time with the GAME timescale
        /// </summary>
        private const int MaxPhysicsClockMsError = 3500;

        /// <summary>LunaCoop: with a shared clock, errors beyond this are corrected with a jump rather than by skewing.</summary>
        private const int SharedMaxSkewMsError = 500;

        #endregion

        #region Private

        private static bool CurrentlyWarping => WarpSystem.Singleton.CurrentSubspace == -1;

        private static bool CanSyncTime
        {
            get
            {
                switch (HighLogic.LoadedScene)
                {
                    case GameScenes.TRACKSTATION:
                    case GameScenes.FLIGHT:
                    case GameScenes.SPACECENTER:
                    case GameScenes.EDITOR:
                        return true;
                    default:
                        return false;
                }
            }
        }

        #endregion

        #endregion

        #region Base overrides

        public override string SystemName { get; } = nameof(TimeSyncSystem);

        protected override void OnEnabled()
        {
            base.OnEnabled();

            //Refresh it at TimingManager.TimingStage.Precalc so it's updated JUST after KSP updates it's time
            TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Precalc, UpdateUniversalTime);

            //Uncomment to check if the TimingManager.TimingStage.Precalc is the correct time. All the operations should give "0"
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, ()=> LunaLog.Log($"ObscenelyEarly {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Early, () => LunaLog.Log($"Early {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Precalc, () => LunaLog.Log($"Precalc {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Earlyish, () => LunaLog.Log($"Earlyish {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Normal, () => LunaLog.Log($"Normal {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.FashionablyLate, () => LunaLog.Log($"FashionablyLate {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.FlightIntegrator, () => LunaLog.Log($"FlightIntegrator {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Late, () => LunaLog.Log($"Late {Planetarium.GetUniversalTime() - UniversalTime}"));
            //TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, () => LunaLog.Log($"BetterLateThanNever {Planetarium.GetUniversalTime() - UniversalTime}"));

            TimingManager.FixedUpdateAdd(TimingManager.TimingStage.Precalc, CheckGameTime);

            SpectateEvent.onStartSpectating.Add(TimerSyncEvents.OnStartSpectating);
        }

        protected override void OnDisabled()
        {
            base.OnDisabled();
            TimingManager.FixedUpdateRemove(TimingManager.TimingStage.Precalc, UpdateUniversalTime);
            TimingManager.FixedUpdateRemove(TimingManager.TimingStage.Precalc, CheckGameTime);

            SpectateEvent.onStartSpectating.Remove(TimerSyncEvents.OnStartSpectating);
            ServerStartTime = 0;
        }

        #endregion

        #region Update methods

        /// <summary>
        /// Routine that checks our time against the server time and adjust it if needed.
        /// We only adjust the GAME time. And we will only do if the time error is between <see cref="MinPhysicsClockMsError"/> and <see cref="MaxPhysicsClockMsError"/>
        /// We cannot do it with more than <see cref="MaxPhysicsClockMsError"/> as then we would need a lot of time to catch up with the time error.
        /// For greater errors we just fix the time with the StepClock
        /// </summary>
        private void CheckGameTime()
        {
            Profiler.BeginSample(nameof(CheckGameTime));

            //LunaCoop: also when the shared warp has started but KSP has not begun easing into it yet.
            if (Enabled && SharedWarpController.Active && CanSyncTime && TimeWarp.fetch != null &&
                (Math.Abs(TimeWarp.CurrentRate - 1f) > 0.01f || !WarpSystem.Singleton.Shared.Level.IsNormal))
            {
                //LunaCoop: while the shared warp runs, KSP advances time itself. Only correct real drift,
                //never touch Time.timeScale (physics warp uses it).
                if (WarpSystem.Singleton.Shared.ClockLoaded)
                {
                    var errorSec = SharedErrorSec;
                    var tolerance = Math.Max(1d, 0.1d * TimeWarp.CurrentRate);
                    if (Math.Abs(errorSec) > tolerance)
                        SetGameTime(WarpSystem.Singleton.CurrentSubspaceTime);
                }
            }
            else if (Enabled && !CurrentlyWarping && CanSyncTime && !WarpSystem.Singleton.WaitingSubspaceIdFromServer)
            {
                var targetTime = WarpSystem.Singleton.CurrentSubspaceTime;
                var errorSec = SharedWarpController.Active ? SharedErrorSec : CurrentErrorSec;
                var currentError = TimeUtil.SecondsToMilliseconds(errorSec);

                if (Math.Abs(currentError) < MinPhysicsClockMsError)
                {
                    Time.timeScale = 1;
                }
                if (SharedWarpController.Active && Math.Abs(currentError) > SharedMaxSkewMsError && Math.Abs(currentError) < MaxPhysicsClockMsError
                    && !SimulatingOwnVesselInPhysics())
                {
                    //LunaCoop: after a stall (loading a vessel, a hitch) get back on the shared clock at once instead of
                    //running the game fast for seconds. Not while this game flies a vessel in physics: a vessel does
                    //not move during a clock jump, so its stream would show it stopping; catching up by running
                    //slightly fast keeps its flight continuous for the other player.
                    LunaLog.Log($"[LMP] Shared time: rejoining the shared clock (was {currentError:F0} ms off)");
                    SetGameTime(targetTime);
                }
                else if (Math.Abs(currentError) > MinPhysicsClockMsError && Math.Abs(currentError) < MaxPhysicsClockMsError)
                {
                    //Time error is not so big so we can fix it adjusting the physics time
                    SkewClock(errorSec);
                }
                else if (Math.Abs(currentError) > MaxPhysicsClockMsError)
                {
                    LunaLog.LogWarning($"[LMP] Adjusted time from: {UniversalTime} to: {targetTime} due to error: {currentError}");
                    SetGameTime(targetTime);
                }
            }

            Profiler.EndSample();
        }

        #endregion

        #region FixedUpdateMethods

        /// <summary>
        /// Updates the UniversalTime with the game time on every fixed update
        /// </summary>
        private static void UpdateUniversalTime()
        {
            UniversalTime = Planetarium.GetUniversalTime();
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Forces a time sync against the server time
        /// </summary>
        public void ForceTimeSync()
        {
            if (Enabled && !CurrentlyWarping && CanSyncTime && !WarpSystem.Singleton.WaitingSubspaceIdFromServer)
            {
                var targetTime = WarpSystem.Singleton.CurrentSubspaceTime;
                LunaLog.LogWarning($"FORCING a time sync from: {UniversalTime} to: {targetTime}. Error: {TimeUtil.SecondsToMilliseconds(CurrentErrorSec)}");
                SetGameTime(targetTime);
            }
        }


        /// <summary>
        /// Call this method to set a new time using the planetarium
        /// </summary>
        public void SetGameTime(double targetTick)
        {
            if (double.IsNaN(targetTick) || double.IsInfinity(targetTick) || targetTick < 0)
            {
                LunaLog.LogWarning($"[LMP]: Ignoring invalid game-time sync target {targetTick} — value is non-finite or negative. This indicates a server time-difference calculation error.");
                return;
            }

            if (HighLogic.LoadedSceneIsFlight)
            {
                //As we are syncing to a new game time, we must advance all the ship positions and put them in the correct orbit "epoch"
                var vesselsToUpdate = LockSystem.LockQuery.GetAllUnloadedUpdateLocks(SettingsSystem.CurrentSettings.PlayerName)
                    .Select(l => FlightGlobals.FindVessel(l.VesselId))
                    .Where(v => v != null);

                foreach (var vessel in vesselsToUpdate)
                {
                    vessel.AdvanceShipPosition(targetTick);
                }
            }

            Planetarium.SetUniversalTime(targetTick);
            if (SharedWarpController.Active) WarpSystem.Singleton.Shared.ResetRampLag();
        }

        #endregion

        #region Private methods

        /// <summary>
        /// Here we adjust the GAME timescale and make the game goes faster or slower
        /// </summary>
        /// <summary>True if this game is simulating (not replaying) an unpacked vessel it flies (or is handing over).</summary>
        private static bool SimulatingOwnVesselInPhysics()
        {
            if (!HighLogic.LoadedSceneIsFlight) return false;
            var me = SettingsSystem.CurrentSettings.PlayerName;
            foreach (var v in FlightGlobals.VesselsLoaded)
            {
                if (v == null || v.packed) continue;
                // Flying it, or still flying it while the other player's stream takes over after a hand-over.
                if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(v.id, me) && !Coop.CoopReplicaSystem.Singleton.InHandover(v.id)) continue;
                if (Coop.CoopReplicaSystem.Singleton.IsDriving(v.id)) continue;
                return true;
            }
            return false;
        }

        private static void SkewClock(double errorSec)
        {
            var timeWarpRate = (float)Math.Pow(2, -errorSec);

            //Set the physics warp rate between the max and min allowed
            Time.timeScale = Mathf.Clamp(timeWarpRate, MinPhysicsClockRate, MaxPhysicsClockRate);
        }

        #endregion
    }
}
