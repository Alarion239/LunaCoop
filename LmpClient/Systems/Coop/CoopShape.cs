using LmpClient.Base;
using LmpClient.Network;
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
    /// LunaCoop: how each flown vessel is bent on its joints. A vessel standing on the ground is compressed under its
    /// own weight (a 21-part rocket on the pad: its lowest part 2 cm closer to the root than built); one under thrust
    /// or turning bends too. The game drawing the vessel only knows its root's motion, and laid the other parts out
    /// as built: on the ground that put the lowest parts 2 cm into it, and the moment that game simulated the vessel
    /// itself (taking the controls) the ground threw it up. The flying game sends the shape; the drawing game places
    /// the parts that way.
    /// </summary>
    public static class CoopShape
    {
        /// <summary>How often the flying game looks whether the shape changed.</summary>
        private const float CheckInterval = 0.25f;
        /// <summary>Sent again unchanged after this long (real seconds), for a game that just loaded the vessel.</summary>
        private const float KeepAlive = 5f;
        private const float MoveTolerance = 0.001f;
        private const float TurnToleranceDeg = 0.05f;

        public sealed class Shape
        {
            public uint RootId;
            public double GameTime;
            public readonly Dictionary<uint, Vector3> Pos = new Dictionary<uint, Vector3>();
            public readonly Dictionary<uint, Quaternion> Rot = new Dictionary<uint, Quaternion>();

            /// <summary>The part's position and rotation relative to the root, in the root's frame.</summary>
            public bool TryGet(uint partId, out Vector3 pos, out Quaternion rot)
            {
                rot = Quaternion.identity;
                return Pos.TryGetValue(partId, out pos) && Rot.TryGetValue(partId, out rot);
            }

            public bool DiffersFrom(Shape other)
            {
                if (other == null || other.RootId != RootId || other.Pos.Count != Pos.Count) return true;
                foreach (var kv in Pos)
                {
                    if (!other.TryGet(kv.Key, out var p, out var r)) return true;
                    if ((p - kv.Value).sqrMagnitude > MoveTolerance * MoveTolerance) return true;
                    if (Quaternion.Angle(r, Rot[kv.Key]) > TurnToleranceDeg) return true;
                }
                return false;
            }
        }

        private static readonly ConcurrentQueue<KeyValuePair<Guid, Shape>> Incoming = new ConcurrentQueue<KeyValuePair<Guid, Shape>>();
        private static readonly Dictionary<Guid, Shape> Received = new Dictionary<Guid, Shape>();
        private static readonly Dictionary<Guid, Shape> Sent = new Dictionary<Guid, Shape>();
        private static readonly Dictionary<Guid, float> SentRealtime = new Dictionary<Guid, float>();
        private static readonly Dictionary<Guid, float> CheckedRealtime = new Dictionary<Guid, float>();

        public static void Reset()
        {
            while (Incoming.TryDequeue(out _)) { }
            Received.Clear();
            Sent.Clear();
            SentRealtime.Clear();
            CheckedRealtime.Clear();
        }

        /// <summary>
        /// The other game's shape of this vessel, if it was measured from the root this vessel has here (after a
        /// staging or docking the root can differ until the next shape arrives; the parts are then laid out as built).
        /// </summary>
        public static Shape For(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || !Received.TryGetValue(vessel.id, out var shape)) return null;
            return shape.RootId == vessel.rootPart.flightID ? shape : null;
        }

        #region Send (Unity thread, the game that flies the vessel)

        public static void SendIfDue(Vessel v, double ut)
        {
            if (v.packed || v.rootPart == null) return;
            var real = Time.realtimeSinceStartup;
            if (CheckedRealtime.TryGetValue(v.id, out var checkedAt) && real - checkedAt < CheckInterval) return;
            CheckedRealtime[v.id] = real;

            var shape = Capture(v, ut);
            Sent.TryGetValue(v.id, out var last);
            SentRealtime.TryGetValue(v.id, out var sentAt);
            if (!shape.DiffersFrom(last) && real - sentAt < KeepAlive) return;

            var data = SystemBase.MessageFactory.CreateNewMessageData<VesselCoopShapeMsgData>();
            data.VesselId = v.id;
            data.GameTime = ut;
            data.RootId = shape.RootId;
            data.EnsureCapacity(shape.Pos.Count);
            var i = 0;
            foreach (var kv in shape.Pos)
            {
                if (i >= VesselCoopShapeMsgData.MaxParts) break;
                var r = shape.Rot[kv.Key];
                data.PartIds[i] = kv.Key;
                data.Pos[3 * i] = kv.Value.x; data.Pos[3 * i + 1] = kv.Value.y; data.Pos[3 * i + 2] = kv.Value.z;
                data.Rot[4 * i] = r.x; data.Rot[4 * i + 1] = r.y; data.Rot[4 * i + 2] = r.z; data.Rot[4 * i + 3] = r.w;
                i++;
            }
            data.Count = i;
            NetworkSender.QueueOutgoingMessage(SystemBase.MessageFactory.CreateNew<VesselCliMsg>(data));
            Sent[v.id] = shape;
            SentRealtime[v.id] = real;
        }

        public static Shape Capture(Vessel v, double ut)
        {
            var root = v.rootPart;
            var rootPos = root.partTransform.position;
            var rootRotInv = Quaternion.Inverse(root.partTransform.rotation);
            var shape = new Shape { RootId = root.flightID, GameTime = ut };
            foreach (var part in v.parts)
            {
                if (part == null) continue;
                shape.Pos[part.flightID] = rootRotInv * (part.partTransform.position - rootPos);
                shape.Rot[part.flightID] = rootRotInv * part.partTransform.rotation;
            }
            return shape;
        }

        #endregion

        #region Receive

        /// <summary>Network thread. Recycles the message.</summary>
        public static void OnNetworkMessage(IServerMessageBase msg)
        {
            try
            {
                if (!(msg.Data is VesselCoopShapeMsgData d)) return;
                var shape = new Shape { RootId = d.RootId, GameTime = d.GameTime };
                for (var i = 0; i < d.Count; i++)
                {
                    shape.Pos[d.PartIds[i]] = new Vector3(d.Pos[3 * i], d.Pos[3 * i + 1], d.Pos[3 * i + 2]);
                    shape.Rot[d.PartIds[i]] = new Quaternion(d.Rot[4 * i], d.Rot[4 * i + 1], d.Rot[4 * i + 2], d.Rot[4 * i + 3]);
                }
                Incoming.Enqueue(new KeyValuePair<Guid, Shape>(d.VesselId, shape));
            }
            finally
            {
                msg.Recycle();
            }
        }

        /// <summary>Unity thread: takes the shapes that arrived, newest per vessel.</summary>
        public static void Drain()
        {
            while (Incoming.TryDequeue(out var kv))
            {
                if (!Received.TryGetValue(kv.Key, out var known) || kv.Value.GameTime >= known.GameTime)
                    Received[kv.Key] = kv.Value;
            }
        }

        #endregion
    }
}
