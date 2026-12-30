using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// Trucks keep their completed rows for 30 days in this application; parcels keep nothing
[BobcatFeature("Keeping completed actors")]
[Collection<HostOf<keeping_completed_actors, LifecycleSpecHost>>]
public abstract class keeping_completed_actors(LifecycleSpecHost app) : ActorSpec(app), IAsyncLifetime
{
    // Trucks are known by fixed plates, so the ones an earlier run left behind go first
    public async ValueTask InitializeAsync() => await app.ForgetTrucksAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private readonly Guid theParcel = Guid.NewGuid();

    [BobcatRule("A completed actor's registry row is deleted")]
    public class not_kept_by_default(LifecycleSpecHost app) : keeping_completed_actors(app)
    {
        [BobcatSpec]
        public async Task a_completed_actor_leaves_the_registry()
        {
            await GivenReceived(new ShipParcel(theParcel, "Austin"));

            await WhenReceived(new DeliverParcel(theParcel));

            await ThenNotRegistered(typeof(Parcel), theParcel);
        }
    }

    [BobcatRule("KeepCompletedFor keeps the registry rows of completed actors of a type, as Completed, while their state is deleted")]
    public class kept_as_completed(LifecycleSpecHost app) : keeping_completed_actors(app)
    {
        [BobcatSpec]
        public async Task a_completed_actor_of_a_kept_type_stays_in_the_registry_as_completed()
        {
            await GivenReceived(new RegisterTruck("KEPT-100"));

            await WhenReceived(new RetireTruck("KEPT-100"));

            await ThenTruckRegisteredAs("KEPT-100", ActorStatus.Completed);
            await ThenNoTruckState("KEPT-100");
        }
    }

    [BobcatRule("A completed actor's row is kept for as long as KeepCompletedFor says")]
    public class kept_until_the_time_is_up(LifecycleSpecHost app) : keeping_completed_actors(app)
    {
        [BobcatSpec]
        public async Task a_completed_row_is_kept_until_its_time_is_up()
        {
            await GivenReceived(new RegisterTruck("KEPT-200"));
            await GivenReceived(new RetireTruck("KEPT-200"));

            await WhenDaysPass(29);

            await ThenTruckRegisteredAs("KEPT-200", ActorStatus.Completed);
        }
    }

    [BobcatRule("Each slot purges its own expired rows of completed actors")]
    public class purging_expired_rows(LifecycleSpecHost app) : keeping_completed_actors(app)
    {
        [BobcatSpec]
        public async Task a_completed_row_is_purged_when_its_time_is_up()
        {
            await GivenReceived(new RegisterTruck("KEPT-300"));
            await GivenReceived(new RetireTruck("KEPT-300"));

            await WhenDaysPass(31);

            await ThenTruckNotRegistered("KEPT-300");
        }
    }

    [BobcatRule("A control answers AlreadyCompleted for an actor that has already completed")]
    public class controlling_a_completed_actor(LifecycleSpecHost app) : keeping_completed_actors(app)
    {
        [BobcatSpec]
        public async Task stopping_a_completed_actor_answers_already_completed()
        {
            await GivenReceived(new RegisterTruck("KEPT-400"));
            await GivenReceived(new RetireTruck("KEPT-400"));

            await WhenTruckStopped("KEPT-400");

            ThenAnswered(ActorControlOutcome.AlreadyCompleted);
        }
    }
}
