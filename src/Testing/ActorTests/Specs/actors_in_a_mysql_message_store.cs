using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using MySqlConnector;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

/// <summary>
///     GH-6953. The application of <see cref="ActorSpecHost" /> on a MySQL message store: the registry, the reminders and
///     the lightweight saga tables of its actors are in MySQL, and its slots are RabbitMQ queues
/// </summary>
public class MySqlSpecHost : ActorSpecHost
{
    protected override string Schema => RunScope.MySqlDatabase("actor_specs_mysql");

    protected override IActorBackend Backend { get; } = new MySqlActors();

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<Truck>(x => x.KeepCompletedFor = 30.Days());
    }

    /// <summary>Trucks are known by fixed plates, so a specification about trucks first forgets the ones left behind</summary>
    public async Task ForgetTrucksAsync()
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var exists = conn.CreateCommand();
        exists.CommandText = "select count(*) from information_schema.tables where table_schema = @schema and table_name = 'truck_saga'";
        exists.Parameters.AddWithValue("schema", Schema);
        if (Convert.ToInt32(await exists.ExecuteScalarAsync()) == 0) return;

        await using var delete = conn.CreateCommand();
        delete.CommandText = $"delete from `{Schema}`.truck_saga";
        await delete.ExecuteNonQueryAsync();
    }
}

// GH-6953. The registry and reminders in a MySQL message store do what they do on PostgreSQL and SQL Server. The
// backend tests run the rest of the actor specifications on MySQL too (MySqlActors)
[BobcatFeature("Actors in a MySQL message store")]
[Trait(ActorBackends.Trait, ActorBackends.MySql)] // CIActors starts no MySQL; CIActorsMySql runs this class
public class actors_in_a_mysql_message_store(MySqlSpecHost app)
    : ActorSpec(app), IClassFixture<MySqlSpecHost>, IAsyncLifetime
{
    private readonly Guid theParcel = Guid.NewGuid();
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theSubscription = Guid.NewGuid();

    // Every specification here reads the whole registry, so each one starts with an empty one
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();
        await app.ForgetTrucksAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [BobcatSpec(Rule = "An application whose message store is MySQL turns actors on, and records every actor right after its first successful message")]
    public async Task an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        await WhenReceived(new RegisterTruck("TX-100"));

        await ThenTruckRegisteredAs("TX-100", ActorStatus.Active);
        await ThenQueryByAlias("truck", "TX-100");
    }

    [BobcatSpec(Rule = "A query of a MySQL registry reads a page at a time")]
    public async Task a_query_pages_through_the_actors()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));

        await WhenReceived(new RegisterTruck("TX-300"));

        await ThenPage(1, "truck", 2, 3, "TX-100", "TX-200");
        await ThenPage(2, "truck", 2, 3, "TX-300");
    }

    [BobcatSpec(Rule = "A MySQL registry stores and reads back the application's time as the same moment")]
    public async Task times_are_stored_and_read_back_as_the_same_moment()
    {
        GivenTheClockReads("12:00");

        await WhenReceived(new ShipParcel(theParcel, "Austin"));

        await ThenLastActivityAt(typeof(Parcel), theParcel, "12:00");
    }

    [BobcatSpec(Rule = "A MySQL registry counts actors by type and status")]
    public async Task the_registry_counts_actors_by_type_and_status()
    {
        await GivenReceived(new RegisterTruck("TX-100"));
        await GivenReceived(new RegisterTruck("TX-200"));

        await WhenReceived(new RetireTruck("TX-200"));

        await ThenCount(1, ActorStatus.Active, "truck");
        await ThenCount(1, ActorStatus.Completed, "truck");
    }

    [BobcatSpec(Rule = "Reminders in a MySQL message store fire in the actor's own mailbox, on the application's clock")]
    public async Task an_interval_reminder_fires_once_a_minute()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenElapsed("5 minutes");

        await ThenHealthChecks(theDevice, 5);
        await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
    }

    [BobcatSpec(Rule = "Reminders in a MySQL message store fire in the actor's own mailbox, on the application's clock")]
    public async Task a_one_time_reminder_fires_once_and_is_gone()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
        await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
    }

    // Half a second off a whole one, the due time MySQL keeps is not the one the slot holds
    [BobcatSpec(Rule = "MySQL keeps a reminder's due time in whole seconds, and a reminder whose message failed still waits for its retry")]
    public async Task a_failed_reminder_waits_for_its_retry_delay()
    {
        GivenTheClockReads("09:00");
        GivenElapsedUnnoticed("400 milliseconds");
        await GivenReceived(new StartSubscription(theSubscription));
        await GivenReceived(new BillEvery(theSubscription, Minutes: 30));
        await GivenReceived(new CardDeclined(theSubscription));
        GivenElapsedUnnoticed("30 minutes");

        // The bill comes due, and fails
        await WhenSlotsLookForDueReminders();

        ThenNoReminderToDeliver();
    }

    [BobcatSpec(Rule = "The registry in a MySQL message store does everything the registry does elsewhere")]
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

    [BobcatSpec(Rule = "Reminders in a MySQL message store are durable and fire on the node that owns the actor")]
    public async Task a_reminder_is_loaded_by_the_node_that_takes_its_slot_over()
    {
        await GivenTruckReminder("TX-100", "inspection", "09:15");

        await WhenEachSlotLoadsItsReminders();

        ThenTheOwningSlotHoldsTheReminder("TX-100", "inspection", "09:15");
    }

    [BobcatSpec(Rule = "On MySQL a reminder change commits in the same transaction as the actor's state")]
    public async Task a_reminder_change_rolls_back_with_its_message()
    {
        await WhenReminderWrittenAndRolledBack("TX-100", "inspection", "09:15");

        await ThenTruckHasNoReminders("TX-100");
    }

    [BobcatSpec(Rule = "On MySQL a reminder change commits in the same transaction as the actor's state")]
    public async Task a_reminder_change_commits_with_its_message()
    {
        await WhenReminderWrittenAndCommitted("TX-100", "inspection", "09:15");

        await ThenTruckHasReminder("TX-100", "inspection", "09:15");
    }
}
