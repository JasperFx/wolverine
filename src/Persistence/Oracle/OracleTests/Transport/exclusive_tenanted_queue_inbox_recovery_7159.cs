using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace OracleTests.Transport;

public record OrphanedExclusiveOracleMessage7159(Guid Id);

public static class OrphanedExclusiveOracleMessage7159Handler
{
    public static ConcurrentDictionary<Guid, bool> Handled { get; } = new();

    public static void Handle(OrphanedExclusiveOracleMessage7159 message) => Handled[message.Id] = true;
}

/// <summary>
/// GH-7159. An exclusive Oracle queue with tenant databases. The durability agent leaves a single node listener's inbox
/// rows to the listener's own recovery loop, and that loop only looked for rows at the queue's address, while the
/// listener of each database stamps its own "oracle://queue/database" address on the rows it receives. Rows a node left
/// behind there were never recovered.
/// </summary>
[Collection("oracle")]
public class exclusive_tenanted_queue_inbox_recovery_7159 : IAsyncLifetime
{
    private const string QueueName = "exclusive7159";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                // There is one Oracle database to test against, so the tenant shares it
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE")
                    .RegisterStaticTenants(tenants => tenants.Register("red", Servers.OracleConnectionString))
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.ListenToOracleQueue(QueueName).ListenWithStrictOrdering().UseDurableInbox();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(OrphanedExclusiveOracleMessage7159Handler));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task orphaned_envelopes_at_the_database_listeners_address_are_recovered_by_the_exclusive_listener()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.OfType<OracleTransport>().Single();
        var queueName = transport.SanitizeIdentifier(QueueName);

        var store = await runtime.Stores.Main.As<MultiTenantedMessageStore>().Source.FindAsync("red");
        var receivedAt = OracleQueue.ToUri(queueName, store.Name);

        var expected = await seedAsync(store, runtime, receivedAt);

        var recovered = await pollAsync(60.Seconds(),
            () => expected.All(OrphanedExclusiveOracleMessage7159Handler.Handled.ContainsKey));

        recovered.ShouldBeTrue(
            $"Expected all {expected.Length} orphaned envelopes at {receivedAt} to be recovered for the exclusive queue, " +
            $"but only saw {expected.Count(OrphanedExclusiveOracleMessage7159Handler.Handled.ContainsKey)}");

        // And the durability agent leaves that address to the exclusive listener
        runtime.Endpoints.ListenerOwnsItsInboxRecovery(receivedAt).ShouldBeTrue();
    }

    private static async Task<Guid[]> seedAsync(IMessageStore store, IWolverineRuntime runtime, Uri receivedAt)
    {
        var serializer = runtime.Options.DefaultSerializer;

        var envelopes = Enumerable.Range(0, 3).Select(_ =>
        {
            var id = Guid.NewGuid();
            var envelope = new Envelope(new OrphanedExclusiveOracleMessage7159(id))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(OrphanedExclusiveOracleMessage7159).ToMessageTypeName(),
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
