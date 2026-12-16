using Microsoft.Extensions.Logging.Abstractions;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence;

// GH-6673: a message handler that stops on a missing required entity counts as a success, so the guard says on the
// envelope why nothing ran, for a tracked session's records to carry
public class entity_guard_records_why_it_stopped_6673
{
    [Fact]
    public void a_missing_entity_stops_and_says_why_on_the_envelope()
    {
        var envelope = new Envelope(new object());

        EntityIsNotNullGuard<Customer6673>.Assert(null!, NullLogger.Instance, "customer", envelope)
            .ShouldBe(HandlerContinuation.Stop);

        envelope.StoppedBecause.ShouldBe("the required Customer6673 ('customer') was not found");

        // Only a record made after the stop carries it
        new EnvelopeRecord(MessageEventType.MessageSucceeded, envelope, 0, null).StoppedBecause
            .ShouldBe("the required Customer6673 ('customer') was not found");
    }

    [Fact]
    public void a_found_entity_continues_and_says_nothing()
    {
        var envelope = new Envelope(new object());

        EntityIsNotNullGuard<Customer6673>.Assert(new Customer6673(), NullLogger.Instance, "customer", envelope)
            .ShouldBe(HandlerContinuation.Continue);

        envelope.StoppedBecause.ShouldBeNull();
        new EnvelopeRecord(MessageEventType.MessageSucceeded, envelope, 0, null).StoppedBecause.ShouldBeNull();
    }
}

public class Customer6673;
