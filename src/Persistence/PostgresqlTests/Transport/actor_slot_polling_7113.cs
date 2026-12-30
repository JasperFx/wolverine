using System.Collections.Concurrent;
using System.Diagnostics;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-7113. How often the listener of an actor slot polls: its queue every 250 milliseconds unless the application says
/// otherwise, and everything else at the interval it always had. Nothing here touches the database.
/// </summary>
public class actor_slot_polling_interval_7113
{
    private readonly DurabilitySettings theSettings = new() { ScheduledJobPollingTime = 7.Seconds() };

    private readonly PostgresqlQueue theSlot = new("gh7113", new PostgresqlTransport());

    public actor_slot_polling_interval_7113()
    {
        // What UseActors() sets on the queues of its slots
        theSlot.IsActorSlot = true;
    }

    [Fact]
    public void an_actor_slot_reads_its_queue_every_250_milliseconds()
    {
        theListener().PollingInterval.ShouldBe(250.Milliseconds());
    }

    [Fact]
    public void every_other_queue_keeps_the_scheduled_job_polling_time()
    {
        theSlot.IsActorSlot = false;

        theListener().PollingInterval.ShouldBe(7.Seconds());
    }

    [Theory]
    [InlineData(50)]
    [InlineData(30000)]
    public void the_applications_own_polling_interval_wins(int milliseconds)
    {
        theSlot.PollingInterval = milliseconds.Milliseconds();

        var listener = theListener();
        listener.PollingInterval.ShouldBe(milliseconds.Milliseconds());
        listener.LockRetryInterval.ShouldBe(milliseconds.Milliseconds());
        listener.ScheduledPollingInterval.ShouldBe(milliseconds.Milliseconds());
    }

    [Fact]
    public void an_application_that_polls_faster_everywhere_keeps_its_pace()
    {
        theSettings.ScheduledJobPollingTime = 100.Milliseconds();

        theListener().PollingInterval.ShouldBe(100.Milliseconds());
    }

    [Fact]
    public void the_scheduled_messages_of_an_actor_slot_are_looked_for_as_often_as_before()
    {
        theListener().ScheduledPollingInterval.ShouldBe(7.Seconds());

        theSlot.ScheduledMessagePollingInterval = 3.Seconds();
        theListener().ScheduledPollingInterval.ShouldBe(3.Seconds());
    }

    [Fact]
    public void the_lock_of_an_actor_slot_is_tried_as_often_as_before()
    {
        theListener().LockRetryInterval.ShouldBe(7.Seconds());
    }

    private PostgresqlQueueListener theListener()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        runtime.DurabilitySettings.Returns(theSettings);

        using var dataSource = NpgsqlDataSource.Create(Servers.PostgresConnectionString);
        return new PostgresqlQueueListener(theSlot, runtime, Substitute.For<IReceiver>(), dataSource, null);
    }
}

/// <summary>
/// GH-7113. An actor slot whose lock another node holds is not read, and the lock is tried for at the interval the
/// application polls at, a minute here, not at the short interval an actor slot reads its queue at
/// </summary>
[Collection("Postgresql")]
public class actor_slot_lock_retry_7113 : IAsyncLifetime
{
    private const string Schema = "slotlock7113";
    private const string QueueName = "slotlock7113";

    private IHost _host = null!;

    // No listener for the queue: the test runs one itself. The host is there for its database objects and its runtime
    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
                opts.Durability.ScheduledJobPollingTime = 1.Minutes();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema, transportSchema: Schema)
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PgSlotLockMessage>().ToPostgresqlQueue(QueueName);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_lock_is_tried_for_once_per_polling_interval(bool catchingUp)
    {
        var token = TestContext.Current.CancellationToken;
        var runtime = _host.GetRuntime();
        var slot = runtime.Options.Transports.OfType<PostgresqlTransport>().Single().Queues[QueueName];
        slot.IsActorSlot = true;
        slot.ListenerScope = ListenerScope.Exclusive;

        await using var dataSource = NpgsqlDataSource.Create(Servers.PostgresConnectionString);

        // The other node, which holds the slot's lock
        var otherNode = new PostgresqlQueueFence(slot, dataSource, NullLogger.Instance, 5.Seconds());
        (await otherNode.EnterAsync(token)).ShouldNotBeNull();
        await otherNode.ExitAsync(null);

        var listener = new PostgresqlQueueListener(slot, runtime, Substitute.For<IReceiver>(), dataSource, null);
        if (catchingUp)
        {
            // As a node that has just taken the slot, whose inbox has not been recovered yet
            var catchUp = new GlobalPartitionCatchUp(slot, runtime);
            catchUp.Begin(true, false);
            listener.CatchUp = catchUp;
        }

        var beforeItsFirstTry = listener.FenceDescription;
        try
        {
            await listener.StartAsync();

            var started = Stopwatch.GetTimestamp();
            while (listener.FenceDescription == beforeItsFirstTry)
            {
                Stopwatch.GetElapsedTime(started).ShouldBeLessThan(30.Seconds(), "the listener never tried for the slot's lock");
                await Task.Delay(20.Milliseconds(), token);
            }

            await otherNode.ReleaseAsync();

            (await SpecAssert.ContinuallyAsync(() => listener.FenceStatus == ListenerFenceStatus.Waiting, 3.Seconds(),
                    cancellation: token))
                .ShouldBeTrue("the listener does not try for the lock again for 3 seconds");
        }
        finally
        {
            await otherNode.ReleaseAsync();
            await listener.StopAsync();
        }
    }
}

public record PgSlotLockMessage(int Number);

