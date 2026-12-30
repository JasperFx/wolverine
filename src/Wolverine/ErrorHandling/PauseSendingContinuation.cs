using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Transports.Sending;

namespace Wolverine.ErrorHandling;

/// <summary>
/// Continuation that pauses the sending agent for a specified duration, then automatically
/// resumes sending. Similar to PauseListenerContinuation but for outgoing message senders.
/// </summary>
internal class PauseSendingContinuation : IContinuation, IContinuationSource
{
    /// <param name="holdsMessage">True for a rule whose action is the pause itself: nothing else decides what happens to
    /// the message that could not be sent, so it waits for the end of the pause. False where the pause comes on top of
    /// another action, such as a move to the error queue, that has already dealt with the message</param>
    public PauseSendingContinuation(TimeSpan pauseTime, bool holdsMessage = false)
    {
        PauseTime = pauseTime;
        HoldsMessage = holdsMessage;
    }

    public TimeSpan PauseTime { get; }

    public bool HoldsMessage { get; }

    public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        var envelope = lifecycle.Envelope;
        if (envelope?.Destination == null)
        {
            return;
        }

        var agent = runtime.Endpoints.GetOrBuildSendingAgent(envelope.Destination);
        if (agent is SendingAgent sendingAgent)
        {
            activity?.AddEvent(new ActivityEvent(WolverineTracing.SendingPaused));

            await sendingAgent.PauseAsync(PauseTime);

            if (HoldsMessage) await sendingAgent.HoldUntilResumedAsync(envelope);
        }
        else
        {
            runtime.Logger.LogInformation(
                "Unable to pause sending agent for {Destination}.",
                envelope.Destination);
        }
    }

    public string Description => "Pause sending for " + PauseTime;

    public IContinuation Build(Exception ex, Envelope envelope)
    {
        return this;
    }
}
