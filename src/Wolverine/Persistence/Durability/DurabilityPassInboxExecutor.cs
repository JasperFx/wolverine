using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Persistence.Durability;

internal enum InboxExecutionOutcome
{
    /// <summary>
    ///     The message was handled, or the error handling settled its row: dead lettered, discarded or
    ///     rescheduled for a retry
    /// </summary>
    Settled,

    /// <summary>
    ///     Nothing settled the row, so it is left as it was for a later pass
    /// </summary>
    Failed,

    /// <summary>
    ///     The row's message type has several handler types, so the row was replaced by one incoming row per handler
    ///     type, which the pass runs next
    /// </summary>
    Expanded
}

/// <summary>
///     GH-5028. Runs a persisted inbox envelope inline, inside a durability pass. There are no local queues and
///     no running listeners under <see cref="DurabilityMode.ServerlessWithOutbox" />, so the pass is the only
///     thing that can execute a recovered or due scheduled message. The error policies apply as usual: a
///     scheduled retry goes back into the inbox for a later pass, and a dead letter moves the row to dead letter
///     storage
/// </summary>
internal class DurabilityPassInboxExecutor : IHandlerPipeline
{
    private readonly WolverineRuntime _runtime;
    private readonly IMessageStore _store;
    private readonly ILogger _logger;
    private readonly InlineHandlerTypeExecutors _executors;

    public DurabilityPassInboxExecutor(IWolverineRuntime runtime, IMessageStore store, ILogger logger)
    {
        _runtime = (WolverineRuntime)runtime;
        _store = store;
        _logger = logger;
        _executors = new InlineHandlerTypeExecutors(_runtime);
    }

    public async Task<InboxExecutionOutcome> ExecuteAsync(Envelope envelope, CancellationToken token,
        bool forwardExternalDestinations = false)
    {
        // An in-memory-only reference that does not survive persistence. See GH-2318
        envelope.Store ??= _store;

        if (forwardExternalDestinations && isForExternalEndpoint(envelope))
        {
            return await forwardAsync(envelope).ConfigureAwait(false);
        }

        if (_executors.ExpandIfSeveralHandlerTypes(envelope) is { } copies)
        {
            return await expandAsync(envelope, copies).ConfigureAwait(false);
        }

        if (envelope.Message == null && envelope.Serializer == null)
        {
            // A scheduled send to a transport that cannot schedule natively is wrapped in an envelope of its own
            envelope.Serializer = envelope.ContentType == TransportConstants.SerializedEnvelope
                ? EnvelopeReaderWriter.Instance
                : _runtime.Options.DetermineSerializer(envelope);
        }

        // GH-7172. The envelope was loaded from its inbox row. A handler's own transaction has to mark that row as handled:
        // inserting a second one for the same id fails on the primary key and rolls the handler's work back
        envelope.WasPersistedInInbox = true;

        var channel = new DurabilityPassChannelCallback(this, envelope.Store);
        await invokeAsync(envelope, channel, token).ConfigureAwait(false);

        return channel.Settled ? InboxExecutionOutcome.Settled : InboxExecutionOutcome.Failed;
    }

