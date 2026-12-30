using System.Diagnostics;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Actors;

/// <summary>
///     GH-6939. Ask an actor a question through its mailbox
/// </summary>
public static class ActorAskExtensions
{
    /// <summary>
    ///     Ask an actor through its mailbox and wait for its answer: the message waits its turn behind the actor's other
    ///     messages, runs against the copy of the actor in memory on the node that owns it, and the answer is sent back
    ///     once the actor's state was saved. The message names its actor the way a sent message does. Unlike
    ///     <c>InvokeAsync()</c>, which runs an actor's message inline outside its mailbox
    /// </summary>
    /// <param name="timeout">
    ///     How long to wait. When null, <see cref="ActorOptions.DefaultAskTimeout" />, and 10 seconds more when another node
    ///     owns the actor and the nodes talk to each other through the database control queue
    /// </param>
    /// <exception cref="ActorAskTimeoutException">No answer in time</exception>
    /// <exception cref="ActorAskRefusedException">Refused without being run</exception>
    /// <exception cref="ActorAskFailedException">The actor's handler failed</exception>
    public static async Task<T> AskActorAsync<T>(this IMessageBus bus, object message, TimeSpan? timeout = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(message);

        var messageBus = bus as MessageBus ?? throw new ArgumentOutOfRangeException(nameof(bus),
            $"{bus.GetType().FullNameInCode()} cannot ask an actor; use the IMessageBus Wolverine provides");
        var runtime = messageBus.Runtime as WolverineRuntime ??
                      throw new InvalidOperationException("Asking an actor needs a running Wolverine application");
        var actors = runtime.Actors as ActorRuntime ?? throw new InvalidOperationException("Actors are not turned on");

        if ((timeout ?? actors.Options.DefaultAskTimeout) <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "An ask needs a positive timeout");
        }

        var route = runtime.RoutingFor(message.GetType()).Routes.OfType<ActorMessageRoute>().FirstOrDefault()
                    ?? throw new ActorAskRefusedException(null, ActorAskRefusal.UnknownActorType,
                        $"{message.GetType().FullNameInCode()} is not handled by any actor type of this application");

        var localDurableQueue = runtime.Endpoints.GetOrBuildSendingAgent(TransportConstants.DurableLocalUri);
        var envelope = route.CreateForSending(message, new DeliveryOptions { TenantId = messageBus.TenantId },
            localDurableQueue, runtime, null);

        var target = envelope.ActorId ?? throw new InvalidActorException(
            $"{message.GetType().FullNameInCode()} does not carry the id of the actor it asks, so its actor cannot be found");

        // The actors waiting on this ask: those already waiting behind the message this handler runs, then the asker
        var incoming = (bus as MessageContext)?.Envelope;
        var asker = incoming?.ActorActivation as ActorActivation;
        var chain = new List<string>();
        if (asker != null)
        {
            if (IsAsk(incoming!)) chain.AddRange(ActorCallChain.Of(incoming!));
            chain.Add(asker.ActorUri);
        }

        if (chain.Contains(target))
        {
            throw new ActorAskRefusedException(target, ActorAskRefusal.Cycle,
                $"actor {target} is already waiting on this chain of asks ({string.Join(" > ", chain)})");
        }

        if (chain.Count + 1 > actors.Options.MaxAskChainLength)
        {
            throw new ActorAskRefusedException(target, ActorAskRefusal.ChainTooLong,
                $"the chain of actors waiting on one another would be {chain.Count + 1} long, more than the {actors.Options.MaxAskChainLength} allowed ({nameof(ActorOptions)}.{nameof(ActorOptions.MaxAskChainLength)})");
        }

        ActorCallChain.Write(envelope.Headers, chain);
        envelope.Headers[EnvelopeConstants.ActorAskKey] = "true";
        envelope.ReplyRequested = typeof(T).ToMessageTypeName();
        envelope.ReplyUri = replyUriFor(envelope, target, runtime);
        var wait = WaitFor(timeout, actors.Options.DefaultAskTimeout, envelope.ReplyUri,
            runtime.Options.Transports.NodeControlEndpoint);
        envelope.DeliverWithin = wait;
        messageBus.TrackEnvelopeCorrelation(envelope, Activity.Current);
        envelope.ConversationId = envelope.Id;

