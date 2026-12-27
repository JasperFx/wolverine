using Wolverine;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Sending;

namespace FolderTransport;

#region sample_folder_sender

public class FolderSender : ISender
{
    private readonly FolderQueue _queue;
    private readonly TimeProvider _clock;

    public FolderSender(Uri destination, FolderQueue queue, TimeProvider clock)
    {
        Destination = destination;
        _queue = queue;
        _clock = clock;
    }

    public Uri Destination { get; }

    // The queue understands a due time, so Wolverine can hand scheduled messages straight over. Answer false, and
    // Wolverine keeps them itself (in the message store or in memory) and only calls SendAsync() once they are due
    public bool SupportsNativeScheduledSend => true;

    // Called while the sending circuit is broken, to find out whether it is worth trying again
    public Task<bool> PingAsync() => Task.FromResult(_queue.Exists());

    // Let failures throw! The sending agent around this class owns the retries, the circuit breaker and the outbox
    public async ValueTask SendAsync(Envelope envelope)
    {
        await _queue.PublishAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope),
            envelope.ScheduledTime ?? _clock.GetUtcNow());
    }
}

#endregion
