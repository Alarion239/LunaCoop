using LmpClient.Base;
using LmpClient.Base.Interface;
using LmpClient.Extensions;
using LmpCommon.Message.Data.ShareProgress;
using LmpCommon.Message.Interface;
using LmpCommon.Message.Types;
using System;
using System.Collections.Concurrent;

namespace LmpClient.Systems.ShareScienceSubject
{
    public class ShareScienceSubjectMessageHandler : SubSystem<ShareScienceSubjectSystem>, IMessageHandler
    {
        public ConcurrentQueue<IServerMessageBase> IncomingMessages { get; set; } = new ConcurrentQueue<IServerMessageBase>();

        public void HandleMessage(IServerMessageBase msg)
        {
            if (!(msg.Data is ShareProgressBaseMsgData msgData)) return;
            if (msgData.ShareProgressMessageType != ShareProgressMessageType.ScienceSubjectUpdate) return;

            if (msgData is ShareProgressScienceSubjectMsgData data)
            {
                var subject = new ScienceSubjectInfo(data.ScienceSubject); //create a copy of the tech value so it will not change in the future.
                LunaLog.Log($"Queue Science subject: {subject.Id}");
                System.QueueAction(() =>
                {
                    NewScienceSubject(subject);
                });
            }
        }

        private static void NewScienceSubject(ScienceSubjectInfo subject)
        {
            var receivedSubject = ConvertByteArrayToScienceSubject(subject.Data, subject.NumBytes);
            if (receivedSubject == null)
            {
                //Already logged by the conversion; leaving the subject as it is keeps this game running instead of
                //throwing here (an unhandled error ends the session).
                return;
            }

            System.StartIgnoringEvents();
            var currentSubjects = System.ScienceSubjects;
            if (!currentSubjects.TryGetValue(subject.Id, out var existingSubject))
            {
                currentSubjects.Add(receivedSubject.id, receivedSubject);
            }
            else
            {
                existingSubject.dataScale = receivedSubject.dataScale;
                existingSubject.scientificValue = receivedSubject.scientificValue;
                existingSubject.subjectValue = receivedSubject.subjectValue;
                existingSubject.science = receivedSubject.science;
                existingSubject.scienceCap = receivedSubject.scienceCap;
            }
            System.StopIgnoringEvents();
            LunaLog.Log($"Science subject received: {subject.Id}");
        }

        /// <summary>
        /// Convert a byte array to a ConfigNode and then to a ScienceSubject.
        /// If anything goes wrong it will return null.
        /// </summary>
        private static ScienceSubject ConvertByteArrayToScienceSubject(byte[] data, int numBytes)
        {
            var node = new ConfigNode("Science");
            try
            {
                node.AddData(data.DeserializeToConfigNode(numBytes));
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[LMP]: Error while deserializing science subject configNode: {e}");
                return null;
            }

            try
            {
                return new ScienceSubject(node);
            }
            catch (Exception e)
            {
                LunaLog.LogError($"[LMP]: Error while reading science subject: {e}");
                return null;
            }
        }
    }
}
