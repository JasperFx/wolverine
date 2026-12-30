using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.Transports.Sending;

/// <summary>
/// IEnvelopeLifecycle adapter for outgoing envelopes during send failure handling.
/// Allows existing IContinuation implementations to operate on outgoing envelopes.
/// </summary>
internal class SendingEnvelopeLifecycle : IEnvelopeLifecycle
{
    private readonly MessageBus _bus;
    private readonly ISendingAgent _agent;
    private readonly IMessageOutbox? _outbox;

    public SendingEnvelopeLifecycle(Envelope envelope, IWolverineRuntime runtime, ISendingAgent agent,
        IMessageOutbox? outbox)
    {
        Envelope = envelope;
        _bus = new MessageBus(runtime);
        _agent = agent;
        _outbox = outbox;
    }

    public Envelope? Envelope { get; }

    /// <summary>
    /// For sending failures, "complete" means discard the envelope.
    /// Delete from outbox if durable, otherwise just drop it.
    /// </summary>
    public async ValueTask CompleteAsync()
    {
        if (_outbox != null && Envelope != null)
        {
            await _outbox.DeleteOutgoingAsync(Envelope);
        }
    }

    /// <summary>
    /// Re-enqueue for retry through the sending agent.
    /// </summary>
    public async ValueTask DeferAsync()
    {
        if (Envelope != null)
        {
            await _agent.EnqueueOutgoingAsync(Envelope);
        }
    }

    /// <summary>
    /// GH-7145. Send the envelope again at this time. The sending agent keeps it in memory until then. A durable
    /// envelope already has its outbox row, which stays as it is. The envelope's own ScheduledTime is left alone: that
    /// is when its receiver should handle it.
    /// </summary>
    public async Task ReScheduleAsync(DateTimeOffset scheduledTime)
    {
        if (Envelope == null) return;

        if (_agent is IRetriesSendsLater agent)
        {
            agent.RetryAt(Envelope, scheduledTime);
        }
        else
        {
            // An agent that cannot wait sends it again now rather than never
            await DeferAsync();
        }
    }

    /// <summary>
    /// Move the failed outgoing envelope to dead letter storage.
    /// </summary>
    public async Task MoveToDeadLetterQueueAsync(Exception exception)
    {
        if (Envelope != null)
        {
            await _bus.Runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(Envelope, exception);

            // Send-side DLQ moves bypass auto-Fault publishing — Fault<T> is a
            // receive-side concept. Emit a one-line trace so operators can correlate
            // missing fault events back to send-side failures.
            if (_bus.Runtime.Options.FaultPublishing.GlobalMode != FaultPublishingMode.None)
            {
                _bus.Runtime.Logger.LogDebug(
                    "Send-side DLQ for envelope {EnvelopeId} ({MessageType}) bypassed auto-Fault publishing",
                    Envelope.Id, Envelope.MessageType);
                Activity.Current?.AddEvent(new ActivityEvent(
                    WolverineTracing.FaultBypassedSendSide,
                    tags: new ActivityTagsCollection
                    {
                        [WolverineTracing.MessageType] = Envelope.MessageType
                    }));
            }
        }
    }

    /// <summary>
    /// Re-enqueue immediately for retry.
    /// </summary>
    public async Task RetryExecutionNowAsync()
    {
        if (Envelope != null)
        {
            await _agent.EnqueueOutgoingAsync(Envelope);
        }
    }

    // Not applicable for outgoing messages
    public ValueTask SendAcknowledgementAsync() => ValueTask.CompletedTask;
    public ValueTask SendFailureAcknowledgementAsync(string failureDescription) => ValueTask.CompletedTask;
    public ValueTask RespondToSenderAsync(object response) => ValueTask.CompletedTask;

    // No transaction context for sending failures, so flushing is a no-op
    public Task FlushOutgoingMessagesAsync() => Task.CompletedTask;

    // Delegate IMessageBus methods to inner MessageBus
    public string? TenantId
    {
        get => _bus.TenantId;
        set => _bus.TenantId = value;
    }

    public Task InvokeAsync(object message, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeAsync(message, cancellation, timeout);

    public Task InvokeAsync(object message, DeliveryOptions options, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeAsync(message, options, cancellation, timeout);

    public Task<T> InvokeAsync<T>(object message, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeAsync<T>(message, cancellation, timeout);

    public Task<T> InvokeAsync<T>(object message, DeliveryOptions options, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeAsync<T>(message, options, cancellation, timeout);

    public Task InvokeForTenantAsync(string tenantId, object message, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeForTenantAsync(tenantId, message, cancellation, timeout);

    public Task<T> InvokeForTenantAsync<T>(string tenantId, object message, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.InvokeForTenantAsync<T>(tenantId, message, cancellation, timeout);

    public IDestinationEndpoint EndpointFor(string endpointName) => _bus.EndpointFor(endpointName);
    public IDestinationEndpoint EndpointFor(Uri uri) => _bus.EndpointFor(uri);

    public IReadOnlyList<Envelope> PreviewSubscriptions(object message) => _bus.PreviewSubscriptions(message);
    public IReadOnlyList<Envelope> PreviewSubscriptions(object message, DeliveryOptions options) => _bus.PreviewSubscriptions(message, options);

    public ValueTask SendAsync<T>(T message, DeliveryOptions? options = null) => _bus.SendAsync(message, options);
    public ValueTask PublishAsync<T>(T message, DeliveryOptions? options = null) => _bus.PublishAsync(message, options);
    public ValueTask BroadcastToTopicAsync(string topicName, object message, DeliveryOptions? options = null)
        => _bus.BroadcastToTopicAsync(topicName, message, options);

    public IAsyncEnumerable<TResponse> StreamAsync<TResponse>(object message, CancellationToken cancellation = default)
        => _bus.StreamAsync<TResponse>(message, cancellation);

    public IAsyncEnumerable<TResponse> StreamAsync<TResponse>(object message, DeliveryOptions options,
        CancellationToken cancellation = default)
        => _bus.StreamAsync<TResponse>(message, options, cancellation);

    public Task<TResponse> StreamAsync<TRequest, TResponse>(IAsyncEnumerable<TRequest> messages,
        CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.StreamAsync<TRequest, TResponse>(messages, cancellation, timeout);

    public Task<TResponse> StreamAsync<TRequest, TResponse>(IAsyncEnumerable<TRequest> messages,
        DeliveryOptions options, CancellationToken cancellation = default, TimeSpan? timeout = default)
        => _bus.StreamAsync<TRequest, TResponse>(messages, options, cancellation, timeout);
}