    // A due scheduled send to an endpoint that schedules natively, like a database queue, is parked in the inbox
    // under that endpoint's address, unwrapped. The other modes' scheduled job hands such a row over to the
    // endpoint when there is no listener for it (WolverineRuntime.HandOverAsync). Executing it here would handle
    // it locally instead, or drop it when this application has no handler for it
    private bool isForExternalEndpoint(Envelope envelope)
    {
        if (envelope.Destination == null || envelope.Destination.Scheme == TransportConstants.Local) return false;
        if (envelope.ContentType == TransportConstants.SerializedEnvelope) return false;

        // A scheduled retry of a message this application received from that endpoint is handled here
        var endpoint = _runtime.Options.Transports.TryGetEndpoint(envelope.Destination);
        if (endpoint == null || endpoint.IsListener) return false;

        // Only a sender that schedules natively parks an unwrapped scheduled send under the endpoint's address. Any
        // other scheduled send is wrapped in a scheduled-envelope bound for the durable local queue
        try
        {
            return _runtime.Endpoints.GetOrBuildSendingAgent(envelope.Destination).SupportsNativeScheduledSend;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // In the order HandOverAsync uses (GH-4824): the outbox row first, so the message is never only in flight,
    // then the inbox row retired before the send, so a listener on that address never finds the id in its inbox
    // and drops the delivered message as a duplicate (GH-4316). Then sent inline, as nothing runs in the
    // background under ServerlessWithOutbox. A failed send leaves the outbox row for the outgoing recovery
    private async Task<InboxExecutionOutcome> forwardAsync(Envelope envelope)
    {
        ISendingAgent agent;
        try
        {
            agent = _runtime.Endpoints.GetOrBuildSendingAgent(envelope.Destination!);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to find a sending agent for due scheduled message {EnvelopeId} to {Destination}",
                envelope.Id, envelope.Destination);
            return InboxExecutionOutcome.Failed;
        }

        envelope.ScheduledTime = null;

        bool stored;
        try
        {
            stored = await agent.TryStoreOutgoingAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to move due scheduled message {EnvelopeId} to the outbox for {Destination}",
                envelope.Id, envelope.Destination);
            return InboxExecutionOutcome.Failed;
        }

        try
        {
            await envelope.Store!.Inbox.DeleteIncomingEnvelopeAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The message is in the outbox either way. A stranded inbox row is recoverable by hand
            _logger.LogError(e, "Unable to delete the inbox row of due scheduled message {EnvelopeId} after moving it to the outbox",
                envelope.Id);
        }

        var sender = agent switch
        {
            SendingAgent a => a.Sender,
            InlineSendingAgent a => a.Sender,
            ISender s => s,
            _ => null
        };

        if (sender == null || agent.Latched) return InboxExecutionOutcome.Settled;

        try
        {
            await sender.SendToBrokerAsync(envelope).ConfigureAwait(false);
            _runtime.MessageTracking.Sent(envelope);
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Unable to send due scheduled message {EnvelopeId} to {Destination}. It is left in the outbox for a later durability pass",
                envelope.Id, envelope.Destination);
            return InboxExecutionOutcome.Settled;
        }

        if (stored)
        {
            try
            {
                await envelope.Store!.Outbox.DeleteOutgoingAsync(envelope).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Already sent, so the worst case is a duplicate send by a later pass
                _logger.LogError(e, "Unable to delete the outbox row of due scheduled message {EnvelopeId} after sending it",
                    envelope.Id);
            }
        }

