using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using Npgsql;
using Wolverine.Transports;

namespace ActorTests.Specs;

/// <summary>
///     GH-7102. The application of <see cref="ActorSpecHost" /> with its slots on RabbitMQ queues, and an inbox a specification
///     can take away. Only this host's own inbox table is renamed, so nothing else that uses the database notices
/// </summary>
public class SlotOutageSpecHost : ActorSpecHost, ITakesTheInboxAway
{
    protected override string Schema => "actor_specs_slot_outage";

    protected override IActorBackend Backend { get; } = new RabbitMqActors();

    private bool _isAway;

    public async Task TakeInboxAwayAsync()
    {
        await executeAsync($"alter table {Schema}.wolverine_incoming_envelopes rename to incoming_away");
        _isAway = true;
    }

    public async Task BringInboxBackAsync()
    {
        if (!_isAway) return;

        await executeAsync($"alter table {Schema}.incoming_away rename to wolverine_incoming_envelopes");
        _isAway = false;
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn);
        await command.ExecuteNonQueryAsync();
    }
}

// GH-7102. A message for an actor is written to the inbox before it reaches the actor's mailbox. When the database could not
// take it, the slot's listener used to go on receiving, and each message went back and forth between the broker and the node
[BobcatFeature("An actor's slot during a database outage")]
public class a_slot_during_a_database_outage(SlotOutageSpecHost app)
    : ActorSpec(app), IClassFixture<SlotOutageSpecHost>, IAsyncDisposable
{
    private readonly Guid theDevice = Guid.NewGuid();

    // For a specification that failed half way
    public async ValueTask DisposeAsync() => await app.BringInboxBackAsync();

    [BobcatSpec(Rule = "While the database is unavailable, the messages of a RabbitMQ slot wait in its queue, and are handled in order after the outage")]
    public async Task messages_wait_at_the_broker_and_are_handled_in_order_after_the_outage()
    {
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenTheInboxIsUnavailable();

        await WhenReadingsSentThroughTheSlotQueue(8, 1, theDevice);

        await ThenTheSlotOfTheDeviceReports(theDevice, ListeningStatus.Paused);
        await ThenWaitingInTheSlotQueue(8, theDevice);
        await ThenDeviceHandledNoReadings(theDevice);

        await WhenTheInboxIsAvailableAgain();

        await ThenDeviceReadings(theDevice, "1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0");
        await ThenTheSlotOfTheDeviceReports(theDevice, ListeningStatus.Accepting);
        await ThenWaitingInTheSlotQueue(0, theDevice);
    }
}
