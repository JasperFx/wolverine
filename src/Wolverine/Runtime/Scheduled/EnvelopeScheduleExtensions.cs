using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Scheduled;

internal static class EnvelopeScheduleExtensions
{
    public static Envelope ForScheduledSend(this Envelope envelope, ISendingAgent? sender)
    {
        return new Envelope(envelope, EnvelopeReaderWriter.Instance)
        {
            // GH-6187. Derived from the real envelope's id, so cancelling by that id finds the wrapper
            Id = EnvelopeIds.ScheduledSendWrapperIdFor(envelope.Id),
            Message = envelope,
            MessageType = TransportConstants.ScheduledEnvelope,
            ScheduledTime = envelope.ScheduledTime,
            ContentType = TransportConstants.SerializedEnvelope,
            Destination = TransportConstants.DurableLocalUri,
            Status = EnvelopeStatus.Scheduled,
            OwnerId = TransportConstants.AnyNode,
            Sender = sender,
            Data = EnvelopeSerializer.Serialize(envelope),
            TopicName = envelope.TopicName
        };
    }
}