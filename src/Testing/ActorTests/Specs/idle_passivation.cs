using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// Visitors have an idle timeout of 10 minutes in this application; parcels have none
[BobcatFeature("Idle passivation")]
public class idle_passivation(LifecycleSpecHost app) : ActorSpec(app), IClassFixture<LifecycleSpecHost>, IAsyncDisposable
{
    private readonly Guid theVisitor = Guid.NewGuid();
    private readonly Guid theParcel = Guid.NewGuid();

    // No specification leaves a slot without an owner behind
    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "An idle timeout passivates actors of that type after they've sat idle that long, and a passivated actor stays registered")]
    public async Task an_actor_idle_for_its_timeout_is_passivated()
    {
        await GivenReceived(new Visit(theVisitor));

        await WhenIdleFor(typeof(Visitor), theVisitor, 10);

        ThenNotInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Passivated);
        await ThenVisits(theVisitor, 1);
    }

    [BobcatSpec(Rule = "An actor that has sat idle for less than its type's idle timeout stays in memory")]
    public async Task an_actor_idle_for_less_than_its_timeout_stays_in_memory()
    {
        await GivenReceived(new Visit(theVisitor));

        await WhenIdleFor(typeof(Visitor), theVisitor, 9);

        ThenInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "Idle time is counted from the actor's last message")]
    public async Task a_message_starts_the_idle_time_again()
    {
        await GivenReceived(new Visit(theVisitor));
        await GivenIdleFor(typeof(Visitor), theVisitor, 9);
        await GivenReceived(new Visit(theVisitor));

        await WhenIdleFor(typeof(Visitor), theVisitor, 9);

        ThenInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "A passivated actor's next message loads it again")]
    public async Task a_passivated_actor_is_loaded_by_its_next_message()
    {
        await GivenReceived(new Visit(theVisitor));
        await GivenIdleFor(typeof(Visitor), theVisitor, 10);

        await WhenReceived(new Visit(theVisitor));

        await ThenVisits(theVisitor, 2);
        ThenInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "By default every registered actor stays in memory, however long it sits idle")]
    public async Task an_actor_of_a_type_with_no_idle_timeout_stays_in_memory()
    {
        await GivenReceived(new ShipParcel(theParcel, "Austin"));

        await WhenIdleFor(typeof(Parcel), theParcel, 600);

        ThenInMemory(typeof(Parcel), theParcel);
        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "A slot that starts on a node loads its Active actors, those of a type with an idle timeout included")]
    public async Task the_next_owner_of_a_slot_loads_an_active_actor_of_a_type_with_an_idle_timeout()
    {
        await GivenReceived(new Visit(theVisitor));
        await GivenSlotGivenUp(typeof(Visitor), theVisitor);

        await WhenSlotGetsItsNextOwner(typeof(Visitor), theVisitor);

        ThenInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "A slot that starts on a node does not load a Passivated actor: it waits for its next message")]
    public async Task the_next_owner_of_a_slot_does_not_load_a_passivated_actor()
    {
        await GivenReceived(new Visit(theVisitor));
        await GivenIdleFor(typeof(Visitor), theVisitor, 10);
        await GivenSlotGivenUp(typeof(Visitor), theVisitor);

        await WhenSlotGetsItsNextOwner(typeof(Visitor), theVisitor);

        ThenNotInMemory(typeof(Visitor), theVisitor);
        await ThenRegisteredAs(typeof(Visitor), theVisitor, ActorStatus.Passivated);
    }
}
