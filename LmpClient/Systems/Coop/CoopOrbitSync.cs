using LmpClient.Base;
using LmpClient.Network;
using LmpCommon.Coop;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;

namespace LmpClient.Systems.Coop
{
    /// <summary>
    /// LunaCoop: shares each flown vessel's orbit exactly. The pilot's game sends KSP's orbital elements 10 times a
    /// second; the other game shows that very orbit (line, apoapsis/periapsis, encounters), coasts the vessel along it
    /// while the motion stream pauses or while the vessel is on rails, and continues on it when it takes the controls.
    /// Near escape speed a 0.1 m/s difference moves the apoapsis by thousands of kilometres, so an orbit worked out
    /// again from replayed motion is never close enough.
    /// </summary>
    public static class CoopOrbitSync
    {
        private const float SendInterval = 0.1f;
        /// <summary>Elements older than this (real seconds) are not trusted any more.</summary>
        private const float MaxAge = 3f;

        private struct Elements
        {
            public double GameTime;
            public int BodyIndex;
            public double Inc, E, Sma, Lan, ArgPe, MEp, Epoch;
            public float Received;
        }

        private static readonly ConcurrentQueue<KeyValuePair<Guid, Elements>> Incoming = new ConcurrentQueue<KeyValuePair<Guid, Elements>>();
        private static readonly Dictionary<Guid, Elements> Latest = new Dictionary<Guid, Elements>();
        private static readonly Dictionary<Guid, float> LastSent = new Dictionary<Guid, float>();
        private static readonly Dictionary<Guid, Orbit> Scratch = new Dictionary<Guid, Orbit>();

        public static void Reset()
        {
            while (Incoming.TryDequeue(out _)) { }
            Latest.Clear();
            LastSent.Clear();
            Scratch.Clear();
        }

        #region Network thread

