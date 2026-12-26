using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Marten;
using MartenTests.Distribution.TripDomain;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace MartenTests.Distribution;

/// <summary>
///     marten#6420: a store that keeps the prior version of a projection finds out at its start whether that version is
///     still needed. A node that advertises its capabilities before that is known offers a version that its own daemon
///     refuses to start, and the leader hands it out.
/// </summary>
public class a_starting_node_only_advertises_versions_it_runs_6420
{
    private const string Schema = "prior_not_needed";

    [Theory]
    [InlineData(NodeRole.Serving)]
    [InlineData(NodeRole.Warmup)]
    public async Task a_prior_version_that_is_not_needed_here_is_never_advertised(NodeRole role)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync(Schema, TestContext.Current.CancellationToken);
        }

        // There are events, but no version of the projection was ever built for them, so version 1 has nothing to serve
        await using (var before = DocumentStore.For(m =>
                     {
                         m.Connection(Servers.PostgresConnectionString);
                         m.DatabaseSchemaName = Schema;
                         m.DisableNpgsqlLogging = true;
                     }))
        {
            await using var session = before.LightweightSession();
            session.Events.StartStream(Guid.NewGuid(), new TripStarted());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.NodeRole = role;

                // What the node says at its start is what counts here, not what it corrects on a heartbeat
                opts.Durability.FirstHealthCheckExecution = 1.Hours();
                opts.Durability.HealthCheckPollingTime = 1.Hours();

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = Schema;
                        m.DisableNpgsqlLogging = true;

                        var trip = new Trip2Projection();
                        trip.KeepPriorVersion(1);
                        m.Projections.Add(trip, ProjectionLifecycle.Async);
                    })
                    .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = true);
            }).StartAsync(TestContext.Current.CancellationToken);

        var nodes = await host.GetRuntime().Storage.Nodes.LoadAllNodesAsync(TestContext.Current.CancellationToken);
        var shards = nodes.Single().Capabilities
            .Where(x => x.Scheme == EventSubscriptionAgentFamily.SchemeName)
            .Select(x => x.AbsolutePath).ToArray();

        shards.ShouldHaveSingleItem().ShouldEndWith("/trip/all/v2");
    }
}