/// <summary>
/// GH-7113. With queue notifications on, an actor slot is woken by the message itself, so its queue is only read at the
/// interval of every other queue, a minute here, as a fallback. A slot that is not listening for notifications, because
/// the session is lost, is read every 250 milliseconds until it is again
/// </summary>
[Collection("Postgresql")]
public class actor_slot_with_queue_notifications_7113 : IAsyncLifetime
{
    private const string Schema = "slotnotify7113";
    private const string QueueName = "slotnotify7113";

    private IHost? _host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<PostgresqlQueueListener> theSlotsListenerAsync(TimeSpan? pollingInterval = null)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 1.Minutes();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema, transportSchema: Schema)
                    .AutoProvision().EnableQueueNotifications();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PgNotifiedSlotMessageHandler));
                opts.PublishMessage<PgNotifiedSlotMessage>().ToPostgresqlQueue(QueueName);
                opts.ListenToPostgresqlQueue(QueueName);

                // What UseActors() sets on the queues of its slots
                var slot = opts.Transports.GetOrCreate<PostgresqlTransport>().Queues[QueueName];
                slot.IsActorSlot = true;
                slot.PollingInterval = pollingInterval;
            }).StartAsync(TestContext.Current.CancellationToken);

        return ((ListeningAgent)_host.GetRuntime().Endpoints.FindListeningAgent(theSlot().Uri)!).Listener
            .ShouldBeOfType<PostgresqlQueueListener>();
    }

    private PostgresqlQueue theSlot() =>
        _host!.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[QueueName];

    [Fact]
    public async Task a_message_wakes_the_slot_that_is_only_read_once_a_minute()
    {
        var listener = await theSlotsListenerAsync();
        listener.PollingInterval.ShouldBe(1.Minutes());

        // Two in turn: the first could still meet the reads of the slot's start
        for (var i = 0; i < 2; i++)
        {
            await _host!.TrackActivity().Timeout(10.Seconds()).SendMessageAndWaitAsync(new PgNotifiedSlotMessage(Guid.NewGuid()));
        }

        listener.PollingInterval.ShouldBe(1.Minutes());
    }

    [Fact]
    public async Task the_applications_own_polling_interval_still_wins()
    {
        var listener = await theSlotsListenerAsync(2.Seconds());

        listener.PollingInterval.ShouldBe(2.Seconds());
    }

    [Fact]
    public async Task a_slot_that_lost_its_notifications_is_read_every_250_milliseconds_until_they_are_back()
    {
        var token = TestContext.Current.CancellationToken;
        var listener = await theSlotsListenerAsync();
        listener.PollingInterval.ShouldBe(1.Minutes());

        // Past the reads of its start
        await _host!.TrackActivity().Timeout(10.Seconds()).SendMessageAndWaitAsync(new PgNotifiedSlotMessage(Guid.NewGuid()));
        await Task.Delay(1.Seconds(), token);

        // A message nobody is notified of, so the slot sleeps on for up to a minute
        var message = new PgNotifiedSlotMessage(Guid.NewGuid());
        var received = PgNotifiedSlotMessageHandler.WaitForAsync(message.Id);
        await writeWithoutNotificationAsync(message);
        await Task.Delay(1.Seconds(), token);
        received.IsCompleted.ShouldBeFalse("the message was read without a notification, so the slot was not idle");

        // The session comes back after half a second, so it is ended again until the slot is seen without it
        var started = Stopwatch.GetTimestamp();
        while (listener.PollingInterval != 250.Milliseconds())
        {
            Stopwatch.GetElapsedTime(started).ShouldBeLessThan(20.Seconds(), "the slot never noticed that its notifications are gone");
            await endNotificationSessionAsync();
            await Task.Delay(10.Milliseconds(), token);
        }

        await received.WaitAsync(10.Seconds(), token);

        started = Stopwatch.GetTimestamp();
        while (listener.PollingInterval != 1.Minutes())
        {
            Stopwatch.GetElapsedTime(started).ShouldBeLessThan(20.Seconds(), "the slot is still read often with its notifications back");
            await Task.Delay(50.Milliseconds(), token);
        }
    }

    private async Task writeWithoutNotificationAsync(PgNotifiedSlotMessage message)
    {
        var slot = theSlot();
        var serializer = _host!.GetRuntime().Options.DefaultSerializer!;
        var envelope = new Envelope(message)
        {
            Id = message.Id,
            Destination = slot.Uri,
            SentAt = DateTimeOffset.UtcNow,
            ContentType = serializer.ContentType,
            MessageType = typeof(PgNotifiedSlotMessage).ToMessageTypeName()
        };
        envelope.Data = serializer.Write(envelope);

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = $"insert into {slot.QueueTable.Identifier} (id, body, message_type) values (@id, @body, @type)";
        command.Parameters.AddWithValue("id", envelope.Id);
        command.Parameters.AddWithValue("body", EnvelopeSerializer.Serialize(envelope));
        command.Parameters.AddWithValue("type", envelope.MessageType!);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task endNotificationSessionAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText =
            "select pg_terminate_backend(pid) from pg_stat_activity where datname = current_database() and application_name = @name";
        command.Parameters.AddWithValue("name", PostgresqlQueueNotification.ApplicationName(Schema));
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}

public record PgNotifiedSlotMessage(Guid Id);

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
public static class PgNotifiedSlotMessageHandler
{
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> Pending = new();

    public static Task WaitForAsync(Guid id) =>
        Pending.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public static void Handle(PgNotifiedSlotMessage message)
    {
        if (Pending.TryRemove(message.Id, out var source)) source.TrySetResult();
    }
}
