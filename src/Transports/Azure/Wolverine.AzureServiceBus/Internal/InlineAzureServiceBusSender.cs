using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureServiceBus.Internal;

public class InlineAzureServiceBusSender : ISender, ISupportNativeScheduledCancellation
{
    private readonly AzureServiceBusEndpoint _endpoint;
    private readonly IOutgoingMapper<ServiceBusMessage> _mapper;
    private readonly ServiceBusSender _sender;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellationToken;

    public InlineAzureServiceBusSender(AzureServiceBusEndpoint endpoint, IOutgoingMapper<ServiceBusMessage> mapper, ServiceBusSender sender, ILogger logger, CancellationToken cancellationToken)
    {
        _endpoint = endpoint;
        _mapper = mapper;
        _sender = sender;
        _logger = logger;
        _cancellationToken = cancellationToken;
    }

    /// <summary>
    /// GH-3475. Set when native scheduled cancellation is enabled for this endpoint: where the sequence number of a
    /// natively scheduled message is kept
    /// </summary>
    internal NativeScheduledMessages? NativeScheduled { get; set; }

    public bool SupportsNativeScheduledSend => true;
    public Uri Destination => _endpoint.Uri;
    public async Task<bool> PingAsync()
    {
        var envelope = Envelope.ForPing(Destination);

        // For GH-1230, and according to Azure Service Bus docs, it does not harm
        // to send a session identifier to a non-FIFO queue, so just do this by default
        envelope.GroupId = Guid.NewGuid().ToString();

        try
        {
            await SendAsync(envelope);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async ValueTask SendAsync(Envelope envelope)
    {
        await _endpoint.InitializeAsync(_logger);
        var message = new ServiceBusMessage();
        _mapper.MapEnvelopeToOutgoing(envelope, message);

        // GH-5767: a listener's requeue copy needs its own MessageId and the session it was received in
        AzureServiceBusRequeue.StampCopy(envelope, message);

        // GH-3475. Scheduled through ScheduleMessageAsync, which answers with the sequence number to cancel by
        if (NativeScheduled != null && envelope.ScheduledTime.HasValue)
        {
            await AzureServiceBusScheduledCancellation.ScheduleAsync(_sender, NativeScheduled, this, envelope, message,
                _cancellationToken);
            return;
        }

        await _sender.SendMessageAsync(message, _cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token)
    {
        return AzureServiceBusScheduledCancellation.TryCancelAsync(_sender, message, _logger, token);
    }

    /// <inheritdoc />
    public Task<NativeRescheduleResult> TryRescheduleScheduledAsync(NativeScheduledMessage message, Envelope envelope,
        DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return AzureServiceBusScheduledCancellation.TryRescheduleAsync(_sender, _mapper, message, envelope,
            newExecutionTime, _logger, token);
    }
}
