using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Nats.Internal;

internal class CoreNatsSubscriber : INatsSubscriber
{
    private readonly NatsEndpoint _endpoint;
    private readonly NatsConnection _connection;
    private readonly ILogger<NatsEndpoint> _logger;
    private readonly NatsIncomingMapping _mapping;
    private readonly string _subscriptionPattern;
    private readonly List<IAsyncDisposable> _subscriptions = new();
    private readonly List<Task> _consumerTasks = new();

    public CoreNatsSubscriber(
        NatsEndpoint endpoint,
        NatsConnection connection,
        ILogger<NatsEndpoint> logger,
        NatsIncomingMapping mapping,
        string? subscriptionPattern = null
    )
    {
        _endpoint = endpoint;
        _connection = connection;
        _logger = logger;
        _mapping = mapping;
        _subscriptionPattern = subscriptionPattern ?? endpoint.Subject;
    }

    public bool SupportsNativeDeadLetterQueue => false;

    // GH-6796. A SUB the server refused leaves the connection open, but this listener receives nothing on it
    public TransportConnectionState ConnectionState =>
        _endpoint.Transport.SubscriptionWasRefused(_subscriptionPattern) ||
        (_endpoint.IsUsedForReplies && _endpoint.Transport.SubscriptionWasRefused($"{_endpoint.Subject}.>"))
            ? TransportConnectionState.Disconnected
            : _connection.ConnectionState.ToTransportConnectionState();