        runtime.RegisterMessageType(typeof(T));
        var listener = listenFor<T>(envelope, target, runtime, wait, null, cancellation);

        // GH-6939 / 2.4: a handler waiting on an ask gives its slot's permit back while it waits, so handlers waiting on
        // actors of their own slot cannot stall the slot. Its own mailbox stays blocked
        var mailbox = asker?.Slot.Mailbox;
        mailbox?.ReleasePermit();
        try
        {
            // Now, not when the asker's own transaction commits, and persisted as any message sent outside a transaction
            // is. An ask recovered later has expired by then, and is thrown away
            await envelope.StoreAndForwardAsync().ConfigureAwait(false);
            return await listener.Task.ConfigureAwait(false);
        }
        finally
        {
            if (mailbox != null) await mailbox.TakePermitAsync().ConfigureAwait(false);
        }
    }

    // GH-7088. A quiet node reads its database control queue every 5 seconds, as long as the default wait, so an ask of an
    // actor on another node could time out with its answer already written. The default leaves room for a wait like that at
    // each end. A timeout the caller gave is the caller's
    internal static TimeSpan WaitFor(TimeSpan? timeout, TimeSpan defaultTimeout, Uri? replyUri, Endpoint? controlEndpoint)
    {
        if (timeout != null) return timeout.Value;

        return replyUri != TransportConstants.RepliesUri && controlEndpoint is IPolledControlEndpoint polled
            ? defaultTimeout + polled.MaximumPollDelay + polled.MaximumPollDelay
            : defaultTimeout;
    }

    // Owned here: the answer comes back through the local replies queue. Owned elsewhere: through this node's control
    // endpoint, which every slot transport's owner can reach
    private static Uri replyUriFor(Envelope envelope, string target, WolverineRuntime runtime) =>
        envelope.Destination?.Scheme == TransportConstants.Local
            ? TransportConstants.RepliesUri
            : runtime.Options.Transports.NodeControlEndpoint?.Uri ?? envelope.ReplyUri ??
              throw new InvalidOperationException(
                  $"Actor {target} is owned by another node, and this node has no control endpoint for the answer to come back to. Asking an actor on another node needs DurabilityMode.Balanced");

    private static ActorAskListener<T> listenFor<T>(Envelope envelope, string target, WolverineRuntime runtime,
        TimeSpan wait, Func<Envelope, (bool Found, T Answer)>? read, CancellationToken cancellation)
    {
        var replies = runtime.Replies as ReplyTracker ??
                      throw new InvalidOperationException("Asking an actor needs Wolverine's own reply tracker");
        var listener = new ActorAskListener<T>(envelope, target, replies, wait, cancellation, read);
        replies.Register(listener);

        // A caller's token that was already cancelled completed the listener before it was registered
        if (listener.Task.IsCompleted) replies.Unregister(listener);
        return listener;
    }

    /// <summary>
    ///     GH-7088. Send the reply to an actor's pending request, given with the request's reply token, through the actor's
    ///     mailbox, and wait until it was handled or refused. An ask, so a paused actor refuses it and a failed handler is
    ///     answered with its failure, and the request is still pending after either. Unlike any other ask it takes an
    ///     acknowledgement for its answer, sent when the actor's transaction committed, and carries the request's id as a
    ///     handler's reply does
    /// </summary>
    internal static async Task<ActorReplyResult> ReplyAsync(ActorRuntime actors, ActorReplyToken token, ActorType type,
        string id, string? tenantId, object reply, TimeSpan? timeout, CancellationToken cancellation)
    {
        var runtime = actors.Runtime;
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "A reply needs a positive timeout");

        var route = runtime.RoutingFor(reply.GetType()).Routes.OfType<ActorMessageRoute>()
            .FirstOrDefault(x => x.ActorType == type);
        if (route == null) return ActorReplyTokens.Result(ActorReplyOutcome.WrongReplyType);

        var options = new DeliveryOptions { SagaId = id, TenantId = tenantId };
        options.Headers[EnvelopeConstants.ActorRequestIdKey] = token.RequestId.ToString();
        options.Headers[EnvelopeConstants.ActorReplyTokenExpiryKey] = token.ExpiresAt.ToUnixTimeMilliseconds().ToString();
        options.Headers[EnvelopeConstants.ActorAskKey] = "true";

        var localDurableQueue = runtime.Endpoints.GetOrBuildSendingAgent(TransportConstants.DurableLocalUri);
        var envelope = route.CreateForSending(reply, options, localDurableQueue, runtime, null);
        if (envelope.ActorId != token.Actor)
        {
            throw new ArgumentException(
                $"The {reply.GetType().FullNameInCode()} carries the id of another actor ({envelope.ActorId}) than the one whose request it answers ({token.Actor}). A reply needs no id of its own",
                nameof(reply));
        }

        envelope.AckRequested = true;
        new MessageBus(runtime).TrackEnvelopeCorrelation(envelope, Activity.Current);
        envelope.ConversationId = envelope.Id;
        envelope.ReplyUri = replyUriFor(envelope, token.Actor, runtime);

        // The answer from another node may wait for this node's next poll of its control queue, and the caller is somebody
        // whose reply was handled: the default leaves room for it
        var wait = timeout ?? actors.Options.DefaultAskTimeout;
        if (timeout == null && envelope.ReplyUri != TransportConstants.RepliesUri &&
            runtime.Options.Transports.NodeControlEndpoint is IPolledControlEndpoint polled)
        {
            wait += polled.MaximumPollDelay;
        }

        envelope.DeliverWithin = wait;

        var listener = listenFor(envelope, token.Actor, runtime, wait, readReplyAnswer, cancellation);
        await envelope.StoreAndForwardAsync().ConfigureAwait(false);
        return await listener.Task.ConfigureAwait(false);
    }

    // Anything else (a paused actor, a failed handler) is left to the listener, as for any ask
    private static (bool Found, ActorReplyResult Answer) readReplyAnswer(Envelope envelope)
    {
        if (envelope.Message is Acknowledgement) return (true, ActorReplyTokens.Result(ActorReplyOutcome.Accepted));

        return envelope.HasHeaders &&
               envelope.Headers.TryGetValue(EnvelopeConstants.ActorAskRefusedKey, out var reason) &&
               Enum.TryParse<ActorReplyOutcome>(reason, out var outcome)
            ? (true, ActorReplyTokens.Result(outcome))
            : (false, null!);
    }

    internal static bool IsAsk(Envelope envelope) =>
        envelope.HasHeaders && envelope.Headers.ContainsKey(EnvelopeConstants.ActorAskKey);

    /// <summary>
    ///     The error handling of every actor message: an ask that failed is answered with the failure and completed, never
    ///     retried beyond the one retry after a stale copy, never dead-lettered. One that was stopped at its caller's
    ///     deadline is completed without an answer, and the caller reports the timeout. Any other message is left to the
    ///     rules after this one
    /// </summary>
    internal static FailureRule FailureRule()
    {
        var rule = new FailureRule(new AlwaysMatches());
        rule.InfiniteSource = AskFailureSource.Instance;
        return rule;
    }

    private sealed class AskFailureSource : IContinuationSource
    {
        public static readonly AskFailureSource Instance = new();

        public string Description => "Answer a failed actor ask with its failure";

        public IContinuation? Build(Exception ex, Envelope envelope)
        {
            if (!IsAsk(envelope)) return null;

            // The caller has stopped waiting, so a retry would be for nobody
            if (envelope.ActorAskDeadlinePassed) return new AskFailedContinuation(ex, false);

            // The one retry against a fresh load after a stale copy fails the version check
            if (ex is ConcurrencyException && envelope.Attempts <= 1) return RetryInlineContinuation.Instance;

            return new AskFailedContinuation(ex, true);
        }
    }

    private sealed class AskFailedContinuation(Exception exception, bool answer) : IContinuation
    {
        public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
            Activity? activity)
        {
            try
            {
                if (answer && lifecycle is MessageContext context)
                {
                    await context.SendActorAskFailureAsync(EnvelopeConstants.ActorAskFailedKey, "true",
                        $"{exception.GetType().Name}: {exception.Message}").ConfigureAwait(false);
                }

                await lifecycle.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                runtime.Logger.LogError(e, "Failure while answering a failed actor ask");
            }
            finally
            {
                if (lifecycle.Envelope is { } envelope)
                {
                    lifecycle.CompletionTrackerFor(runtime).DiscardedEnvelope(envelope, exception);
                }
            }
        }
    }
}

