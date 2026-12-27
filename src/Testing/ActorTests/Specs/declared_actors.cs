using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// actors.Declare(startMessage) names a well-known actor by the message that starts it. Every node declares the
// application's well-known actors as it starts
[BobcatFeature("Declared actors")]
public class declared_actors(LifecycleSpecHost app) : ActorSpec(app), IClassFixture<LifecycleSpecHost>, IAsyncLifetime
{
    // Trucks are known by fixed plates, so the ones an earlier run left behind go first
    public async ValueTask InitializeAsync() => await app.ForgetTrucksAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private readonly Guid theParcel = Guid.NewGuid();

    [BobcatSpec(Rule = "A declared actor is started by the message it was declared with when the application starts")]
    public async Task a_declared_actor_is_started_when_a_node_starts()
    {
        GivenDeclaredParcel(theParcel, "Austin");

        await WhenTracked("a node of the application starts, and declares its well-known actors", declareWellKnownActors);

        ThenHandled<ShipParcel>();
        await ThenParcelBoundFor(theParcel, "Austin");
        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Active);
        await ThenDeclared(typeof(Parcel), theParcel);
    }

    [BobcatSpec(Rule = "Each declared actor is started once, however many nodes start")]
    public async Task a_declared_actor_is_started_only_once()
    {
        GivenDeclaredParcel(theParcel, "Austin");
        await GivenANodeHasStarted();

        await WhenTracked("another node of the application starts, and declares its well-known actors", declareWellKnownActors);

        ThenTheActSucceeded();
        ThenNotHandled<ShipParcel>();
        await ThenParcelBoundFor(theParcel, "Austin");
    }

    [BobcatSpec(Rule = "A completed declared actor keeps a Completed row in the registry")]
    public async Task a_completed_declared_actor_keeps_a_completed_row()
    {
        GivenDeclaredParcel(theParcel, "Austin");
        await GivenANodeHasStarted();

        await WhenReceived(new DeliverParcel(theParcel));

        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Completed);
        await ThenNoSaga<Parcel>(theParcel);
    }

    [BobcatSpec(Rule = "Once a declared actor completes, it never runs again")]
    public async Task a_completed_declared_actor_never_runs_again()
    {
        GivenDeclaredParcel(theParcel, "Austin");
        await GivenANodeHasStarted();
        await GivenReceived(new DeliverParcel(theParcel));

        await WhenTracked("a node of the application starts again, and declares its well-known actors", declareWellKnownActors);

        ThenTheActSucceeded();
        ThenNotHandled<ShipParcel>();
        await ThenNoSaga<Parcel>(theParcel);
        await ThenRegisteredAs(typeof(Parcel), theParcel, ActorStatus.Completed);
    }

    [BobcatSpec(Rule = "A declared actor's Completed row is never purged, whatever KeepCompletedFor says")]
    public async Task a_declared_actors_completed_row_is_never_purged()
    {
        // Trucks keep their completed rows for 30 days in this application
        GivenDeclaredTruck("DEPOT-1");
        await GivenANodeHasStarted();
        await GivenReceived(new RegisterTruck("TX-900"));
        await GivenReceived(new RetireTruck("DEPOT-1"));
        await GivenReceived(new RetireTruck("TX-900"));

        await WhenDaysPass(31);

        await ThenTruckRegisteredAs("DEPOT-1", ActorStatus.Completed);
        await ThenTruckNotRegistered("TX-900");
    }
}
