using LmpCommon.Message.Data.Kerbal;
using LmpCommon.Message.Server;
using Server.Client;
using Server.Context;
using Server.Log;
using Server.Properties;
using Server.Server;
using System.IO;
using System.Linq;

namespace Server.System
{
    public class KerbalSystem
    {
        public static readonly string KerbalsPath = Path.Combine(ServerContext.UniverseDirectory, "Kerbals");

        public static void GenerateDefaultKerbals()
        {
            FileHandler.CreateFile(Path.Combine(KerbalsPath, "Jebediah Kerman.txt"), Resources.Jebediah_Kerman);
            FileHandler.CreateFile(Path.Combine(KerbalsPath, "Bill Kerman.txt"), Resources.Bill_Kerman);
            FileHandler.CreateFile(Path.Combine(KerbalsPath, "Bob Kerman.txt"), Resources.Bob_Kerman);
            FileHandler.CreateFile(Path.Combine(KerbalsPath, "Valentina Kerman.txt"), Resources.Valentina_Kerman);
        }

        public static void HandleKerbalProto(ClientStructure client, KerbalProtoMsgData data)
        {
            LunaLog.Debug($"Saving kerbal {data.Kerbal.KerbalName} from {client.PlayerName}");

            // LunaCoop: while a game connects, KSP checks crew assignments before LMP has loaded the vessels, finds
            // every kerbal aboard "assigned but in no vessel" and marks them Missing (it restores them locally a moment
            // later, but the Missing copy has already been sent). Every shared-save reload reconnects, so this would
            // keep marking crews Missing, and KSP could then respawn a kerbal who is still aboard. Keep them Assigned.
            var text = global::System.Text.Encoding.UTF8.GetString(data.Kerbal.KerbalData, 0, data.Kerbal.NumBytes);
            var kept = KeepAssignedIfAboard(text, IsAboardAnyVessel(data.Kerbal.KerbalName));
            if (!ReferenceEquals(kept, text))
            {
                LunaLog.Debug($"Kept {data.Kerbal.KerbalName} Assigned: {client.PlayerName} sent Missing but a vessel has them aboard");
                data.Kerbal.KerbalData = global::System.Text.Encoding.UTF8.GetBytes(kept);
                data.Kerbal.NumBytes = data.Kerbal.KerbalData.Length;
            }

            var path = Path.Combine(KerbalsPath, $"{data.Kerbal.KerbalName}.txt");
            FileHandler.WriteToFile(path, data.Kerbal.KerbalData, data.Kerbal.NumBytes);

            MessageQueuer.RelayMessage<KerbalSrvMsg>(client, data);
        }

        /// <summary>The kerbal text with a top-level "state = Missing" turned back to Assigned when they are aboard.</summary>
        internal static string KeepAssignedIfAboard(string kerbalText, bool aboard)
        {
            if (!aboard) return kerbalText;
            var lines = kerbalText.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimEnd('\r') != "state = Missing") continue;
                lines[i] = lines[i].Replace("Missing", "Assigned");
                return string.Join("\n", lines);
            }
            return kerbalText;
        }

        private static bool IsAboardAnyVessel(string kerbal)
        {
            try
            {
                return VesselStoreSystem.CurrentVessels.Values.Any(v =>
                    v.Parts.GetAllValues().Any(p => p.Fields.GetSeveral("crew").Any(c => c.Value == kerbal)));
            }
            catch (global::System.Exception)
            {
                return false; // a vessel changed while we looked; keep the update as sent
            }
        }

        public static void HandleKerbalsRequest(ClientStructure client)
        {
            var kerbalFiles = FileHandler.GetFilesInPath(KerbalsPath);
            var kerbalsData = kerbalFiles.Select(k =>
            {
                var kerbalData = FileHandler.ReadFile(k);
                return new KerbalInfo
                {
                    KerbalData = kerbalData,
                    NumBytes = kerbalData.Length,
                    KerbalName = Path.GetFileNameWithoutExtension(k)
                };
            });
            LunaLog.Debug($"Sending {client.PlayerName} {kerbalFiles.Length} kerbals...");

            var msgData = ServerContext.ServerMessageFactory.CreateNewMessageData<KerbalReplyMsgData>();
            msgData.Kerbals = kerbalsData.ToArray();
            msgData.KerbalsCount = msgData.Kerbals.Length;

            MessageQueuer.SendToClient<KerbalSrvMsg>(client, msgData);
        }

        public static void HandleKerbalRemove(ClientStructure client, KerbalRemoveMsgData message)
        {
            var kerbalToRemove = message.KerbalName;

            LunaLog.Debug($"Removing kerbal {kerbalToRemove} from {client.PlayerName}");
            FileHandler.FileDelete(Path.Combine(KerbalsPath, $"{kerbalToRemove}.txt"));

            MessageQueuer.RelayMessage<KerbalSrvMsg>(client, message);
        }
    }
}
