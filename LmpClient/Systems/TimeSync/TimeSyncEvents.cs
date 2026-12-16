using LmpClient.Base;
using System;

namespace LmpClient.Systems.TimeSync
{
    public class TimeSyncEvents : SubSystem<TimeSyncSystem>
    {
        /// <summary>
        /// When start to spectate force a sync with server
        /// </summary>
        public void OnStartSpectating()
        {
            // LunaCoop: with one shared clock everyone is already on the same time, and the regular gentle correction
            // keeps it there. Jumping the clock by a few tens of milliseconds the moment the controls pass to the other
            // player would make the ship skip several metres along its path.
            if (Warp.SharedWarpController.Active && System.Enabled && Math.Abs(TimeSyncSystem.CurrentErrorSec) < 1)
                return;
            System.ForceTimeSync();
        }
    }
}
