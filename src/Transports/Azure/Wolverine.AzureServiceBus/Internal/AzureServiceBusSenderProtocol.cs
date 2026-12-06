using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureServiceBus.Internal;

public class AzureServiceBusSenderProtocol : ISenderProtocolWithNativeScheduling, ISupportNativeScheduledCancellation
{
    private readonly AzureServiceBusEndpoint _endpoint;
    private readonly IOutgoingMapper<ServiceBusMessage> _mapper;
    private readonly IWolverineRuntime _runtime;
    private readonly ServiceBusSender _sender;
    private readonly ILogger<AzureServiceBusSenderProtocol> _logger;

    public AzureServiceBusSenderProtocol(IWolverineRuntime runtime, AzureServiceBusEndpoint endpoint,
        IOutgoingMapper<ServiceBusMessage> mapper, ServiceBusSender sender)
    {
        _runtime = runtime;
        _endpoint = endpoint;
        _mapper = mapper;
        _sender = sender;
        _logger = runtime.LoggerFactory.CreateLogger<AzureServiceBusSenderProtocol>();
    }

    /// <summary>
    /// GH-3475. Set when native scheduled cancellation is enabled for this endpoint: where the sequence number of a
    /// natively scheduled message is kept
    /// </summary>
    internal NativeScheduledMessages? NativeScheduled { get; set; }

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

    // GH-3475. A scheduled message goes on its own through ScheduleMessageAsync, which answers with the sequence
    // number to cancel it by, instead of in a batch. Answers the batch left to send, or null when nothing is left.
    // When scheduling one fails, the ones already scheduled are reported sent and every other envelope in the batch,
    // the unscheduled ones included (none of them were sent yet), is reported failed for the outbox to retry
    private async Task<OutgoingMessageBatch?> scheduleOnTheirOwnAsync(ISenderCallback callback,
        List<(Envelope Envelope, ServiceBusMessage Message)> messages, OutgoingMessageBatch batch)
    {
        var scheduled = messages.Where(x => x.Envelope.ScheduledTime.HasValue).ToList();
        if (scheduled.Count == 0) return batch;

        var sent = new List<Envelope>();
        try
        {
            foreach (var (envelope, message) in scheduled)
            {
                await AzureServiceBusScheduledCancellation.ScheduleAsync(_sender, NativeScheduled!, this, envelope,
                    message, _runtime.Cancellation);
                sent.Add(envelope);
            }
        }
        catch (Exception e)
        {
            if (sent.Count > 0)
            {
                await callback.MarkSuccessfulAsync(new OutgoingMessageBatch(batch.Destination, sent));
            }

            await callback.MarkProcessingFailureAsync(
                new OutgoingMessageBatch(batch.Destination, batch.Messages.Where(x => !sent.Contains(x)).ToList()), e);
            return null;
        }

        await callback.MarkSuccessfulAsync(new OutgoingMessageBatch(batch.Destination, sent));

        messages.RemoveAll(x => x.Envelope.ScheduledTime.HasValue);
        return messages.Count == 0
            ? null
            : new OutgoingMessageBatch(batch.Destination, messages.Select(x => x.Envelope).ToList());
    }

    public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
    {
        await _endpoint.InitializeAsync(_logger);

        var messages = new List<(Envelope Envelope, ServiceBusMessage Message)>(batch.Messages.Count);
        List<Envelope>? unmappable = null;

        foreach (var envelope in batch.Messages)
        {
            try
            {
                var message = new ServiceBusMessage();
                _mapper.MapEnvelopeToOutgoing(envelope, message);
                messages.Add((envelope, message));
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Error trying to translate envelope {Name}#{Id} to a ServiceBusMessage object. It can never be sent, so it is reported as a serialization failure",
                    envelope.MessageType, envelope.Id);
                (unmappable ??= new()).Add(envelope);
            }
        }

        // GH-5055. Mapping it again can never succeed, so it is dead lettered rather than retried. It is also left
        // out of what is reported sent below, which used to be the whole original batch
        if (unmappable != null)
        {
            await callback.MarkSerializationFailureAsync(new OutgoingMessageBatch(batch.Destination, unmappable));

            if (messages.Count == 0) return;

            batch = new OutgoingMessageBatch(batch.Destination, messages.Select(x => x.Envelope).ToList());
        }

        if (NativeScheduled != null)
        {
            var remaining = await scheduleOnTheirOwnAsync(callback, messages, batch);
            if (remaining == null) return;
            batch = remaining;
        }

