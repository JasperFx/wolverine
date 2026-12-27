using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Actor mailboxes")]
public class actor_mailboxes : ActorSpec, IClassFixture<ActorSpecHost>, IDisposable
{
    private readonly Guid theParcel = Guid.NewGuid();
    private readonly Guid theOtherParcel;

    public actor_mailboxes(ActorSpecHost app) : base(app)
    {
        theOtherParcel = IdInTheSameSlotAs(typeof(Parcel), theParcel);
    }

    // Whatever customs still holds finishes once its specification is over
    public void Dispose() => Customs.ReleaseAll();

    [BobcatSpec(Rule = "Each actor processes its own messages strictly one at a time, in order, whatever else its slot is doing")]
    public async Task each_actor_handles_its_own_messages_in_order()
    {
        await GivenReceived(new ShipParcel(theParcel, "Austin"));
        await GivenReceived(new ShipParcel(theOtherParcel, "Boston"));
        GivenInTheSameSlot(theParcel, theOtherParcel);

        await WhenTracked(
            "scans at Memphis, Dallas and Austin are sent to one parcel and scans at Chicago, Albany and Boston to the other, turn and turn about",
            async bus =>
            {
                await bus.SendAsync(new ScanParcel(theParcel, "Memphis"));
                await bus.SendAsync(new ScanParcel(theOtherParcel, "Chicago"));
                await bus.SendAsync(new ScanParcel(theParcel, "Dallas"));
                await bus.SendAsync(new ScanParcel(theOtherParcel, "Albany"));
                await bus.SendAsync(new ScanParcel(theParcel, "Austin"));
                await bus.SendAsync(new ScanParcel(theOtherParcel, "Boston"));
            });

        await ThenParcelScans(theParcel, "Memphis", "Dallas", "Austin");
        await ThenParcelScans(theOtherParcel, "Chicago", "Albany", "Boston");
    }

    [BobcatSpec(Rule = "A slow actor never holds up any other actor, not even one in the same slot")]
    public async Task a_slow_actor_does_not_hold_up_another_actor_in_the_same_slot()
    {
        await GivenReceived(new ShipParcel(theParcel, "Austin"));
        await GivenReceived(new ShipParcel(theOtherParcel, "Boston"));
        GivenInTheSameSlot(theParcel, theOtherParcel);
        await GivenHeldByCustoms(theParcel);

        await WhenReceived(new ScanParcel(theOtherParcel, "Chicago"));

        await ThenParcelScans(theOtherParcel, "Chicago");
        await ThenParcelNotInspected(theParcel);
    }

    [BobcatSpec(Rule = "If a message for an actor fails, Wolverine throws away the copy in memory, and the retry loads the actor from the database again")]
    public async Task a_failed_message_throws_away_the_copy_in_memory()
    {
        await GivenReceived(new ShipParcel(theParcel, "Austin"));

        // The first attempt reroutes the copy in memory and then fails, so a retry against that copy would reroute twice
        await WhenReceived(new RerouteParcel(theParcel, "Boston"));

        ThenRetried();
        await ThenParcelRerouted(theParcel, 1, "Boston");
    }

    [BobcatSpec(Rule = "If something outside the actor's mailbox changed the actor, the version check fails, the stale copy is thrown away, and Wolverine retries the message once against a fresh load")]
    public async Task a_change_from_outside_the_mailbox_is_caught_by_the_version_check()
    {
        await GivenReceived(new ShipParcel(theParcel, "Austin"));
        await GivenReceived(new ScanParcel(theParcel, "Memphis"));
        await GivenScannedOutsideTheMailbox(theParcel, "Dallas");

        await WhenReceived(new ScanParcel(theParcel, "Austin"));

        ThenRetried();
        await ThenParcelScans(theParcel, "Memphis", "Dallas", "Austin");
    }
}
