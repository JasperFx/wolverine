using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Sqlite.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace SqliteTests.Transport;

public record OrphanedExclusiveSqliteMessage7159(Guid Id);

public static class OrphanedExclusiveSqliteMessage7159Handler
{
    public static ConcurrentDictionary<Guid, bool> Handled { get; } = new();

    public static void Handle(OrphanedExclusiveSqliteMessage7159 message) => Handled[message.Id] = true;
}

/// <summary>
/// GH-7159. An exclusive SQLite queue with a database file per tenant. The durability agent leaves a single node
/// listener's inbox rows to the listener's own recovery loop, and that loop only looked for rows at the queue's address,
/// while the listener of each file stamps its own "sqlite://queue/database" address on the rows it receives. Rows a node
/// left behind in any file were never recovered.
/// </summary>
[Collection("sqlite")]
public class exclusive_tenanted_queue_inbox_recovery_7159 : SqliteContext, IAsyncLifetime
{
    private const string QueueName = "exclusive7159";

    private IHost _host = null!;
    private SqliteTestDatabase _main = null!;
    private SqliteTestDatabase _red = null!;
    private SqliteTestDatabase _blue = null!;

    public async ValueTask InitializeAsync()
    {
        _main = Servers.CreateDatabase("sqlite_exclusive_7159_main");
        _red = Servers.CreateDatabase("sqlite_exclusive_7159_red");
        _blue = Servers.CreateDatabase("sqlite_exclusive_7159_blue");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithSqlite(_main.ConnectionString)
                    .RegisterStaticTenants(tenants =>
                    {
                        tenants.Register("red", _red.ConnectionString);
                        tenants.Register("blue", _blue.ConnectionString);
                    })
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.ListenToSqliteQueue(QueueName).ListenWithStrictOrdering().UseDurableInbox();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(OrphanedExclusiveSqliteMessage7159Handler));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

        _main.Dispose();
        _red.Dispose();
        _blue.Dispose();
    }

    [Fact]
    public async Task orphaned_envelopes_in_every_file_are_recovered_by_the_exclusive_listener()
    {
        var runtime = _host.GetRuntime();
        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();

        // The main file has a listener of its own underneath the queue's too
        var addresses = new List<Uri> { SqliteQueue.ToUri(QueueName, stores.Main.Name) };
        var expected = new List<Guid>();
        expected.AddRange(await seedAsync(stores.Main, runtime, addresses[0]));
        foreach (var tenant in new[] { "red", "blue" })
        {
            var store = await stores.Source.FindAsync(tenant);
            var receivedAt = SqliteQueue.ToUri(QueueName, store.Name);
            addresses.Add(receivedAt);
            expected.AddRange(await seedAsync(store, runtime, receivedAt));
        }

        var recovered = await pollAsync(60.Seconds(),
            () => expected.All(OrphanedExclusiveSqliteMessage7159Handler.Handled.ContainsKey));

        recovered.ShouldBeTrue(
            $"Expected all {expected.Count} orphaned envelopes to be recovered for the exclusive queue, but only saw " +
            $"{expected.Count(OrphanedExclusiveSqliteMessage7159Handler.Handled.ContainsKey)}");

        // And the durability agent leaves those addresses to the exclusive listener
        foreach (var address in addresses)
        {
            runtime.Endpoints.ListenerOwnsItsInboxRecovery(address).ShouldBeTrue();
        }
    }

    private static async Task<Guid[]> seedAsync(IMessageStore store, IWolverineRuntime runtime, Uri receivedAt)
    {
        var serializer = runtime.Options.DefaultSerializer;

        var envelopes = Enumerable.Range(0, 3).Select(_ =>
        {
            var id = Guid.NewGuid();
            var envelope = new Envelope(new OrphanedExclusiveSqliteMessage7159(id))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(OrphanedExclusiveSqliteMessage7159).ToMessageTypeName(),
                SentAt = DateTimeOffset.UtcNow
            };

            envelope.Data = serializer.Write(envelope);
            return envelope;
        }).ToArray();

        await store.Inbox.StoreIncomingAsync(envelopes);

        return envelopes.Select(x => x.Id).ToArray();
    }

    private static async Task<bool> pollAsync(TimeSpan timeout, Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return condition();
    }
}
