using Lidgren.Network;
using LmpCommon.Coop;
using LmpCommon.Message.Base;
using LmpCommon.Message.Types;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>LunaCoop building together: what a <see cref="VesselCoopEditorMsgData"/> carries.</summary>
    public enum CoopEditorMsgKind
    {
        /// <summary>Client: I entered the building (Facility). Answered with a Snapshot.</summary>
        Join = 0,
        /// <summary>Client: I left the building (Text: why, e.g. "launched Kerbal X").</summary>
        Leave = 1,
        /// <summary>Client: a change (CommitId, Ops, Holds = picked up, Releases = put down, SetMain/OldMain/MainRoot, ShipName).</summary>
        Commit = 2, // plus HasCrew/Crew: a new crew assignment
        /// <summary>Client and server, unreliable: where a held subtree is now (PoseId, position, rotation; Player on relay).</summary>
        Pose = 3,
        /// <summary>Server: the whole shared build (Ops = Create for every part, Holds, MainRoot, ShipName, Rev).</summary>
        Snapshot = 4,
        /// <summary>Server: a change everyone applies in order (Player = author, CommitId, Ops as applied, Holds = all holds now, MainRoot, ShipName, Rev).</summary>
        Update = 5,
        /// <summary>Server: your commit CommitId was refused (Text = why; Ops = Create/Remove with the current state of the parts it touched).</summary>
        Reject = 6,
        /// <summary>Server: something to show (Text).</summary>
        Notice = 7,
    }

    /// <summary>LunaCoop: shared VAB/SPH editing. Reliable and ordered except Pose.</summary>
    public class VesselCoopEditorMsgData : VesselBaseMsgData
    {
        /// <inheritdoc />
        internal VesselCoopEditorMsgData() { }

        public override VesselMessageType VesselMessageType => VesselMessageType.CoopEditor;

        public int Kind;
        /// <summary>0 = VAB, 1 = SPH (KSP's EditorFacility minus one).</summary>
        public int Facility;
        public int CommitId;
        public long Rev;
        public string Player = string.Empty;
        public string Text = string.Empty;
        public uint MainRoot;
        public uint OldMain;
        public bool SetMain;
        public bool HasShipName;
        public string ShipName = string.Empty;
        /// <summary>Client: a new crew assignment (Crew); server: always set, the build's crew.</summary>
        public bool HasCrew;
        public string Crew = string.Empty;
        public bool HasNames;
        public string Names = string.Empty;

        public int OpCount;
        public EditorOp[] Ops = new EditorOp[0];

        public int HoldCount;
        public uint[] HoldIds = new uint[0];
        public string[] HoldPlayers = new string[0];

        public int ReleaseCount;
        public uint[] ReleaseIds = new uint[0];

        public uint PoseId;
        public float Px, Py, Pz, Rx, Ry, Rz, Rw;

        public override string ClassName { get; } = nameof(VesselCoopEditorMsgData);

        public bool IsPose => Kind == (int)CoopEditorMsgKind.Pose;

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(Kind);
            lidgrenMsg.Write(Facility);
            lidgrenMsg.Write(Player ?? string.Empty);
            if (IsPose)
            {
                lidgrenMsg.Write(PoseId);
                lidgrenMsg.Write(Px); lidgrenMsg.Write(Py); lidgrenMsg.Write(Pz);
                lidgrenMsg.Write(Rx); lidgrenMsg.Write(Ry); lidgrenMsg.Write(Rz); lidgrenMsg.Write(Rw);
                return;
            }
            lidgrenMsg.Write(CommitId);
            lidgrenMsg.Write(Rev);
            lidgrenMsg.Write(Text ?? string.Empty);
            lidgrenMsg.Write(MainRoot);
            lidgrenMsg.Write(OldMain);
            lidgrenMsg.Write(SetMain);
            lidgrenMsg.Write(HasShipName);
            lidgrenMsg.Write(ShipName ?? string.Empty);
            lidgrenMsg.Write(HasCrew);
            lidgrenMsg.Write(Crew ?? string.Empty);
            lidgrenMsg.Write(HasNames);
            lidgrenMsg.Write(Names ?? string.Empty);
            lidgrenMsg.Write(OpCount);
            for (var i = 0; i < OpCount; i++)
            {
                lidgrenMsg.Write(Ops[i].Kind);
                lidgrenMsg.Write(Ops[i].Id);
                lidgrenMsg.Write(Ops[i].Text ?? string.Empty);
            }
            lidgrenMsg.Write(HoldCount);
            for (var i = 0; i < HoldCount; i++)
            {
                lidgrenMsg.Write(HoldIds[i]);
                lidgrenMsg.Write(HoldPlayers[i] ?? string.Empty);
            }
            lidgrenMsg.Write(ReleaseCount);
            for (var i = 0; i < ReleaseCount; i++)
                lidgrenMsg.Write(ReleaseIds[i]);
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            Kind = lidgrenMsg.ReadInt32();
            Facility = lidgrenMsg.ReadInt32();
            Player = lidgrenMsg.ReadString();
            if (IsPose)
            {
                PoseId = lidgrenMsg.ReadUInt32();
                Px = lidgrenMsg.ReadFloat(); Py = lidgrenMsg.ReadFloat(); Pz = lidgrenMsg.ReadFloat();
                Rx = lidgrenMsg.ReadFloat(); Ry = lidgrenMsg.ReadFloat(); Rz = lidgrenMsg.ReadFloat(); Rw = lidgrenMsg.ReadFloat();
                OpCount = HoldCount = ReleaseCount = 0;
                return;
            }
            CommitId = lidgrenMsg.ReadInt32();
            Rev = lidgrenMsg.ReadInt64();
            Text = lidgrenMsg.ReadString();
            MainRoot = lidgrenMsg.ReadUInt32();
            OldMain = lidgrenMsg.ReadUInt32();
            SetMain = lidgrenMsg.ReadBoolean();
            HasShipName = lidgrenMsg.ReadBoolean();
            ShipName = lidgrenMsg.ReadString();
            HasCrew = lidgrenMsg.ReadBoolean();
            Crew = lidgrenMsg.ReadString();
            HasNames = lidgrenMsg.ReadBoolean();
            Names = lidgrenMsg.ReadString();
            OpCount = lidgrenMsg.ReadInt32();
            if (Ops.Length < OpCount) Ops = new EditorOp[OpCount];
            for (var i = 0; i < OpCount; i++)
                Ops[i] = new EditorOp { Kind = lidgrenMsg.ReadInt32(), Id = lidgrenMsg.ReadUInt32(), Text = lidgrenMsg.ReadString() };
            HoldCount = lidgrenMsg.ReadInt32();
            if (HoldIds.Length < HoldCount)
            {
                HoldIds = new uint[HoldCount];
                HoldPlayers = new string[HoldCount];
            }
            for (var i = 0; i < HoldCount; i++)
            {
                HoldIds[i] = lidgrenMsg.ReadUInt32();
                HoldPlayers[i] = lidgrenMsg.ReadString();
            }
            ReleaseCount = lidgrenMsg.ReadInt32();
            if (ReleaseIds.Length < ReleaseCount) ReleaseIds = new uint[ReleaseCount];
            for (var i = 0; i < ReleaseCount; i++)
                ReleaseIds[i] = lidgrenMsg.ReadUInt32();
        }

        internal override int InternalGetMessageSize()
        {
            var size = base.InternalGetMessageSize() + sizeof(int) * 2 + (Player ?? string.Empty).GetByteCount();
            if (IsPose) return size + sizeof(uint) + sizeof(float) * 7;
            size += sizeof(int) + sizeof(long) + (Text ?? string.Empty).GetByteCount() + sizeof(uint) * 2 + sizeof(bool) * 3
                    + (ShipName ?? string.Empty).GetByteCount() + (Crew ?? string.Empty).GetByteCount() + (Names ?? string.Empty).GetByteCount() + sizeof(int) * 4;
            for (var i = 0; i < OpCount; i++)
                size += sizeof(int) + sizeof(uint) + (Ops[i].Text ?? string.Empty).GetByteCount();
            for (var i = 0; i < HoldCount; i++)
                size += sizeof(uint) + (HoldPlayers[i] ?? string.Empty).GetByteCount();
            size += ReleaseCount * sizeof(uint);
            return size;
        }
    }
}
