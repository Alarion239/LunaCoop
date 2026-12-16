using Lidgren.Network;
using LmpCommon.Message.Types;
using LmpCommon.Message.Base;
using System;

namespace LmpCommon.Message.Data.Vessel
{
    /// <summary>LunaCoop shared saves: what a <see cref="VesselCoopSaveMsgData"/> carries.</summary>
    public enum CoopSaveMsgKind
    {
        /// <summary>Client: take a snapshot of the world (SaveKind, Name; VesselId = launched vessel for a launch save).</summary>
        Save = 0,
        /// <summary>Client: go back to a snapshot (SaveId, or SaveKind=Launch with VesselId, or SaveKind=Quick for the newest).</summary>
        Load = 1,
        /// <summary>Client: answer to a vote (SaveId, Agree).</summary>
        Vote = 2,
        /// <summary>Server: the list of snapshots (Entries).</summary>
        List = 3,
        /// <summary>Server: someone wants to go back (SaveId, Player, Text). Everyone else must agree.</summary>
        VotePrompt = 4,
        /// <summary>Server: something to tell the players (Text).</summary>
        Notice = 5,
        /// <summary>Server: the world is about to be replaced by SaveId. Reconnect, then take your seat (VesselId, SeatPilot).</summary>
        Reload = 6,
        /// <summary>Client: where I am right now, for the snapshot SaveId (VesselId, SeatPilot).</summary>
        Seat = 7,
        /// <summary>Server: snapshot SaveId was taken. Answer with a Seat.</summary>
        Saved = 8,
    }

    public enum CoopSaveKind
    {
        Quick = 0,
        Named = 1,
        Launch = 2,
    }

    public struct CoopSaveEntry
    {
        public string Id;
        public string Name;
        public int Kind;
        public double Ut;
        public string Player;
        public long CreatedUnixSec;
        public Guid VesselId;
    }

    /// <summary>LunaCoop: shared save / load / revert protocol. Reliable and ordered; never stored by the server as vessel data.</summary>
    public class VesselCoopSaveMsgData : VesselBaseMsgData
    {
        /// <inheritdoc />
        internal VesselCoopSaveMsgData() { }

        public override VesselMessageType VesselMessageType => VesselMessageType.CoopSave;

        public int Kind;
        public int SaveKind;
        public string SaveId = string.Empty;
        public string Name = string.Empty;
        public string Player = string.Empty;
        public string Text = string.Empty;
        public bool Agree;
        public bool SeatPilot;
        public int Count;
        public CoopSaveEntry[] Entries = new CoopSaveEntry[0];

        public override string ClassName { get; } = nameof(VesselCoopSaveMsgData);

        internal override void InternalSerialize(NetOutgoingMessage lidgrenMsg)
        {
            base.InternalSerialize(lidgrenMsg);
            lidgrenMsg.Write(Kind);
            lidgrenMsg.Write(SaveKind);
            lidgrenMsg.Write(SaveId ?? string.Empty);
            lidgrenMsg.Write(Name ?? string.Empty);
            lidgrenMsg.Write(Player ?? string.Empty);
            lidgrenMsg.Write(Text ?? string.Empty);
            lidgrenMsg.Write(Agree);
            lidgrenMsg.Write(SeatPilot);
            lidgrenMsg.Write(Count);
            for (var i = 0; i < Count; i++)
            {
                var e = Entries[i];
                lidgrenMsg.Write(e.Id ?? string.Empty);
                lidgrenMsg.Write(e.Name ?? string.Empty);
                lidgrenMsg.Write(e.Kind);
                lidgrenMsg.Write(e.Ut);
                lidgrenMsg.Write(e.Player ?? string.Empty);
                lidgrenMsg.Write(e.CreatedUnixSec);
                GuidUtil.Serialize(e.VesselId, lidgrenMsg);
            }
        }

        internal override void InternalDeserialize(NetIncomingMessage lidgrenMsg)
        {
            base.InternalDeserialize(lidgrenMsg);
            Kind = lidgrenMsg.ReadInt32();
            SaveKind = lidgrenMsg.ReadInt32();
            SaveId = lidgrenMsg.ReadString();
            Name = lidgrenMsg.ReadString();
            Player = lidgrenMsg.ReadString();
            Text = lidgrenMsg.ReadString();
            Agree = lidgrenMsg.ReadBoolean();
            SeatPilot = lidgrenMsg.ReadBoolean();
            Count = lidgrenMsg.ReadInt32();
            if (Entries.Length < Count) Entries = new CoopSaveEntry[Count];
            for (var i = 0; i < Count; i++)
            {
                Entries[i] = new CoopSaveEntry
                {
                    Id = lidgrenMsg.ReadString(),
                    Name = lidgrenMsg.ReadString(),
                    Kind = lidgrenMsg.ReadInt32(),
                    Ut = lidgrenMsg.ReadDouble(),
                    Player = lidgrenMsg.ReadString(),
                    CreatedUnixSec = lidgrenMsg.ReadInt64(),
                    VesselId = GuidUtil.Deserialize(lidgrenMsg)
                };
            }
        }

        internal override int InternalGetMessageSize()
        {
            var size = base.InternalGetMessageSize() + sizeof(int) * 3 + sizeof(bool) * 2
                       + (SaveId ?? string.Empty).GetByteCount() + (Name ?? string.Empty).GetByteCount()
                       + (Player ?? string.Empty).GetByteCount() + (Text ?? string.Empty).GetByteCount();
            for (var i = 0; i < Count; i++)
            {
                var e = Entries[i];
                size += (e.Id ?? string.Empty).GetByteCount() + (e.Name ?? string.Empty).GetByteCount() + sizeof(int) + sizeof(double)
                        + (e.Player ?? string.Empty).GetByteCount() + sizeof(long) + GuidUtil.ByteSize;
            }
            return size;
        }
    }
}