/// <summary>GH-6939. Waits for the answer to one ask, and tells a refused, a failed and a timed-out ask apart</summary>
internal sealed class ActorAskListener<T> : IReplyListener
{
    private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _timeout;
    private readonly ReplyTracker _parent;
    private readonly string _actor;
    private readonly TimeSpan _wait;
    private readonly string _messageType;

    // GH-7088. Tried before anything else, for an answer that is not a T itself
    private readonly Func<Envelope, (bool Found, T Answer)>? _read;

    public ActorAskListener(Envelope envelope, string actor, ReplyTracker parent, TimeSpan wait,
        CancellationToken cancellation, Func<Envelope, (bool Found, T Answer)>? read = null)
    {
        RequestId = envelope.Id;
        _read = read;
        _actor = actor;
        _parent = parent;
        _wait = wait;
        _messageType = envelope.MessageType ?? envelope.Message?.GetType().Name ?? "the ask";

        // Every field onTimeout reads is set before a token can call it (GH-3781)
        _timeout = new CancellationTokenSource(wait);
        _timeout.Token.Register(onTimeout);
        cancellation.Register(onCancelled);
    }

    public Guid RequestId { get; }

    public Task<T> Task => _completion.Task;

    public void Complete(Envelope envelope)
    {
        if (_read?.Invoke(envelope) is { Found: true } read)
        {
            _completion.TrySetResult(read.Answer);
            _parent.Unregister(this);
            return;
        }

        switch (envelope.Message)
        {
            case T answer:
                _completion.TrySetResult(answer);
                break;
            case FailureAcknowledgement failure when envelope.HasHeaders &&
                                                     envelope.Headers.TryGetValue(EnvelopeConstants.ActorAskRefusedKey,
                                                         out var reason):
                _completion.TrySetException(new ActorAskRefusedException(_actor,
                    Enum.TryParse<ActorAskRefusal>(reason, out var parsed) ? parsed : ActorAskRefusal.Paused,
                    failure.Message));
                break;
            case FailureAcknowledgement failure when envelope.HasHeaders &&
                                                     envelope.Headers.ContainsKey(EnvelopeConstants.ActorAskFailedKey):
                _completion.TrySetException(new ActorAskFailedException(_actor, failure.Message));
                break;
            case FailureAcknowledgement failure:
                _completion.TrySetException(new WolverineRequestReplyException(failure.Message));
                break;
            default:
                _completion.TrySetException(new WolverineRequestReplyException(
                    $"Actor {_actor} answered with {envelope.MessageType}, not {typeof(T).FullNameInCode()}"));
                break;
        }

        _parent.Unregister(this);
    }

    private void onTimeout()
    {
        _parent.Unregister(this);
        _completion.TrySetException(new ActorAskTimeoutException(_actor, _wait, _messageType));
    }

    private void onCancelled()
    {
        _parent.Unregister(this);
        _completion.TrySetCanceled();
    }

    public void Dispose() => _timeout.Dispose();
}
