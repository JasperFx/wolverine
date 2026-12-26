using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Sends failed messages to the dead letter hub, with the failure in their headers and the key they arrived with
/// </summary>
internal class DeadLetterHubSender : ISender
{
    private readonly ISender _inner;

    public DeadLetterHubSender(ISender inner)
    {
        _inner = inner;
    }

    public bool SupportsNativeScheduledSend => false;
    public Uri Destination => _inner.Destination;
    public Task<bool> PingAsync() => _inner.PingAsync();

    public async ValueTask SendAsync(Envelope envelope)
    {
        try
        {
            await _inner.SendAsync(envelope);
        }
        catch (MessageTooLargeException) when (envelope.Headers.Remove(DeadLetterQueueConstants.ExceptionStackHeader))
        {
            // The message fitted when it arrived. What was added since made it too large, and the stack trace is most
            // of that
            await _inner.SendAsync(envelope);
        }
    }
}
