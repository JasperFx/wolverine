using IntegrationTests;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;

namespace MartenTests.Bugs;

// A forwarded IEvent<T> matched by a partitioned local topology must be routed through the topology's
// ShardedMessageRoute to one of its slot queues, not dropped in favour of the conventional local queue.
public class forwarded_events_to_partitioned_local_messaging
{
    private static async Task<IHost> buildHost(Action<WolverineOptions> partitioning)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PartitionedEventHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                partitioning(opts);
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "forwarding_partitioned";
                    })
                    .IntegrateWithWolverine(x => x.UseFastEventForwarding = true);
            })
            .StartAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    private static Uri[] destinationsFor(IHost host, string tenantId)
    {
        var @event = new Event<PartitionedFeatureEnabled>(new PartitionedFeatureEnabled("feature"))
        {
            TenantId = tenantId
        };

        return host.MessageBus().PreviewSubscriptions(@event).Select(x => x.Destination!).ToArray();
    }

    [Fact]
    public async Task forwarded_event_matched_by_message_implementing_goes_to_a_partitioned_queue()
    {
        using var host = await buildHost(opts =>
            opts.MessagePartitioning.PublishToPartitionedLocalMessaging("stream", 4, t =>
            {
                t.MessagesImplementing<IEvent<PartitionedFeatureEnabled>>();
                t.GroupBy<IEvent>(e => e.TenantId);
            }));

        var destinations = destinationsFor(host, "red");

        destinations.ShouldNotBeEmpty();
        destinations.ShouldAllBe(x => x.Scheme == "local" && x.Host.StartsWith("stream"));
    }

    [Fact]
    public async Task forwarded_event_matched_by_message_type_goes_to_a_partitioned_queue()
    {
        using var host = await buildHost(opts =>
            opts.MessagePartitioning.PublishToPartitionedLocalMessaging("stream", 4, t =>
            {
                t.Message<IEvent<PartitionedFeatureEnabled>>();
                t.GroupBy<IEvent>(e => e.TenantId);
            }));

        var destinations = destinationsFor(host, "red");

        destinations.ShouldNotBeEmpty();
        destinations.ShouldAllBe(x => x.Scheme == "local" && x.Host.StartsWith("stream"));
    }

    [Fact]
    public async Task the_same_group_always_lands_on_the_same_partitioned_queue()
    {
        using var host = await buildHost(opts =>
            opts.MessagePartitioning.PublishToPartitionedLocalMessaging("stream", 4, t =>
            {
                t.MessagesImplementing<IEvent<PartitionedFeatureEnabled>>();
                t.GroupBy<IEvent>(e => e.TenantId);
            }));

        var first = destinationsFor(host, "blue").Single();
        first.Host.ShouldStartWith("stream");
        destinationsFor(host, "blue").Single().ShouldBe(first);
    }

    public record PartitionedFeatureEnabled(string Name);

    public static class PartitionedEventHandler
    {
        public static void Handle(IEvent<PartitionedFeatureEnabled> _)
        {
        }
    }
}
