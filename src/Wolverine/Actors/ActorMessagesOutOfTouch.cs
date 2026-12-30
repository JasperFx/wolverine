using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;

namespace Wolverine.Actors;

/// <summary>
///     GH-7105. A message that was running while its node was frozen, or cut off from the message store, fails its version check
///     when another node has taken the actor's slot over. Retried here it would run next to the new owner and most likely lose
///     again, and then be dead-lettered. So it goes back in front of its actor's mailbox, which is held until this node knows
///     whether it still owns the slot, and runs then: here, or on the slot's new owner
/// </summary>
internal static class ActorMessagesOutOfTouch
{
    public static bool ShouldPutBack(Envelope envelope, Exception exception)
    {
        return envelope.ActorActivation is { } activation && envelope.Status != EnvelopeStatus.Handled &&
               activation.FailedOutOfTouch(exception);
    }
}

/// <summary>
///     GH-7105. Puts a message back in front of its actor's mailbox without completing it and without counting the attempt
/// </summary>
internal sealed class PutBackActorMessage : IContinuation
{
    public static readonly PutBackActorMessage Instance = new();

    private PutBackActorMessage()
    {
    }

    public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        var envelope = lifecycle.Envelope!;

        // As in HandBackInterruptedActorStep: the inbox row's attempts were never written
        if (envelope.Attempts > 0) envelope.Attempts--;

        runtime.Logger.LogInformation(
            "Message {EnvelopeId} ({MessageType}) of actor {Actor} failed while this node did not know whether it still owns the actor's slot, so it waits until that is known. See GH-7105",
            envelope.Id, envelope.MessageType, envelope.ActorId);

        // An actor's mailbox only runs on a durable local queue. A reminder's envelope runs on a channel of its own: nothing
        // advanced the reminder, so it is delivered again by whoever owns the slot
        if (lifecycle is not MessageContext { Channel: DurableReceiver receiver }) return;

        if (envelope.ActorActivation!.PutBack(envelope))
        {
            receiver.WaitToStartAgain(envelope);
        }
        else
        {
            // The slot is gone from this node already, and its drain has handed the rows back or is about to
            await receiver.HandBackAsync(envelope).ConfigureAwait(false);
        }
    }
}
