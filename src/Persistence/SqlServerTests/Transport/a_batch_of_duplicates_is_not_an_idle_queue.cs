using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-6777/GH-6778. A durable pop whose rows were all duplicates the inbox already held handed nothing to the
/// receiver, and the listener took that for an idle queue and waited a whole polling interval with a backlog
/// still queued. It now counts the rows that left the queue. With the delete of every queue row the inbox held
/// for this address gone from before each pop (GH-6778), the pop meets those duplicates itself, so this matters
/// for a node's own leftovers as well as for envelopes received elsewhere.
/// </summary>
public class a_batch_of_duplicates_is_not_an_idle_queue
{
    private const string Schema = "gh6777_duplicates";
    private const string QueueName = "gh6777";
    private const int BatchSize = 20;

    [Fact]
    public async Task the_rest_of_the_backlog_drains_without_waiting_the_polling_interval()
    {
        DuplicateBatchHandler.Handled.Clear();

        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync(Schema, TestContext.Current.CancellationToken);
        }

        // A whole batch of the oldest rows, every one of them already handled at another address
        await publishAsync(0, BatchSize);
        await executeAsync($@"
insert into {Schema}.wolverine_incoming_envelopes (id, status, owner_id, body, message_type, received_at, keep_until)
select id, 'Handled', 0, body, message_type, 'sqlserver://elsewhere/', dateadd(hour, 1, sysdatetimeoffset())
from {Schema}.wolverine_queue_{QueueName}", BatchSize);

        // Then the messages that are really waiting
        await publishAsync(BatchSize, BatchSize);

        using var listener = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DuplicateBatchHandler));
                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema).AutoProvision();

                // Nothing but the drain itself to bring on the next poll
                opts.ListenToSqlServerQueue(QueueName)
                    .UseDurableInbox()
                    .MaximumMessagesToReceive(BatchSize)
                    .PollingInterval(1.Hours());
            }).StartAsync(TestContext.Current.CancellationToken);

        await waitUntilAsync(() => Task.FromResult(DuplicateBatchHandler.Handled.Count == BatchSize), 30.Seconds());
        DuplicateBatchHandler.Handled.Keys.ShouldAllBe(x => x >= BatchSize);

        await listener.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task publishAsync(int first, int count)
    {
        using var publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema).AutoProvision();
                opts.PublishMessage<DuplicateBatchMessage>().ToSqlServerQueue(QueueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var queue = publisher.GetRuntime().Options.Transports.OfType<SqlServerTransport>().Single().Queues[QueueName];
        var expected = await queue.CountAsync() + count;

        var bus = publisher.MessageBus();
        for (var i = first; i < first + count; i++) await bus.PublishAsync(new DuplicateBatchMessage(i));

        await waitUntilAsync(async () => await queue.CountAsync() == expected, 30.Seconds());

        await publisher.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task executeAsync(string sql, int expectedRows)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        (await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(expectedRows);
    }

    private static async Task waitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Only {DuplicateBatchHandler.Handled.Count} messages were handled");
            }

            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }
}

public record DuplicateBatchMessage(int Number);

public static class DuplicateBatchHandler
{
    public static readonly ConcurrentDictionary<int, bool> Handled = new();

    public static void Handle(DuplicateBatchMessage message)
    {
        Handled[message.Number] = true;
    }
}
