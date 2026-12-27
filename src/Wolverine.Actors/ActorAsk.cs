using System.Diagnostics;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Actors;

/// <summary>
///     GH-6939. Why an ask through an actor's mailbox was refused without being run
/// </summary>
public enum ActorAskRefusal
{
    /// <summary>The actor asked is already waiting on this chain of asks (A asks B asks A, or A asks A)</summary>
    Cycle,

    /// <summary>The chain of actors waiting on one another would be longer than <see cref="ActorOptions.MaxAskChainLength" /></summary>
    ChainTooLong,

    /// <summary>The actor asked is paused. The ask is not kept, so it does not run after the actor is resumed</summary>
    Paused,

    /// <summary>The actor asked is parked by its failure budget (GH-6943). The ask is not kept</summary>
    Parked,

    /// <summary>The message is not handled by any actor type of this application</summary>
    UnknownActorType
}

/// <summary>
///     GH-6939. No answer came within the ask's timeout. The message may still have been handled, or be handled later
///     unless it expired first
/// </summary>
public class ActorAskTimeoutException : TimeoutException
{
    public ActorAskTimeoutException(string? actor, TimeSpan timeout, string messageType)
        : base($"No answer from actor {actor ?? "(unknown)"} to {messageType} within {timeout.TotalMilliseconds} ms")
    {
        Actor = actor;
        Timeout = timeout;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }

    public TimeSpan Timeout { get; }
}

/// <summary>
///     GH-6939. The ask was refused without being run: by the caller before anything was sent (a cycle, a chain that is
///     too long, a message no actor handles), or at once by the node that owns the actor (paused, parked)
/// </summary>
public class ActorAskRefusedException : WolverineRequestReplyException
{
    public ActorAskRefusedException(string? actor, ActorAskRefusal reason, string message)
        : base($"The ask to actor {actor ?? "(unknown)"} was refused ({reason}): {message}")
    {
        Actor = actor;
        Reason = reason;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }

    public ActorAskRefusal Reason { get; }
}

/// <summary>
///     GH-6939. The actor's handler failed the ask. Nothing it did was saved, and the ask is neither retried (beyond the
///     one retry after a stale copy of the actor) nor dead-lettered: the failure is the caller's to handle
/// </summary>
public class ActorAskFailedException : WolverineRequestReplyException
{
    public ActorAskFailedException(string? actor, string failure)
        : base($"The ask to actor {actor ?? "(unknown)"} failed: {failure}")
    {
        Actor = actor;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }
}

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
    /// <param name="timeout">How long to wait. <see cref="ActorOptions.DefaultAskTimeout" /> when null</param>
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

        var wait = timeout ?? actors.Options.DefaultAskTimeout;
        if (wait <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "An ask needs a positive timeout");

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
        envelope.DeliverWithin = wait;
        messageBus.TrackEnvelopeCorrelation(envelope, Activity.Current);
        envelope.ConversationId = envelope.Id;

        // Owned here: the answer comes back through the local replies queue. Owned elsewhere: through this node's control
        // endpoint, which every slot transport's owner can reach
        envelope.ReplyUri = envelope.Destination?.Scheme == TransportConstants.Local
            ? TransportConstants.RepliesUri
            : runtime.Options.Transports.NodeControlEndpoint?.Uri ?? envelope.ReplyUri ??
              throw new InvalidOperationException(
                  $"Actor {target} is owned by another node, and this node has no control endpoint for the answer to come back to. Asking an actor on another node needs DurabilityMode.Balanced");

        runtime.RegisterMessageType(typeof(T));
        var replies = runtime.Replies as ReplyTracker ??
                      throw new InvalidOperationException("Asking an actor needs Wolverine's own reply tracker");
        var listener = new ActorAskListener<T>(envelope, target, replies, wait, cancellation);
        replies.Register(listener);

        // A caller's token that was already cancelled completed the listener before it was registered
        if (listener.Task.IsCompleted) replies.Unregister(listener);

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

    internal static bool IsAsk(Envelope envelope) =>
        envelope.HasHeaders && envelope.Headers.ContainsKey(EnvelopeConstants.ActorAskKey);

    /// <summary>
    ///     The error handling of every actor message: an ask that failed is answered with the failure and completed, never
    ///     retried beyond the one retry after a stale copy, never dead-lettered. Any other message is left to the rules
    ///     after this one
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

            // The one retry against a fresh load after a stale copy fails the version check
            if (ex is ConcurrencyException && envelope.Attempts <= 1) return RetryInlineContinuation.Instance;

            return new AskFailedContinuation(ex);
        }
    }

    private sealed class AskFailedContinuation(Exception exception) : IContinuation
    {
        public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
            Activity? activity)
        {
            try
            {
                if (lifecycle is MessageContext context)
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

    public ActorAskListener(Envelope envelope, string actor, ReplyTracker parent, TimeSpan wait,
        CancellationToken cancellation)
    {
        RequestId = envelope.Id;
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
