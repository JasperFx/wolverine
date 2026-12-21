using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Sqlite.Transport;
using Wolverine.Tracking;

namespace SqliteTests.Transport;

/// <summary>
/// The SQLite twin of GH-6777/GH-6778's SQL Server test. A durable pop whose rows were all duplicates the inbox
/// already held handed nothing to the receiver, and the listener took that for an idle queue and waited a whole
/// polling interval with a backlog still queued. It now counts the rows that left the queue.
/// </summary>
[Collection("durable_inbox_is_real_sqlite")]
public class a_batch_of_duplicates_is_not_an_idle_queue
{
    private const string QueueName = "gh6777";
    private const int BatchSize = 20;

    [Fact]
    public async Task the_rest_of_the_backlog_drains_without_waiting_the_polling_interval()
    {
        SqliteDuplicateBatchHandler.Handled.Clear();
        using var database = Servers.CreateDatabase(nameof(a_batch_of_duplicates_is_not_an_idle_queue));

        using (var publisher = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       opts.Durability.Mode = DurabilityMode.Solo;
                       opts.Discovery.DisableConventionalDiscovery();
                       opts.UseSqlitePersistenceAndTransport(database.ConnectionString).AutoProvision();
                       opts.PublishAllMessages().ToSqliteQueue(QueueName);
                   }).StartAsync(TestContext.Current.CancellationToken))
        {
            var store = publisher.Services.GetRequiredService<IMessageStore>();
            var queue = publisher.GetRuntime().Options.Transports.GetOrCreate<SqliteTransport>().Queues[QueueName];

            // A whole batch of the oldest rows, every one of them already handled at another address
            for (var i = 0; i < BatchSize; i++)
            {
                var handled = ObjectMother.Envelope();
                handled.Destination = new Uri("sqlite://elsewhere");
                await store.Inbox.StoreIncomingAsync(handled);
                await store.Inbox.MarkIncomingEnvelopeAsHandledAsync(handled);

                var duplicate = ObjectMother.Envelope();
                duplicate.Id = handled.Id;
                await queue.SendAsync(duplicate);
            }

            // Then the messages that are really waiting
            var bus = publisher.MessageBus();
            for (var i = 0; i < BatchSize; i++) await bus.PublishAsync(new SqliteDuplicateBatchMessage(i));

            (await queue.CountAsync()).ShouldBe(2 * BatchSize);
            await publisher.StopAsync(TestContext.Current.CancellationToken);
        }

        using var listener = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqliteDuplicateBatchHandler));
                opts.UseSqlitePersistenceAndTransport(database.ConnectionString).AutoProvision();

                // Nothing but the drain itself to bring on the next poll
                opts.ListenToSqliteQueue(QueueName)
                    .UseDurableInbox()
                    .MaximumMessagesToReceive(BatchSize)
                    .PollingInterval(1.Hours());
            }).StartAsync(TestContext.Current.CancellationToken);

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (SqliteDuplicateBatchHandler.Handled.Count < BatchSize && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        SqliteDuplicateBatchHandler.Handled.Count.ShouldBe(BatchSize,
            "a batch of nothing but duplicates was taken for an idle queue");

        await listener.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record SqliteDuplicateBatchMessage(int Number);

public static class SqliteDuplicateBatchHandler
{
    public static readonly ConcurrentDictionary<int, bool> Handled = new();

    public static void Handle(SqliteDuplicateBatchMessage message)
    {
        Handled[message.Number] = true;
    }
}