        public static void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (!(msg.Data is VesselCoopOrbitMsgData d)) return;
                Incoming.Enqueue(new KeyValuePair<Guid, Elements>(d.VesselId, new Elements
                {
                    GameTime = d.GameTime,
                    BodyIndex = d.BodyIndex,
                    Inc = d.Inclination,
                    E = d.Eccentricity,
                    Sma = d.SemiMajorAxis,
                    Lan = d.Lan,
                    ArgPe = d.ArgumentOfPeriapsis,
                    MEp = d.MeanAnomalyAtEpoch,
                    Epoch = d.Epoch
                }));
            }
            finally
            {
                msg.Recycle();
            }
        }

        #endregion

        #region Send

        /// <summary>Sends the orbit of a vessel this game flies, at most 10 times a second (on rails too).</summary>
        public static void SendIfDue(Vessel v, double now)
        {
            if (v == null || v.orbit == null || v.mainBody == null || !InSpace(v)) return;
            var real = Time.realtimeSinceStartup;
            if (LastSent.TryGetValue(v.id, out var last) && real - last < SendInterval) return;
            var o = v.orbit;
            if (double.IsNaN(o.semiMajorAxis) || double.IsNaN(o.meanAnomalyAtEpoch) || double.IsNaN(o.eccentricity)) return;
            LastSent[v.id] = real;

            var data = SystemBase.MessageFactory.CreateNewMessageData<VesselCoopOrbitMsgData>();
            data.VesselId = v.id;
            data.GameTime = now;
            data.BodyIndex = o.referenceBody.flightGlobalsIndex;
            data.Inclination = o.inclination;
            data.Eccentricity = o.eccentricity;
            data.SemiMajorAxis = o.semiMajorAxis;
            data.Lan = o.LAN;
            data.ArgumentOfPeriapsis = o.argumentOfPeriapsis;
            data.MeanAnomalyAtEpoch = o.meanAnomalyAtEpoch;
            data.Epoch = o.epoch;
            NetworkSender.QueueOutgoingMessage(SystemBase.MessageFactory.CreateNew<VesselCliMsg>(data));
        }

        #endregion

        #region Queries (Unity thread)

        /// <summary>True for a vessel whose motion is an orbit (not resting on the ground or the sea).</summary>
        public static bool InSpace(Vessel v) =>
            v.situation != Vessel.Situations.LANDED && v.situation != Vessel.Situations.SPLASHED &&
            v.situation != Vessel.Situations.PRELAUNCH;

        private static void Pump()
        {
            while (Incoming.TryDequeue(out var item))
            {
                var e = item.Value;
                e.Received = Time.realtimeSinceStartup;
                // The stream is unreliable and may arrive out of order: keep the newest.
                if (Latest.TryGetValue(item.Key, out var old) && old.GameTime > e.GameTime) continue;
                Latest[item.Key] = e;
            }
        }

        /// <summary>The pilot's recent orbit of a vessel around <paramref name="body"/>, if there is one.</summary>
        public static bool TryGetOrbit(Guid vesselId, CelestialBody body, out Orbit orbit)
        {
            orbit = null;
            Pump();
            if (body == null || !Latest.TryGetValue(vesselId, out var e)) return false;
            if (Time.realtimeSinceStartup - e.Received > MaxAge) return false;
            if (e.BodyIndex != body.flightGlobalsIndex) return false;
            if (!Scratch.TryGetValue(vesselId, out orbit))
            {
                orbit = new Orbit();
                Scratch[vesselId] = orbit;
            }
            orbit.SetOrbit(e.Inc, e.E, e.Sma, e.Lan, e.ArgPe, e.MEp, e.Epoch, body);
            return true;
        }

        /// <summary>
        /// Gives a replayed, unpacked vessel the pilot's orbit (its line, Ap/Pe and maneuver predictions), without
        /// moving it. False if no recent orbit is known.
        /// </summary>
        public static bool ApplyToVessel(Vessel vessel, CelestialBody body)
        {
            var driver = vessel.orbitDriver;
            if (driver == null || vessel.mainBody != body || !InSpace(vessel)) return false;
            if (!TryGetOrbit(vessel.id, body, out var o)) return false;
            driver.orbit.SetOrbit(o.inclination, o.eccentricity, o.semiMajorAxis, o.LAN, o.argumentOfPeriapsis, o.meanAnomalyAtEpoch, o.epoch, body);
            return true;
        }

        /// <summary>
        /// Puts a vessel this game now flies onto the previous pilot's orbit: compares the orbit KSP works out from
        /// its rigidbodies with the pilot's and corrects the difference. Measuring KSP's own result (not predicting
        /// it) cancels any timing offset of the take-over.
        /// Only the orbit's shape matters (where it goes, the periapsis at an encounter), not being a few metres
        /// further along it: compare with the pilot's orbit at the moment that lines up best along the track, so
        /// the ship is never moved forward or back along its path (tonight that was a visible 28 m jump).
        /// Moves only the parts with their own rigidbody: the small parts without one (solar panels, batteries)
        /// hang on their parent part and move with it; moving them as well threw them off the ship.
        /// Returns false (and changes nothing) when no orbit is known or the difference is too large to be one.
        /// </summary>
        public static bool MatchOrbit(Vessel v, out double posError, out double velError, out double phaseSec)
        {
            posError = velError = phaseSec = double.NaN;
            if (v == null || !v.loaded || v.packed || v.isEVA || v.orbit == null || v.mainBody == null) return false;
            if (!TryGetOrbit(v.id, v.mainBody, out var target)) return false;

            var ut = Planetarium.GetUniversalTime();
            var ownPos = v.orbit.getRelativePositionAtUT(ut);
            var ownVel = v.orbit.getOrbitalVelocityAtUT(ut);
            var speedSq = ownVel.sqrMagnitude;
            if (double.IsNaN(speedSq) || speedSq < 1) return false;
            var phase = -Vector3d.Dot(target.getRelativePositionAtUT(ut) - ownPos, ownVel) / speedSq;
            if (double.IsNaN(phase) || Math.Abs(phase) > 0.5) return false;

            var dPos = (target.getRelativePositionAtUT(ut + phase) - ownPos).xzy;
            var dVel = (target.getOrbitalVelocityAtUT(ut + phase) - ownVel).xzy;
            posError = dPos.magnitude;
            velError = dVel.magnitude;
            phaseSec = phase;
            if (double.IsNaN(posError) || double.IsNaN(velError) || posError > 20 || velError > 0.5) return false;

            var shift = (Vector3)dPos;
            var push = (Vector3)dVel;
            for (var i = 0; i < v.parts.Count; i++)
            {
                var part = v.parts[i];
                if (part == null || part.rb == null) continue;
                if (part.physicalSignificance == Part.PhysicalSignificance.FULL)
                {
                    part.rb.position += shift;
                    part.partTransform.position += shift;
                }
                part.rb.velocity += push;
            }
            return true;
        }

        /// <summary>
        /// Called where KSP works out a loaded vessel's orbit from its rigidbodies: for a vessel this game replays from
        /// another player, use that player's orbit instead. False if not replayed or no recent orbit is known.
        /// </summary>
        public static bool ApplyIfReplayed(Vessel vessel, CelestialBody body)
        {
            if (vessel == null || vessel.packed || !CoopReplicaSystem.CoopActive) return false;
            if (!CoopReplicaSystem.Singleton.IsDriving(vessel.id)) return false;
            return ApplyToVessel(vessel, body);
        }

        /// <summary>
        /// The body-fixed pose (as the co-op stream writes it) of a vessel whose centre of mass is on the pilot's orbit
        /// at <paramref name="ut"/>, keeping the attitude and spin of <paramref name="attitude"/>.
        /// </summary>
        public static bool TryOrbitPose(Vessel vessel, CelestialBody body, double ut, Snapshot attitude, out Snapshot pose)
        {
            pose = attitude;
            if (vessel == null || body == null || vessel.mainBody != body || !InSpace(vessel)) return false;
            if (!TryGetOrbit(vessel.id, body, out var o)) return false;

            var comPos = body.position + o.getRelativePositionAtUT(ut).xzy;
            var inertialVel = o.getOrbitalVelocityAtUT(ut).xzy;
            if (double.IsNaN(comPos.x) || double.IsNaN(inertialVel.x)) return false;

            var worldRot = CoopFrames.BodyToWorldRot(body, CoopFrames.ToQ(attitude.Rot));
            var comOffset = (QuaternionD)worldRot * (Vector3d)vessel.localCoM;
            var rootPos = comPos - comOffset;
            var srfAngVelWorld = CoopFrames.BodyToWorldDir(body, CoopFrames.ToD(attitude.AngVel));
            var srfVelAtCom = inertialVel - body.getRFrmVel(comPos);
            var srfVelAtRoot = srfVelAtCom - Vector3d.Cross(srfAngVelWorld, comOffset);

            pose.Ut = ut;
            pose.Pos = CoopFrames.FromD(CoopFrames.WorldToBodyPos(body, rootPos));
            pose.Vel = CoopFrames.FromD(CoopFrames.WorldToBodyDir(body, srfVelAtRoot));
            return true;
        }

        #endregion
    }
}
