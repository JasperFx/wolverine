using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Runtime;

/// <summary>
///     GH-6551. What the code generated around a chain's commit calls when the commit fails and an
///     <c>OnCommitFailed</c> method is about to run. Public only for generated code.
/// </summary>
public static class CommitFailures
{
    /// <summary>
    ///     A message handler: discard everything the failed unit of work queued in its outbox, so none of it is sent,
    ///     and buffer what <c>OnCommitFailed</c> returns instead, to be sent when the handler completes
    /// </summary>
    public static ValueTask ResetAfterFailedCommitAsync(MessageContext context)
    {
        return context.ResetForInlineRetryAsync();
    }

    /// <summary>
    ///     An HTTP endpoint: discard everything the failed unit of work queued in its outbox, so none of it is sent. With
    ///     the failed transaction gone, what <c>OnCommitFailed</c> returns as messages is sent straight away, before the
    ///     endpoint answers.
    /// </summary>
    public static ValueTask ResetAfterFailedCommitWithoutAnEnvelopeAsync(MessageContext context)
    {
        return context.ClearAllAsync();
    }

    /// <summary>
    ///     GH-7098. The commit of an HTTP endpoint, or of an outbox the application enrolled itself, reported an error. It
    ///     may have applied all the same, and its outgoing messages are then in the message store, owned by this node,
    ///     with nothing left to send them. Has the store asked for them in the background, and changes nothing else: the
    ///     caller lets the exception go on
    /// </summary>
    public static void RememberUnconfirmedMessages(MessageContext context)
    {
        context.RememberUnconfirmedOutgoing();
    }

    /// <summary>
    ///     A message handler's <c>OnCommitFailed</c> runs once, on the final attempt: true unless the handler's error
    ///     policies will try the message again (an inline retry, a requeue or a scheduled retry)
    /// </summary>
    public static bool IsFinalAttempt(Exception exception, MessageContext context)
    {
        var envelope = context.Envelope;
        if (envelope?.Message == null) return true;

        var handlers = context.Runtime.Options.HandlerGraph;
        var chain = handlers.ChainFor(envelope.Message.GetType());
        var rules = chain?.Failures.CombineRules(handlers.Failures) ?? handlers.Failures;

        // A copy, so asking cannot disturb the envelope the real decision is made on
        var probe = new Envelope { Attempts = envelope.Attempts, Message = envelope.Message };

        if (context.Channel is InvocationCallback)
        {
            return rules.TryFindInlineContinuation(exception, probe) == null;
        }

        return !retries(rules.DetermineExecutionContinuation(exception, probe));
    }

    private static bool retries(IContinuation continuation)
    {
        return continuation switch
        {
            RetryInlineContinuation or RequeueContinuation or ScheduledRetryContinuation or DoThenRetryContinuation => true,
            CompositeContinuation composite => composite.Inner.Any(retries),
            _ => false
        };
    }
}
