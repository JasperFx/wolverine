using Bobcat;
using Bobcat.Xunit;
using JasperFx.Resources;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("The actor registry")]
public class the_actor_registry(LifecycleSpecHost app) : ActorSpec(app), IClassFixture<LifecycleSpecHost>, IAsyncLifetime
{
    private readonly Guid theParcel = Guid.NewGuid();

    // Every specification here reads the whole registry, so each one starts with an empty one
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();
        await app.ForgetTrucksAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [BobcatSpec(Rule = "Wolverine records every actor in the registry right after its first successful message")]
    public async Task an_actor_is_registered_after_its_first_successful_message()
    {
        await WhenReceived(new RegisterTruck("TX-100"));

        await ThenTruckRegisteredAs("TX-100", ActorStatus.Active);
        await ThenQueryByAlias("truck", "TX-100");
    }

    [BobcatSpec(Rule = "An actor whose first message fails is not registered")]
    public async Task an_actor_whose_first_message_fails_is_not_registered()
    {
        // A parcel with no destination is refused by its Start method
        await WhenReceived(new ShipParcel(theParcel, ""));

        ThenRefusedWith<ParcelHasNoDestinationException>();
        await ThenNotRegistered(typeof(Parcel), theParcel);
    }

    [BobcatSpec(Rule = "ActorQuery filters by Alias, and lists actors by identity unless it is told otherwise")]
    public async Task a_query_filters_by_alias()
    {
        await GivenReceived(new RegisterTruck("TX-300"));
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new ShipParcel(theParcel, "Austin"));

        await WhenReceived(new RegisterTruck("TX-200"));

        await ThenQueryByAlias("truck", "TX-100", "TX-200", "TX-300");
    }

    [BobcatSpec(Rule = "ActorQuery filters by Status")]
    public async Task a_query_filters_by_status()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));
        await GivenReceived(new RegisterTruck("TX-300"));
        await GivenTruckPassivated("TX-200");

        await WhenReceived(new RetireTruck("TX-300"));

        await ThenQueryByStatus(ActorStatus.Active, "truck", "TX-100");
        await ThenQueryByStatus(ActorStatus.Passivated, "truck", "TX-200");
        await ThenQueryByStatus(ActorStatus.Completed, "truck", "TX-300");
    }

    [BobcatSpec(Rule = "IdPrefix keeps only the actors whose id starts with that text, matched literally: % and _ aren't wildcards")]
    public async Task a_query_filters_by_the_start_of_the_id()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));
        await GivenReceived(new RegisterTruck("TX_300"));
        await GivenReceived(new RegisterTruck("OK-100"));

        await WhenReceived(new RegisterTruck("50%-LOAD"));

        await ThenQueryByIdPrefix("truck", "TX-", "TX-100", "TX-200");
        await ThenQueryByIdPrefix("truck", "TX_", "TX_300");
        await ThenQueryByIdPrefix("truck", "50%", "50%-LOAD");
        await ThenQueryByIdPrefixIsEmpty("truck", "CA-");
    }

    [BobcatSpec(Rule = "OrderBy lists actors least recently active first, or most recently active first")]
    public async Task a_query_orders_by_last_activity()
    {
        await GivenReceived(new RegisterTruck("TX-200"));
        GivenMinutesLater(1);
        await GivenReceived(new RegisterTruck("TX-300"));
        GivenMinutesLater(1);

        await WhenReceived(new RegisterTruck("TX-100"));

        await ThenQueryLeastRecentlyActiveFirst("truck", "TX-200", "TX-300", "TX-100");
        await ThenQueryMostRecentlyActiveFirst("truck", "TX-100", "TX-300", "TX-200");
    }

    [BobcatSpec(Rule = "The registry stamps an actor's last activity from the application's clock when it records the actor")]
    public async Task last_activity_is_the_applications_time()
    {
        GivenTheClockReads("12:00");

        await WhenReceived(new ShipParcel(theParcel, "Austin"));

        await ThenLastActivityAt(typeof(Parcel), theParcel, "12:00");
    }

    // The registry's row is written when the actor is registered and when its status changes, not on every message
    [BobcatSpec(Rule = "A message an Active actor handles does not move its last activity in the registry")]
    public async Task a_later_message_does_not_move_the_last_activity()
    {
        GivenTheClockReads("12:00");
        await GivenReceived(new ShipParcel(theParcel, "Austin"));
        GivenMinutesLater(5);

        await WhenReceived(new ScanParcel(theParcel, "Memphis"));

        await ThenLastActivityAt(typeof(Parcel), theParcel, "12:00");
    }

    [BobcatSpec(Rule = "Each page comes back with the TotalCount of every actor that matches")]
    public async Task a_query_reads_a_page_at_a_time()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));

        await WhenReceived(new RegisterTruck("TX-300"));

        await ThenPage(1, "truck", 2, 3, "TX-100", "TX-200");
        await ThenPage(2, "truck", 2, 3, "TX-300");
    }

    [BobcatSpec(Rule = "CountAsync() says how many of each actor type have each status, Paused and Completed included, and lists no combination with no actors")]
    public async Task the_registry_counts_actors_by_type_and_status()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));
        await GivenReceived(new RegisterTruck("TX-300"));
        await GivenReceived(new RegisterTruck("TX-400"));
        await GivenReceived(new ShipParcel(theParcel, "Austin"));
        await GivenTruckPaused("TX-300", "its driver is ill");

        await WhenReceived(new RetireTruck("TX-400"));

        await ThenCount(2, ActorStatus.Active, "truck");
        await ThenCount(1, ActorStatus.Paused, "truck");
        await ThenCount(1, ActorStatus.Completed, "truck");
        await ThenCount(1, ActorStatus.Active, "parcel");
        await ThenCountsOnly("truck", ActorStatus.Active, ActorStatus.Completed, ActorStatus.Paused);
    }
}
