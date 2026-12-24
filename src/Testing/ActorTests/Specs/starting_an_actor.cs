using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

[BobcatFeature("Starting an actor")]
public class starting_an_actor(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>
{
    private readonly Guid theParcel = Guid.NewGuid();
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theVisitor = Guid.NewGuid();

    [BobcatSpec(Rule = "An actor with a Start method is created by its starting message, registered and kept in memory")]
    public async Task the_starting_message_creates_the_actor()
    {
        await WhenReceived(new ShipParcel(theParcel, "Austin"));

        await ThenParcelBoundFor(theParcel, "Austin");
        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Active);
        ThenInMemory(typeof(Parcel), theParcel);
    }

    [BobcatSpec(Rule = "An actor with a Start method is only created by its starting message: any other message for an actor that doesn't exist fails")]
    public async Task another_message_does_not_create_the_actor()
    {
        await WhenReceived(new DeviceReading(theDevice, 20.5));

        ThenRefusedWith<UnknownSagaException>();
        await ThenNoSaga<Device>(theDevice);
        await ThenNotRegistered(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "A NotFound method handles a message for an actor that doesn't exist, and creates nothing")]
    public async Task a_not_found_method_handles_a_message_for_an_actor_that_does_not_exist()
    {
        await WhenReceived(new ScanParcel(theParcel, "Memphis"));

        ThenTheActSucceeded();
        await ThenTrailShowsUnknownParcel(theParcel, "Memphis");
        await ThenNoSaga<Parcel>(theParcel);
        await ThenNotRegistered(typeof(Parcel), theParcel);
    }

    [BobcatSpec(Rule = "With StartOrHandle, the first message for an id creates the actor, which is registered and kept in memory like any other")]
    public async Task the_first_message_activates_the_actor()
    {
        await WhenReceived(new Visit(theVisitor));

        await ThenVisits(theVisitor, 1);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Active);
        ThenInMemory(typeof(Visitor), theVisitor);
    }

    [BobcatSpec(Rule = "With StartOrHandle, every later message for that id reaches the same actor")]
    public async Task a_later_message_reaches_the_same_actor()
    {
        await GivenReceived(new Visit(theVisitor));

        await WhenReceived(new Visit(theVisitor));

        await ThenVisits(theVisitor, 2);
    }

    [BobcatSpec(Rule = "IActorRegistry.StartAsync() starts an actor through its own slot, and hands its identity back")]
    public async Task the_registry_starts_an_actor_and_hands_back_its_identity()
    {
        await WhenRegistryStartsParcel(theParcel, "Austin");

        ThenStartedIdentityIs("parcel", theParcel);
        await ThenParcelBoundFor(theParcel, "Austin");
        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Active);
    }
}
