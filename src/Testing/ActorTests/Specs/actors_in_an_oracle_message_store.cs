using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Oracle.ManagedDataAccess.Client;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

/// <summary>
///     GH-6954. The application of <see cref="ActorSpecHost" /> on an Oracle message store: the registry, the reminders
///     and the lightweight saga tables of its actors are in Oracle, and its slots are RabbitMQ queues
/// </summary>
public class OracleSpecHost : ActorSpecHost
{
    protected override string Schema => OracleActors.Schema;

    protected override IActorBackend Backend { get; } = new OracleActors();

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<Truck>(x => x.KeepCompletedFor = 30.Days());
    }

    /// <summary>Trucks are known by fixed plates, so a specification about trucks first forgets the ones left behind</summary>
    public async Task ForgetTrucksAsync()
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        await using var delete = conn.CreateCommand();
        delete.CommandText = $"delete from {Schema}.TRUCK_SAGA";
        try
        {
            await delete.ExecuteNonQueryAsync();
        }
        catch (OracleException e) when (e.Number == 942)
        {
            // ORA-00942: no truck has been saved yet
        }
    }
}

// GH-6954. The registry and reminders in an Oracle message store do what they do on PostgreSQL, SQL Server and MySQL.
// The registry itself is held to the same contract as every other message store's by MessageStoreCompliance
[BobcatFeature("Actors in an Oracle message store")]
[Trait(ActorBackends.Trait, ActorBackends.Oracle)] // CIActors starts no Oracle; CIActorsOracle runs this class
public class actors_in_an_oracle_message_store(OracleSpecHost app)
    : ActorSpec(app), IClassFixture<OracleSpecHost>, IAsyncLifetime
{
    private readonly Guid theParcel = Guid.NewGuid();
    private readonly Guid theDevice = Guid.NewGuid();

    // Every specification here reads the whole registry, so each one starts with an empty one
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();
        await app.ForgetTrucksAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [BobcatSpec(Rule = "An application whose message store is Oracle turns actors on, and records every actor right after its first successful message")]
    public async Task an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        await WhenReceived(new RegisterTruck("TX-100"));

        await ThenTruckRegisteredAs("TX-100", ActorStatus.Active);
        await ThenQueryByAlias("truck", "TX-100");
    }

    [BobcatSpec(Rule = "A query of an Oracle registry reads a page at a time")]
    public async Task a_query_pages_through_the_actors()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));

        await WhenReceived(new RegisterTruck("TX-300"));

        await ThenPage(1, "truck", 2, 3, "TX-100", "TX-200");
        await ThenPage(2, "truck", 2, 3, "TX-300");
    }

    [BobcatSpec(Rule = "A Oracle registry stores and reads back the application's time as the same moment")]
    public async Task times_are_stored_and_read_back_as_the_same_moment()
    {
        GivenTheClockReads("12:00");

        await WhenReceived(new ShipParcel(theParcel, "Austin"));

        await ThenLastActivityAt(typeof(Parcel), theParcel, "12:00");
    }

    [BobcatSpec(Rule = "A Oracle registry counts actors by type and status")]
    public async Task the_registry_counts_actors_by_type_and_status()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));

        await WhenReceived(new RetireTruck("TX-200"));

        await ThenCount(1, ActorStatus.Active, "truck");
        await ThenCount(1, ActorStatus.Completed, "truck");
    }

    [BobcatSpec(Rule = "Reminders in an Oracle message store fire in the actor's own mailbox, on the application's clock")]
    public async Task an_interval_reminder_fires_once_a_minute()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenElapsed("5 minutes");

        await ThenHealthChecks(theDevice, 5);
        await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
    }

    [BobcatSpec(Rule = "Reminders in an Oracle message store fire in the actor's own mailbox, on the application's clock")]
    public async Task a_one_time_reminder_fires_once_and_is_gone()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
        await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
    }

    [BobcatSpec(Rule = "The registry in an Oracle message store does everything the registry does elsewhere")]
    public async Task registering_an_actor_again_updates_its_row()
    {
        await GivenReceived(new RegisterTruck("TX-100"));

        await WhenReceived(new RetireTruck("TX-100"));

        await ThenTruckRegisteredAs("TX-100", ActorStatus.Completed);
        await ThenOneRowForTruck("TX-100");
    }

    [BobcatSpec(Rule = "A starting slot loads only its own actors from the registry")]
    public async Task a_slot_reads_only_its_own_actors()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));
        await GivenReceived(new RegisterTruck("TX-300"));
        await GivenReceived(new RegisterTruck("TX-400"));

        await WhenEachSlotLoadsItsTrucks();

        await ThenEachTruckLoadedByItsOwnSlot("TX-100", "TX-200", "TX-300", "TX-400");
    }

    [BobcatSpec(Rule = "Reminders in an Oracle message store are durable and fire on the node that owns the actor")]
    public async Task a_reminder_is_loaded_by_the_node_that_takes_its_slot_over()
    {
        await GivenTruckReminder("TX-100", "inspection", "09:15");

        await WhenEachSlotLoadsItsReminders();

        ThenTheOwningSlotHoldsTheReminder("TX-100", "inspection", "09:15");
    }

    [BobcatSpec(Rule = "On Oracle a reminder change commits in the same transaction as the actor's state")]
    public async Task a_reminder_change_rolls_back_with_its_message()
    {
        await WhenReminderWrittenAndRolledBack("TX-100", "inspection", "09:15");

        await ThenTruckHasNoReminders("TX-100");
    }

    [BobcatSpec(Rule = "On Oracle a reminder change commits in the same transaction as the actor's state")]
    public async Task a_reminder_change_commits_with_its_message()
    {
        await WhenReminderWrittenAndCommitted("TX-100", "inspection", "09:15");

        await ThenTruckHasReminder("TX-100", "inspection", "09:15");
    }
}
