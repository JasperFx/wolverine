using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.MySql;
using Wolverine.MySql.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace MySqlTests.MultiTenancy;

public record OrphanedExclusiveMySqlMessage7159(Guid Id);

public static class OrphanedExclusiveMySqlMessage7159Handler
{
    public static ConcurrentDictionary<Guid, bool> Handled { get; } = new();

    public static void Handle(OrphanedExclusiveMySqlMessage7159 message) => Handled[message.Id] = true;
}

/// <summary>
/// GH-7159. An exclusive MySQL queue with a database per tenant. The durability agent leaves a single node listener's
/// inbox rows to the listener's own recovery loop, and that loop only looked for rows at the queue's address, while the
/// listener of each database stamps its own "mysql://queue/database" address on the rows it receives. Rows a node left
/// behind in any database were never recovered.
/// </summary>
[Collection("mysql")]
public class exclusive_tenanted_queue_inbox_recovery_7159 : MySqlMultiTenancyContext
{
    private const string SchemaName = "exclusive_recovery_7159";
    private const string QueueName = "exclusive7159";

    private readonly string[] theTenants = ["red", "blue", "green"];

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, SchemaName)
            .EnableMessageTransport(x => x.AutoProvision())
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
                tenants.Register("green", tenant3ConnectionString);
            });

        opts.ListenToMySqlQueue(QueueName).ListenWithStrictOrdering().UseDurableInbox();

        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(OrphanedExclusiveMySqlMessage7159Handler));

        opts.Services.AddResourceSetupOnStartup();
    }

    [Fact]
    public async Task orphaned_envelopes_in_every_database_are_recovered_by_the_exclusive_listener()
    {
        var runtime = theHost.GetRuntime();
        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();

        // The main database has a listener of its own underneath the queue's too
        var addresses = new List<Uri> { MySqlQueue.ToUri(QueueName, stores.Main.Name) };
        var expected = new List<Guid>();
        expected.AddRange(await seedAsync(stores.Main, runtime, addresses[0]));
        foreach (var tenant in theTenants)
        {
            var store = await stores.Source.FindAsync(tenant);
            var receivedAt = MySqlQueue.ToUri(QueueName, store.Name);
            addresses.Add(receivedAt);
            expected.AddRange(await seedAsync(store, runtime, receivedAt));
        }

        var recovered = await pollAsync(60.Seconds(),
            () => expected.All(OrphanedExclusiveMySqlMessage7159Handler.Handled.ContainsKey));

        recovered.ShouldBeTrue(
            $"Expected all {expected.Count} orphaned envelopes to be recovered for the exclusive queue, but only saw " +
            $"{expected.Count(OrphanedExclusiveMySqlMessage7159Handler.Handled.ContainsKey)}");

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
            var envelope = new Envelope(new OrphanedExclusiveMySqlMessage7159(id))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(OrphanedExclusiveMySqlMessage7159).ToMessageTypeName(),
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
