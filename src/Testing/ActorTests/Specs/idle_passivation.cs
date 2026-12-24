using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// Visitors have an idle timeout of 10 minutes in this application; parcels have none
[BobcatFeature("Idle passivation")]
public class idle_passivation(LifecycleSpecHost app) : ActorSpec(app), IClassFixture<LifecycleSpecHost>
{
    private readonly Guid theVisitor = Guid.NewGuid();
    private readonly Guid theParcel = Guid.NewGuid();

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
}
