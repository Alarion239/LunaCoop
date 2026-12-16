using System;
using System.Collections.Generic;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// In co-op you can see the other player's vessels at the launch site, so a new launch must not be spawned into
    /// them (LMP relied on hiding them inside the safety bubble instead).
    /// </summary>
    public static class CoopLaunchSite
    {
        /// <summary>Horizontal distance from a launch site's spawn point within which a vessel blocks a launch.</summary>
        public const double ClearRadius = 40;
        /// <summary>Only vessels below this height above the spawn point count (not aircraft passing over it).</summary>
        public const double ClearHeight = 60;

        public struct SiteVessel
        {
            public Guid Id;
            public string Name;
            /// <summary>Player controlling it (control lock, else update lock), or null.</summary>
            public string Owner;
        }

        /// <summary>
        /// Name of another player's vessel standing at <paramref name="siteName"/> (with the player), or null if
        /// the site is free of other players' vessels.
        /// </summary>
        public static string OtherPlayersVesselAt(string siteName)
        {
            var me = SettingsSystem.CurrentSettings.PlayerName;
            foreach (var v in VesselsAt(siteName))
                if (!string.IsNullOrEmpty(v.Owner) && v.Owner != me)
                    return $"{v.Owner}'s {v.Name}";
            return null;
        }

        /// <summary>Vessels (not flags or asteroids) standing at the launch site's spawn points.</summary>
        public static List<SiteVessel> VesselsAt(string siteName)
        {
            var result = new List<SiteVessel>();
            var points = SpawnPoints(siteName);
            if (points.Count == 0) return result;
            var seen = new HashSet<Guid>();

            foreach (var v in FlightGlobals.Vessels)
            {
                if (v == null || !seen.Add(v.id)) continue;
                Check(v.id, v.vesselName, v.vesselType, v.mainBody, v.latitude, v.longitude, v.altitude, points, result);
            }

            var protos = HighLogic.CurrentGame?.flightState?.protoVessels;
            if (protos == null) return result;
            foreach (var pv in protos)
            {
                if (pv == null || !seen.Add(pv.vesselID)) continue;
                var bodyIndex = pv.orbitSnapShot?.ReferenceBodyIndex ?? -1;
                if (bodyIndex < 0 || bodyIndex >= FlightGlobals.Bodies.Count) continue;
                Check(pv.vesselID, pv.vesselName, pv.vesselType, FlightGlobals.Bodies[bodyIndex], pv.latitude,
                    pv.longitude, pv.altitude, points, result);
            }
            return result;
        }

        private static void Check(Guid id, string name, VesselType type, CelestialBody body, double lat, double lon,
            double alt, List<Point> points, List<SiteVessel> result)
        {
            if (body == null || type == VesselType.Flag || type == VesselType.SpaceObject || type == VesselType.Unknown) return;
            var pos = body.GetWorldSurfacePosition(lat, lon, 0);
            foreach (var p in points)
            {
                if (p.Body != body) continue;
                if (alt > p.Altitude + ClearHeight) continue;
                if (Vector3d.Distance(pos, p.Body.GetWorldSurfacePosition(p.Latitude, p.Longitude, 0)) >= ClearRadius) continue;
                // Debris only belongs to someone while they actually fly it. Wreckage left on the pad (its update lock
                // stays with whoever's game made it) is a leftover, and KSP offers to recover it as usual.
                var owner = LockSystem.LockQuery.GetControlLockOwner(id);
                if (owner == null && type != VesselType.Debris)
                    owner = LockSystem.LockQuery.GetUpdateLockOwner(id);
                result.Add(new SiteVessel { Id = id, Name = name, Owner = owner });
                return;
            }
        }

        private struct Point
        {
            public CelestialBody Body;
            public double Latitude;
            public double Longitude;
            public double Altitude;
        }

        private static List<Point> SpawnPoints(string siteName)
        {
            var result = new List<Point>();
            var setup = PSystemSetup.Instance;
            if (setup == null || string.IsNullOrEmpty(siteName)) return result;

            var facility = setup.GetSpaceCenterFacility(siteName);
            if (facility?.spawnPoints != null && facility.hostBody != null)
            {
                foreach (var sp in facility.spawnPoints)
                    if (sp != null)
                        result.Add(new Point { Body = facility.hostBody, Latitude = sp.latitude, Longitude = sp.longitude, Altitude = sp.altitude });
            }

            var site = setup.GetLaunchSite(siteName);
            if (site?.spawnPoints != null && site.Body != null)
            {
                foreach (var sp in site.spawnPoints)
                    if (sp != null)
                        result.Add(new Point { Body = site.Body, Latitude = sp.latitude, Longitude = sp.longitude, Altitude = sp.altitude });
            }
            return result;
        }
    }
}
