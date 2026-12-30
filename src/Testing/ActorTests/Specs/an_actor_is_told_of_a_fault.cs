using ActorTests.Specs.Faults;
using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("An actor is told when a message it sent fails")]
[Collection<HostOf<an_actor_is_told_of_a_fault, BookingSpecHost>>]
public abstract class an_actor_is_told_of_a_fault(BookingSpecHost app) : ActorSpec(app)
{
    private readonly Guid theBooking = Guid.NewGuid();

    [BobcatRule("An actor with a Handle(Fault<T>) method is told when a T it sent is dead-lettered, even with fault events turned off")]
    public class a_dead_lettered_message(BookingSpecHost app) : an_actor_is_told_of_a_fault(app)
    {
        [BobcatSpec]
        public async Task a_booking_is_told_that_its_seat_request_was_dead_lettered()
        {
            // The dead letter is what this specification is about, not a failure of the act
            DeadLettersFailTheAct = false;

            await WhenReceived(new StartBooking(theBooking, "Z9"));

            ThenDeadLettered<ReserveSeat>();
            await ThenBookingWasToldOfTheFault(theBooking, 1, "Z9");
        }
    }

    [BobcatRule("An actor is told of a fault only when the message it sent is dead-lettered")]
    public class a_handled_message(BookingSpecHost app) : an_actor_is_told_of_a_fault(app)
    {
        [BobcatSpec]
        public async Task a_booking_whose_seat_request_succeeds_is_told_nothing()
        {
            await WhenReceived(new StartBooking(theBooking, "A1"));

            ThenHandled<ReserveSeat>();
            ThenNotDeadLettered<ReserveSeat>();
            await ThenBookingWasNotTold(theBooking);
        }
    }
}
