using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6014. A node publishes a message type it does not handle through conventional routing, with
/// UseDurableOutboxOnAllSendingEndpoints(), and stops before the outbox row is flushed. The next node recovers that
/// row before it has published the type itself, so the recovery is the first thing to build the exchange endpoint.
/// That endpoint was compiled without a subscription, the durable outbox policy skipped it, and the recovered envelope
/// went through an inline agent that never deleted the row. It was sent again on every later recovery, and every new
/// publish of that type skipped the outbox for the rest of the process
/// </summary>
public class Bug_6014_outbox_recovery_of_a_conventionally_routed_publish_only_message
{
    private const string SchemaName = "bug6014";

    private static Task<IHost> startNodeAsync(string prefix)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                // Publishes Bug6014Ping to a conventional exchange, and handles nothing
                opts.UseRabbitMq().AutoProvision().PrefixIdentifiers(prefix).UseConventionalRouting();

                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_recovered_row_is_sent_once_through_a_durable_agent_and_deleted()
    {
        var prefix = "b6014" + Guid.NewGuid().ToString("N")[..8];

        // The first node gets as far as committing the outbox row, then stops before the flush. Stopping releases
        // its ownership, which leaves the row just as a crash would once the node is seen to be gone
        Envelope envelope;
        using (var first = await startNodeAsync(prefix))
        {
            var runtime = first.GetRuntime();
            await runtime.Storage.Admin.ClearAllAsync();

            envelope = runtime.RoutingFor(typeof(Bug6014Ping))
                .RouteForPublish(new Bug6014Ping(Guid.NewGuid()), null)
                .Single();

            await runtime.Storage.Outbox.StoreOutgoingAsync(envelope, runtime.DurabilitySettings.AssignedNodeNumber);

            await first.StopAsync(TestContext.Current.CancellationToken);
        }

        // The next node recovers the row before it has published Bug6014Ping itself
        using var second = await startNodeAsync(prefix);
        var secondRuntime = second.GetRuntime();
        var storage = secondRuntime.Storage;

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while ((await storage.Admin.AllOutgoingAsync()).Any() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        // Sent and deleted, so no later recovery sends it again
        (await storage.Admin.AllOutgoingAsync()).ShouldBeEmpty();

        // And the endpoint the recovery built keeps using the outbox for this node's own publishes
        secondRuntime.Endpoints.GetOrBuildSendingAgent(envelope.Destination!).IsDurable.ShouldBeTrue();

        await second.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record Bug6014Ping(Guid Id);
