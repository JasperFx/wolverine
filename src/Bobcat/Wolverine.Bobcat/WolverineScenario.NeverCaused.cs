using System.Globalization;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Bobcat;

// GH-7068. ThenNeverCaused<T>(within): for a window after the act, no T is sent, published or handled, and no T is
// appended to a Marten, Polecat or Fisher store
public partial class WolverineScenario
{
    private static readonly MessageEventType[] NeverCausedEventTypes =
    [
        MessageEventType.Sent, MessageEventType.Received, MessageEventType.ExecutionStarted,
        MessageEventType.MessageSucceeded, MessageEventType.NoRoutes, MessageEventType.NoHandlers
    ];

    /// <summary>
    /// GH-7068. What the act's own tracked session recorded first, then a tracked session of its own over the window:
    /// whatever a message of the act sent, published or handled, and whatever a handler's event-store session
    /// committed, while the window was open. An envelope sent before the act started is an earlier specification's, and
    /// is not judged.
    /// </summary>
    protected override async Task judgeNeverCausedAsync(Type type, TimeSpan within)
    {
        var window = DescribeWindow(within);
        var tracking = trackActivity().Timeout(within + Timeout);

        if (HasActed)
        {
            if (!actCompleted()) return;

            if (LastAct.Session is { } actSession && firstOf(actSession, type, LastAct.OwnMessages) is { } byTheAct)
            {
                fail($"Expected no {nameOf(type)} for {window} after the act, but the act's own handling had one: {describe(byTheAct, "into the act")}");
                return;
            }

            if (LastAct.AllNewEvents.FirstOrDefault(x => type.IsInstanceOfType(x.Data)) is { } appendedByTheAct)
            {
                fail($"Expected no {nameOf(type)} for {window} after the act, but the act appended one: {DescribeNeverCausedEvent(appendedByTheAct)}");
                return;
            }

            if ((LastAct.Session as TrackedSession)?.StartedAt is { } actStarted && actStarted != DateTimeOffset.MinValue)
            {
                tracking.Session.IgnoreEnvelopesSentBefore(actStarted);
            }
        }
        else
        {
            // A When that is a step of its own, not an act: whatever it sent is watched however long ago it was sent
            tracking.Session.RecordEnvelopesFromBeforeTheSession();
        }

        // GH-6821. Real time: the window is a wait on real work, which a frozen application clock would never end
        var watched = await tracking.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => Task.Delay(within)));

        if (firstOf(watched, type, []) is { } inTheWindow)
        {
            fail($"Expected no {nameOf(type)} for {window}, but one came: {describe(inTheWindow, "into the window")}");
            return;
        }

        var appended = watched.AppendedEvents
            .SelectMany(commit => commit.Events.Select(e => (Commit: commit, Event: e)))
            .FirstOrDefault(x => type.IsInstanceOfType(x.Event.Data));
        if (appended.Event is { } inTheStore)
        {
            var by = appended.Commit.Envelope is { } envelope
                ? $", by the handling of {describeEnvelope(envelope)}"
                : "";
            fail($"Expected no {nameOf(type)} for {window}, but one was appended: {DescribeNeverCausedEvent(inTheStore)}{by}");
        }
    }

    // A message scheduled for later has not happened yet: only its delivery, when it comes due, counts. The act's own
    // message is what the specification sent, not what it caused
    private static EnvelopeRecord? firstOf(ITrackedSession session, Type type, IReadOnlyList<object> own)
        => session.AllRecordsInOrder()
            .Where(x => NeverCausedEventTypes.Contains(x.MessageEventType) && !x.WasScheduled &&
                        x.Message is { } m && type.IsInstanceOfType(m) &&
                        !own.Contains(m, ReferenceEqualityComparer.Instance))
            .MinBy(x => x.SessionTime);

    private static string describe(EnvelopeRecord record, string where)
    {
        var verb = record.MessageEventType switch
        {
            MessageEventType.Sent => "sent",
            MessageEventType.Scheduled => "scheduled",
            MessageEventType.Received => "received",
            MessageEventType.NoRoutes => "published with no subscriber",
            MessageEventType.NoHandlers => "received with no handler",
            _ => "handled"
        };

        var seconds = (record.SessionTime / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        return $"{ScenarioValues.DescribeAll([record.Message!])} was {verb} {seconds} seconds {where}, " +
               $"in {describeEnvelope(record.Envelope!)}";
    }

    private static string describeEnvelope(Envelope envelope)
        => $"envelope {envelope.Id} ({envelope.MessageType}" +
           (envelope.Destination is { } destination ? $" to {destination}" : "") + ")";
}