    public async Task StartAsync(
        IListener listener,
        IReceiver receiver,
        CancellationToken cancellation
    )
    {
        var patterns = new List<string>();

        if (_subscriptionPattern != _endpoint.Subject && _subscriptionPattern.StartsWith("*."))
        {
            patterns.Add(_subscriptionPattern);
            patterns.Add(_endpoint.Subject);

            _logger.LogInformation(
                "Multi-tenant subscription: listening to patterns '{WildcardPattern}' and '{BaseSubject}' for subject '{Subject}'",
                _subscriptionPattern,
                _endpoint.Subject,
                _endpoint.Subject
            );
        }
        else
        {
            patterns.Add(_subscriptionPattern);

            _logger.LogInformation(
                "Starting Core NATS listener for pattern {Pattern} (base subject: {Subject}) with queue group {QueueGroup}",
                _subscriptionPattern,
                _endpoint.Subject,
                _endpoint.EffectiveQueueGroup ?? "(none)"
            );
        }

        // The per-request reply subjects (see NatsTransport.WireReplySubjectFor), where NATS delivers its
        // "no responders" answers
        if (_endpoint.IsUsedForReplies)
        {
            patterns.Add($"{_endpoint.Subject}.>");
        }

        foreach (var pattern in patterns)
        {
            IAsyncDisposable subscription;

            var queueGroup = _endpoint.EffectiveQueueGroup;
            if (!string.IsNullOrEmpty(queueGroup))
            {
                subscription = await _connection.SubscribeCoreAsync<byte[]>(
                    pattern,
                    queueGroup,
                    cancellationToken: cancellation
                );
            }
            else
            {
                subscription = await _connection.SubscribeCoreAsync<byte[]>(
                    pattern,
                    cancellationToken: cancellation
                );
            }

            _subscriptions.Add(subscription);

            var consumerTask = Task.Run(
                async () =>
                {
                    try
                    {
                        await foreach (
                            var msg in ((INatsSub<byte[]>)subscription).Msgs.ReadAllAsync(cancellation)
                        )
                        {
                            try
                            {
                                // NATS answers a request that reached no subscriber with an empty 503 status
                                // message on the request's reply subject
                                if (msg.HasNoResponders)
                                {
                                    if (_endpoint.IsUsedForReplies)
                                    {
                                        await failRequestWithoutRespondersAsync(listener, receiver, msg);
                                    }

                                    continue;
                                }

                                // Skip messages without data
                                if (msg.Data == null || msg.Data.Length == 0)
                                {
                                    continue;
                                }

                                // A native scheduling control message published to a stream subject this
                                // wildcard covers. The server stores the message it materializes at the due
                                // time in the stream without publishing it to core subscriptions, so there is
                                // nothing for a core listener to handle
                                if (msg.Headers?.ContainsKey(JetStreamPublisher.NatsScheduleHeader) == true)
                                {
                                    _logger.LogDebug(
                                        "Skipping the NATS schedule control message on subject {Subject}",
                                        msg.Subject
                                    );
                                    continue;
                                }

                                // Skip a message the mapping cannot name a message type for: one without the
                                // message-type header, typically a NATS protocol message (JetStream acks, etc.),
                                // unless the endpoint's serializer reads the type out of the body (GH-5924)
                                var envelope = _mapping.TryMap(msg);
                                if (envelope == null)
                                {
                                    _logger.LogDebug(
                                        "Skipping NATS message without message-type header from subject {Subject}. DataLength={DataLength}, HasHeaders={HasHeaders}",
                                        msg.Subject,
                                        msg.Data.Length,
                                        msg.Headers != null
                                    );
                                    continue;
                                }

                                // A request's reply has to go to its exact wire reply subject, which is all a
                                // responder limited to allow_responses may publish to
                                _endpoint.RememberWireReplySubject(envelope, msg.ReplyTo);

                                await receiver.ReceivedAsync(listener, envelope);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(
                                    ex,
                                    "Error processing NATS message from subject {Subject}",
                                    msg.Subject
                                );
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogDebug(
                            "NATS listener for pattern {Pattern} was cancelled",
                            pattern
                        );
                    }
                },
                cancellation
            );

            _consumerTasks.Add(consumerTask);
        }

        await waitUntilTheServerHasTheSubscriptionsAsync(patterns, cancellation);
    }

    /// <summary>
    /// GH-5736. Core NATS delivers a message only to the subscriptions the server holds when it is published, and
    /// a SUB is never acknowledged: <c>SubscribeCoreAsync</c> returns once the SUB is handed to the connection, not
    /// once the server has processed it. Until then a message published over any other connection is dropped
    /// without a trace, so this listener would report itself started while still deaf. The server handles one
    /// connection's commands in order, so its PONG to a PING written after the SUBs means it holds all of them.
    /// </summary>
    private async Task waitUntilTheServerHasTheSubscriptionsAsync(List<string> patterns,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(_connection.Opts.RequestTimeout);

        try
        {
            await _connection.PingAsync(timeout.Token);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            // The subscriptions stay registered with the client, which sends them again as soon as it is
            // connected, so the listener still starts; it just cannot promise it is receiving yet
            _logger.LogWarning(e,
                "The NATS server did not confirm the subscription(s) to {Patterns} within {Timeout}; messages published before it does are not delivered to this listener",
                string.Join(", ", patterns), _connection.Opts.RequestTimeout);
        }
    }

    /// <summary>
    /// A "no responders" answer on a per-request reply subject ends the waiting <c>InvokeAsync()</c> right away
    /// with a <see cref="FailureAcknowledgement"/>, exactly as a failure reply from a responder would, instead of
    /// leaving it to run into its timeout.
    /// </summary>
    private async Task failRequestWithoutRespondersAsync(IListener listener, IReceiver receiver, NatsMsg<byte[]> msg)
    {
        var prefix = _endpoint.Subject + ".";
        if (!msg.Subject.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(msg.Subject.AsSpan(prefix.Length), "N", out var requestId))
        {
            _logger.LogDebug("Ignoring a NATS 'no responders' status on {Subject}, which names no request", msg.Subject);
            return;
        }

        _logger.LogDebug("NATS reported no responders for request {RequestId}, failing the waiting call", requestId);

        var envelope = new NatsEnvelope(msg, null)
        {
            ConversationId = requestId,
            IsResponse = true,
            MessageType = typeof(FailureAcknowledgement).ToMessageTypeName(),
            Message = new FailureAcknowledgement
            {
                RequestId = requestId,
                Message =
                    $"NATS reported no responders for request {requestId}: no subscriber is listening to the subject it was sent to"
            }
        };

        await receiver.ReceivedAsync(listener, envelope);
    }

    public async Task RepublishAsync(NatsEnvelope envelope, CancellationToken cancellation)
    {
        // Increment attempts before republishing for requeue support. This runs inside the listener's RetryBlock,
        // so a republish that failed is retried with the same envelope; one requeue counts once (GH-5773)
        if (!envelope.RequeueAttemptCounted)
        {
            envelope.Attempts++;
            envelope.RequeueAttemptCounted = true;
        }

        // Republish the message to the subject it arrived on for requeue support. The listener's own subject would
        // drop a tenant prefix -- and with it the tenant, when the tenant-id header is not trusted -- and can be a
        // wildcard nothing can be published to
        var headers = new NatsHeaders();
        _mapping.Mapper.MapEnvelopeToOutgoing(envelope, headers);

        await _connection.PublishAsync(
            envelope.CoreMsg?.Subject ?? _endpoint.Subject,
            envelope.Data,
            headers,
            cancellationToken: cancellation
        );
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose subscriptions first - this will cause ReadAllAsync to complete
        foreach (var subscription in _subscriptions)
        {
            try
            {
                await subscription.DisposeAsync();
            }
            catch (Exception)
            {
                // Ignore disposal errors
            }
        }

        // Wait for consumer tasks to complete - they should exit once subscriptions are disposed
        if (_consumerTasks.Any())
        {
            try
            {
                await Task.WhenAll(_consumerTasks);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown
            }
        }
    }
}
