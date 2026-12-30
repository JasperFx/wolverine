using System.Diagnostics;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-7113. How often the listener of an actor slot polls: its queue every 250 milliseconds unless the application says
/// otherwise, and everything else at the interval it always had. Nothing here touches the database.
/// </summary>
public class actor_slot_polling_interval_7113
{
    private readonly DurabilitySettings theSettings = new() { ScheduledJobPollingTime = 7.Seconds() };

    private readonly SqlServerQueue theSlot = new("gh7113",
        new SqlServerTransport(new DatabaseSettings { ConnectionString = Servers.SqlServerConnectionString, SchemaName = "transport" }));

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

    private SqlServerQueueListener theListener()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        runtime.DurabilitySettings.Returns(theSettings);

        return new SqlServerQueueListener(theSlot, runtime, Substitute.For<IReceiver>(),
            new DatabaseSettings { ConnectionString = Servers.SqlServerConnectionString }, null);
    }
}

/// <summary>
/// GH-7113. An actor slot whose lock another node holds is not read, and the lock is tried for at the interval the
/// application polls at, a minute here, not at the short interval an actor slot reads its queue at
/// </summary>
[Collection("sqlserver")]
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

                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema, transportSchema: Schema)
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<SqlSlotLockMessage>().ToSqlServerQueue(QueueName);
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
        var slot = runtime.Options.Transports.OfType<SqlServerTransport>().Single().Queues[QueueName];
        slot.IsActorSlot = true;
        slot.ListenerScope = ListenerScope.Exclusive;
        var database = slot.Parent.Settings;


        // The other node, which holds the slot's lock
        var otherNode = new SqlServerQueueFence(slot, database, NullLogger.Instance, 5.Seconds());
        (await otherNode.EnterAsync(token)).ShouldNotBeNull();
        await otherNode.ExitAsync(null);

        var listener = new SqlServerQueueListener(slot, runtime, Substitute.For<IReceiver>(), database, null);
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

public record SqlSlotLockMessage(int Number);
