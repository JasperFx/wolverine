using System.Diagnostics;
using JasperFx;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     The first error handling rule of every actor message, for what two owners of one slot do to its reminders. A
///     reminder another node has fired already is dropped: not retried, not dead-lettered and not a failure of the actor.
///     A version conflict means another writer saved the actor, and it may have changed the actor's reminders too, which
///     this slot only read when it started, so they are read again after the message. The conflict itself is left to the
///     rules after this one
/// </summary>
internal static class StaleReminders
{
    public static FailureRule Rule()
    {
        var rule = new FailureRule(new AlwaysMatches());
        rule.InfiniteSource = Source.Instance;
        return rule;
    }

    private sealed class Source : IContinuationSource
    {
        public static readonly Source Instance = new();

        public string Description => "Drop an actor reminder that another node has already fired";

        public IContinuation? Build(Exception ex, Envelope envelope)
        {
            if (ex is ConcurrencyException && envelope.ActorActivation is ActorActivation activation)
            {
                activation.RemindersMayBeStale = true;
            }

            return envelope.ActorReminderTick != null && StaleActorReminderException.IsCauseOf(ex)
                ? new DropReminder(ex)
                : null;
        }
    }

    private sealed class DropReminder(Exception exception) : IContinuation
    {
        public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
            Activity? activity)
        {
            // Nothing to acknowledge: a reminder's envelope never touched the inbox
            await lifecycle.CompleteAsync().ConfigureAwait(false);

            if (lifecycle.Envelope is not { } envelope) return;

            runtime.Logger.LogInformation(
                "Dropped a delivery of reminder {Reminder} of actor {Actor}: another node has already fired, replaced or cancelled it",
                envelope.ActorReminderTick?.Name, envelope.ActorId);
            lifecycle.CompletionTrackerFor(runtime).DiscardedEnvelope(envelope, exception);
        }
    }
}