        if (_endpoint.IsPartitioned)
            await sendPartitionedBatches(callback, messages, batch);
        else
            await sendBatches(callback, messages, batch);
    }

    private async Task sendBatches(ISenderCallback callback, List<(Envelope Envelope, ServiceBusMessage Message)> messages, OutgoingMessageBatch batch)
    {
        var sentEnvelopes = new List<Envelope>();
        var pendingEnvelopes = new List<Envelope>();

        try
        {
            var serviceBusMessageBatch = await _sender.CreateMessageBatchAsync();

            foreach (var (envelope, message) in messages)
            {
                if (!serviceBusMessageBatch.TryAddMessage(message))
                {
                    // If the batch is empty and the message still doesn't fit, it's too large for any batch
                    if (serviceBusMessageBatch.Count == 0)
                    {
                        serviceBusMessageBatch.Dispose();
                        throw new MessageTooLargeException(envelope, serviceBusMessageBatch.MaxSizeInBytes,
                                AzureServiceBusTransport.MessageTooLargeRemedy(_endpoint.Uri));
                    }

                    _logger.LogInformation("Wolverine had to break up outgoing message batches at {Uri}, you may want to reduce the MaximumMessagesToReceive configuration. No messages were lost, this is strictly informative", _endpoint.Uri);

                    // Send the currently full batch
                    await _sender.SendMessagesAsync(serviceBusMessageBatch, _runtime.Cancellation);

                    // All pending envelopes for this sub-batch are now sent
                    sentEnvelopes.AddRange(pendingEnvelopes);
                    pendingEnvelopes.Clear();

                    serviceBusMessageBatch.Dispose();

                    // Create a new batch and add the message to it. A message that does not fit even an empty
                    // batch is too large to send at all, and must not be reported as sent with the rest
                    serviceBusMessageBatch = await _sender.CreateMessageBatchAsync();
                    if (!serviceBusMessageBatch.TryAddMessage(message))
                    {
                        serviceBusMessageBatch.Dispose();
                        throw new MessageTooLargeException(envelope, serviceBusMessageBatch.MaxSizeInBytes,
                            AzureServiceBusTransport.MessageTooLargeRemedy(_endpoint.Uri));
                    }
                }

                pendingEnvelopes.Add(envelope);
            }

            // Send the final batch
            await _sender.SendMessagesAsync(serviceBusMessageBatch, _runtime.Cancellation);
            sentEnvelopes.AddRange(pendingEnvelopes);
            serviceBusMessageBatch.Dispose();

            await callback.MarkSuccessfulAsync(batch);
        }
        catch (Exception e)
        {
            if (sentEnvelopes.Count > 0)
            {
                await callback.MarkSuccessfulAsync(new OutgoingMessageBatch(batch.Destination, sentEnvelopes));
            }

            var failedEnvelopes = batch.Messages.Where(env => !sentEnvelopes.Contains(env)).ToList();
            await callback.MarkProcessingFailureAsync(new OutgoingMessageBatch(batch.Destination, failedEnvelopes), e);
        }
    }

    private async Task sendPartitionedBatches(ISenderCallback callback, List<(Envelope Envelope, ServiceBusMessage Message)> messages, OutgoingMessageBatch batch)
    {
        var sentEnvelopes = new List<Envelope>();
        Exception? lastException = null;

        var groupedMessages = messages
            .GroupBy(x => x.Message.SessionId)
            .ToList();

        foreach (var group in groupedMessages)
        {
            var groupEnvelopes = group.Select(x => x.Envelope).ToList();

            try
            {
                var serviceBusMessageBatch = await _sender.CreateMessageBatchAsync();

                _logger.LogDebug("Processing batch with session id '{SessionId}'", group.Key);

                foreach (var (envelope, message) in group)
                {
                    if (!serviceBusMessageBatch.TryAddMessage(message))
                    {
                        // If the batch is empty and the message still doesn't fit, it's too large for any batch
                        if (serviceBusMessageBatch.Count == 0)
                        {
                            serviceBusMessageBatch.Dispose();
                            throw new MessageTooLargeException(envelope, serviceBusMessageBatch.MaxSizeInBytes,
                                AzureServiceBusTransport.MessageTooLargeRemedy(_endpoint.Uri));
                        }

                        _logger.LogInformation("Wolverine had to break up outgoing message batches at {Uri}, you may want to reduce the MaximumMessagesToReceive configuration. No messages were lost, this is strictly informative", _endpoint.Uri);

                        // Send the currently full batch
                        await _sender.SendMessagesAsync(serviceBusMessageBatch, _runtime.Cancellation);
                        serviceBusMessageBatch.Dispose();

                        // Create a new batch and add the message to it. A message that does not fit even an
                        // empty batch is too large to send at all
                        serviceBusMessageBatch = await _sender.CreateMessageBatchAsync();
                        if (!serviceBusMessageBatch.TryAddMessage(message))
                        {
                            serviceBusMessageBatch.Dispose();
                            throw new MessageTooLargeException(envelope, serviceBusMessageBatch.MaxSizeInBytes,
                                AzureServiceBusTransport.MessageTooLargeRemedy(_endpoint.Uri));
                        }
                    }
                }

                // Send the final batch for this session group
                if (serviceBusMessageBatch.Count > 0)
                {
                    await _sender.SendMessagesAsync(serviceBusMessageBatch, _runtime.Cancellation);
                }
                serviceBusMessageBatch.Dispose();

                sentEnvelopes.AddRange(groupEnvelopes);
            }
            catch (Exception e)
            {
                lastException = e;
                break;
            }
        }

        if (lastException != null)
        {
            if (sentEnvelopes.Count > 0)
            {
                await callback.MarkSuccessfulAsync(new OutgoingMessageBatch(batch.Destination, sentEnvelopes));
            }

            var failedEnvelopes = batch.Messages.Where(env => !sentEnvelopes.Contains(env)).ToList();
            await callback.MarkProcessingFailureAsync(new OutgoingMessageBatch(batch.Destination, failedEnvelopes), lastException);
        }
        else
        {
            await callback.MarkSuccessfulAsync(batch);
        }
    }
}