using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;

namespace Wolverine.Actors;

/// <summary>
///     GH-6454. An actor's long-running step interrupted by the application stopping, or by this node giving the actor's
///     slot up once the drain gave up on it, never completes its message, however the handler returned. The executor
///     hands such a message to the slot's next owner instead of completing it or putting it through the error policies,
///     and the step runs again there from its own checkpoints. <c>IActorRegistry.CancelStepAsync()</c> and every other
///     failure, an explicit <c>[MessageTimeout]</c> included, are untouched
/// </summary>
internal static class InterruptedActorSteps
{
    /// <summary>
    ///     Whether the message ran a long-running step that was interrupted, and so must be handed to the slot's next owner.
    ///     Never once the message's own transaction marked it handled
    /// </summary>
    public static bool ShouldHandBack(Envelope envelope)
    {
        return envelope.ActorActivation is { } activation && envelope.Status != EnvelopeStatus.Handled &&
               activation.HoldsInterruptedStep();
    }
}

/// <summary>
///     GH-6454. Hands an interrupted step's message to the actor slot's next owner without completing it and without
///     counting the attempt
/// </summary>
internal sealed class HandBackInterruptedActorStep : IContinuation
{
    public static readonly HandBackInterruptedActorStep Instance = new();

    private HandBackInterruptedActorStep()
    {
    }

    public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        var envelope = lifecycle.Envelope!;

        // The executor counted this execution in as it started. The inbox row's attempts were never written, so the slot's
        // next owner starts from the same count; this only keeps a rerun on this node from counting it twice
        if (envelope.Attempts > 0) envelope.Attempts--;

        runtime.Logger.LogInformation(
            "The long-running step of message {EnvelopeId} ({MessageType}) at {Uri} was interrupted, so the message is left for the actor slot's next owner. See GH-6454",
            envelope.Id, envelope.MessageType, envelope.Destination);

        // An actor's mailbox only runs on a durable local queue. A reminder's envelope runs on a channel of its own, and
        // the reminder, which nothing advanced, is delivered again by the slot's next owner
        if (lifecycle is MessageContext { Channel: DurableReceiver receiver })
        {
            await receiver.HandBackAsync(envelope).ConfigureAwait(false);
        }
    }
}