        return InboxExecutionOutcome.Settled;
    }

    // A message type with several handler types has no single chain to run the row in, and there are no local queues in
    // this mode to relay it to. The row is replaced by one incoming row per handler type, owned by any node, which the
    // pass then runs like any other: each one is retried, rescheduled or dead-lettered on its own, as it would be on that
    // handler type's local queue. The copies are stored before the original is retired, and their ids are derived from
    // the original's, so a pass that dies in between expands the original again into the rows it already stored
    private async Task<InboxExecutionOutcome> expandAsync(Envelope envelope, IReadOnlyList<Envelope> copies)
    {
        var inbox = envelope.Store!.Inbox;

        // GH-6583. The original is "executed" by turning it into its copies, which message tracking has to see, as it
        // does for a partitioned slot's expansion (PartitionedGroupExecutor). Otherwise a tracked session waits on the
        // original for good and never learns of the copies the pass runs next
        var tracker = _runtime.MessageTracking;
        tracker.ExecutionStarted(envelope);

        try
        {
            foreach (var copy in copies)
            {
                copy.Store = envelope.Store;
                copy.Status = EnvelopeStatus.Incoming;
                copy.OwnerId = TransportConstants.AnyNode;
                copy.ScheduledTime = null;

                if (copy.Data == null || copy.Data.Length == 0)
                {
                    var serializer = envelope.Serializer ?? _runtime.Options.DetermineSerializer(envelope);
                    copy.Serializer = serializer;
                    copy.Data = serializer.Write(copy);
                }

                try
                {
                    await inbox.StoreIncomingAsync(copy).ConfigureAwait(false);
                }
                catch (DuplicateIncomingEnvelopeException)
                {
                    // Stored by an earlier pass that did not get to retire the original
                }
            }

            await inbox.MarkIncomingEnvelopeAsHandledAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            tracker.ExecutionFinished(envelope, e);
            _logger.LogError(e,
                "Unable to replace inbox message {EnvelopeId} ({MessageType}) with one row per handler type in a durability pass. It is left in the inbox for a later pass",
                envelope.Id, envelope.MessageType);
            return InboxExecutionOutcome.Failed;
        }

        foreach (var copy in copies) tracker.Sent(copy);
        tracker.ExecutionFinished(envelope);

        // The original is done with: its row is marked handled, and the copies carry on
        tracker.MessageSucceeded(envelope);

        return InboxExecutionOutcome.Expanded;
    }

    // Retries from the error policies (RetryNow, RetryWithCooldown) come back through here by way of the
    // channel's Pipeline, so they get the same inline flush as the first attempt
    Task IHandlerPipeline.InvokeAsync(Envelope envelope, IChannelCallback channel)
    {
        return invokeAsync(envelope, (DurabilityPassChannelCallback)channel, _runtime.Cancellation);
    }

    Task IHandlerPipeline.InvokeAsync(Envelope envelope, IChannelCallback channel, Activity activity)
    {
        return invokeAsync(envelope, (DurabilityPassChannelCallback)channel, _runtime.Cancellation);
    }

    ValueTask<IContinuation> IHandlerPipeline.TryDeserializeEnvelope(Envelope envelope)
    {
        return _runtime.Pipeline.TryDeserializeEnvelope(envelope);
    }

    private async Task invokeAsync(Envelope envelope, DurabilityPassChannelCallback channel,
        CancellationToken token)
    {
        var activity = WolverineTracing.StartExecuting(envelope);
        var context = _runtime.ExecutionPool.Get();
        context.ReadEnvelope(envelope, channel);

        try
        {
            var continuation = await executeAsync(context, envelope, token).ConfigureAwait(false);

            if (continuation is MessageSucceededContinuation)
            {
                // Cascading messages go out inline, before the row is marked as handled
                await context.SendAllOutgoingMessagesInlineFromPipelineAsync().ConfigureAwait(false);
                await context.CompleteAsync().ConfigureAwait(false);
                context.CompletionTrackerFor(_runtime).MessageSucceeded(envelope);
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                await continuation.ExecuteAsync(context, _runtime, _runtime.DurabilitySettings.Clock.GetUtcNow(), activity)
                    .ConfigureAwait(false);

                // A failure acknowledgement or Fault<T> published by the error handling
                await context.SendAllOutgoingMessagesInlineFromPipelineAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Failure while executing inbox message {EnvelopeId} ({MessageType}) at {Destination} in a durability pass. It is left in the inbox for a later pass",
                envelope.Id, envelope.MessageType, envelope.Destination);
            _runtime.MessageTracking.MessageFailed(envelope, e);
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _runtime.Options.Tracking.RecordExceptionsOnSpans);
            channel.Fail();
        }
        finally
        {
            _runtime.ExecutionPool.Return(context);
            activity?.Stop();
        }
    }

    private async ValueTask<IContinuation> executeAsync(MessageContext context, Envelope envelope,
        CancellationToken token)
    {
        if (envelope.IsExpired())
        {
            return new DiscardEnvelope(new EnvelopeExpiredException(envelope));
        }

        if (envelope.Message == null)
        {
            // Records the receipt as well
            var deserialized = await _runtime.Pipeline.TryDeserializeEnvelope(envelope).ConfigureAwait(false);
            if (deserialized is not NullContinuation) return deserialized;
        }
        else if (!envelope.WasTrackedAsReceived)
        {
            envelope.WasTrackedAsReceived = true;
            _runtime.MessageTracking.Received(envelope);
        }

        // An unhandled message type gets a NoHandlerExecutor, which answers with the missing handler policy
        var executor = _executors.For(envelope);
        return await executor.ExecuteAsync(context, token).ConfigureAwait(false);
    }
}

/// <summary>
///     Settles an inbox row executed by a durability pass in place of a listener's ack
/// </summary>
internal class DurabilityPassChannelCallback : IChannelCallback
{
    private readonly IMessageStore _store;
    private bool _failed;
    private bool _completed;

    public DurabilityPassChannelCallback(IHandlerPipeline pipeline, IMessageStore store)
    {
        Pipeline = pipeline;
        _store = store;
    }

    public IHandlerPipeline? Pipeline { get; }

    // Anything but a requeue or a blow up settled the row: handled, discarded, dead lettered or rescheduled
    public bool Settled => _completed || !_failed;

    public async ValueTask CompleteAsync(Envelope envelope)
    {
        await _store.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope).ConfigureAwait(false);
        _completed = true;
    }

    // Requeue has no queue to go to, so the row stays for a later pass
    public ValueTask DeferAsync(Envelope envelope)
    {
        _failed = true;
        return ValueTask.CompletedTask;
    }

    public void Fail()
    {
        if (!_completed) _failed = true;
    }
}
