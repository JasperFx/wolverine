using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Sqlite.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace SqliteTests.Transport;

/// <summary>
/// GH-5411. The durable pop already dropped a queue row whose envelope the inbox held for this queue's own
/// address. Under the default <see cref="MessageIdentity.IdOnly"/>, an envelope handled after being received at
/// ANOTHER address is a duplicate too: the inbox key is the id alone, so inserting it failed with a unique
/// violation and rolled the whole batch back onto the queue on every poll.
/// </summary>
[Collection("durable_inbox_is_real_sqlite")]
public class Bug_5411_durable_pop_skips_envelopes_the_inbox_holds
{
    private const string QueueName = "gh5411";
    private static readonly Uri ElsewhereAddress = new("sqlite://elsewhere");

    private static Task<IHost> startAsync(string connectionString, MessageIdentity identity)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageIdentity = identity;
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseSqlitePersistenceAndTransport(connectionString).AutoProvision();

                // Declared without a listener: the test pops by hand
                opts.PublishAllMessages().ToSqliteQueue(QueueName);
            }).StartAsync();
    }

    private static async Task<(SqliteQueue queue, Envelope duplicate, Envelope[] others)> arrangeAsync(IHost host)
    {
        var store = host.Services.GetRequiredService<IMessageStore>();
        var queue = host.GetRuntime().Options.Transports.GetOrCreate<SqliteTransport>().Queues[QueueName];

        var handled = ObjectMother.Envelope();
        handled.Destination = ElsewhereAddress;
        await store.Inbox.StoreIncomingAsync(handled);
        await store.Inbox.MarkIncomingEnvelopeAsHandledAsync(handled);

        var duplicate = ObjectMother.Envelope();
        duplicate.Id = handled.Id;
        await queue.SendAsync(duplicate);

        var others = new[] { ObjectMother.Envelope(), ObjectMother.Envelope(), ObjectMother.Envelope() };
        foreach (var other in others) await queue.SendAsync(other);

        (await queue.CountAsync()).ShouldBe(4);

        return (queue, duplicate, others);
    }

    [Fact]
    public async Task a_duplicate_does_not_hold_up_the_rest_of_the_batch()
    {
        using var database = Servers.CreateDatabase(nameof(Bug_5411_durable_pop_skips_envelopes_the_inbox_holds));
        using var host = await startAsync(database.ConnectionString, MessageIdentity.IdOnly);
        var (queue, duplicate, others) = await arrangeAsync(host);

        await using var listener = new SqliteQueueListener(queue, host.GetRuntime(), Substitute.For<IReceiver>(),
            queue.DataSource, null);

        var popped = await listener.TryPopDurablyAsync(TestContext.Current.CancellationToken);

        popped.Select(x => x.Id).ShouldBe(others.Select(x => x.Id), ignoreOrder: true);
        (await queue.CountAsync()).ShouldBe(0);

        var inbox = await host.Services.GetRequiredService<IMessageStore>().Admin.AllIncomingAsync();
        inbox.Where(x => x.Id == duplicate.Id).ShouldHaveSingleItem().Status.ShouldBe(EnvelopeStatus.Handled);
        inbox.Count(x => x.Status == EnvelopeStatus.Incoming).ShouldBe(3);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task under_id_and_destination_a_copy_received_elsewhere_is_not_a_duplicate()
    {
        using var database = Servers.CreateDatabase(nameof(Bug_5411_durable_pop_skips_envelopes_the_inbox_holds));
        using var host = await startAsync(database.ConnectionString, MessageIdentity.IdAndDestination);
        var (queue, duplicate, others) = await arrangeAsync(host);

        await using var listener = new SqliteQueueListener(queue, host.GetRuntime(), Substitute.For<IReceiver>(),
            queue.DataSource, null);

        var popped = await listener.TryPopDurablyAsync(TestContext.Current.CancellationToken);

        popped.Select(x => x.Id).ShouldBe(others.Select(x => x.Id).Append(duplicate.Id), ignoreOrder: true);
        (await queue.CountAsync()).ShouldBe(0);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// GH-6778. The SQLite pop never had the delete of every queue row the inbox held for this address that the
    /// other stores ran before each pop; its probe of the batch has always covered this case, and still must.
    /// </summary>
    /// <param name="status">
    /// Handled: a row kept for KeepAfterMessageHandling. Incoming: a row this node's own earlier pop inserted,
    /// say before a crash between the inbox insert and the queue delete
    /// </param>
    [Theory]
    [InlineData(EnvelopeStatus.Handled)]
    [InlineData(EnvelopeStatus.Incoming)]
    public async Task under_id_and_destination_a_copy_already_received_here_is_discarded(EnvelopeStatus status)
    {
        using var database = Servers.CreateDatabase(nameof(Bug_5411_durable_pop_skips_envelopes_the_inbox_holds));
        using var host = await startAsync(database.ConnectionString, MessageIdentity.IdAndDestination);
        var store = host.Services.GetRequiredService<IMessageStore>();
        var queue = host.GetRuntime().Options.Transports.GetOrCreate<SqliteTransport>().Queues[QueueName];

        await using var listener = new SqliteQueueListener(queue, host.GetRuntime(), Substitute.For<IReceiver>(),
            queue.DataSource, null);

        // The envelope is already in the inbox at this listener's own address
        var held = ObjectMother.Envelope();
        held.Destination = listener.Address;
        held.OwnerId = host.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        await store.Inbox.StoreIncomingAsync(held);
        if (status == EnvelopeStatus.Handled)
        {
            await store.Inbox.MarkIncomingEnvelopeAsHandledAsync(held);
        }

        var duplicate = ObjectMother.Envelope();
        duplicate.Id = held.Id;
        await queue.SendAsync(duplicate);

        var others = new[] { ObjectMother.Envelope(), ObjectMother.Envelope(), ObjectMother.Envelope() };
        foreach (var other in others) await queue.SendAsync(other);

        var popped = await listener.TryPopDurablyAsync(TestContext.Current.CancellationToken);

        popped.Select(x => x.Id).ShouldBe(others.Select(x => x.Id), ignoreOrder: true);
        (await queue.CountAsync()).ShouldBe(0);

        var inbox = await store.Admin.AllIncomingAsync();
        inbox.Where(x => x.Id == duplicate.Id).ShouldHaveSingleItem().Status.ShouldBe(status);
        inbox.Count(x => others.Any(o => o.Id == x.Id)).ShouldBe(3);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
