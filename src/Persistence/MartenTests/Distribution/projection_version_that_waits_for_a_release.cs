using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using MartenTests.Distribution.Support;
using MartenTests.Distribution.TripDomain;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace MartenTests.Distribution;

/// <summary>
///     marten#6420: a green node brings version 2 of a projection that waits for its release, next to a blue leader
///     that doesn't know that version. Nothing runs it until it is released, and the release reaches the cluster
///     through the green node advertising its capabilities again.
/// </summary>
public class projection_version_that_waits_for_a_release(ITestOutputHelper output) : SingleTenantContext(output)
{
    [Theory]
    [InlineData(NodeRole.Serving)]
    [InlineData(NodeRole.Warmup)]
    public async Task starts_on_the_green_node_once_it_is_released(NodeRole greenRole)
    {
        var green = await startGreenHostAsync(x => x.StartWhenReleased(), greenRole);

        // Only green has these two, so it takes part in the distribution by now
        await waitForAsync(() => runs(green, "/starting/all") && runs(green, "/ending/all"));
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);

        runs(green, "/trip/all/v2").ShouldBeFalse();
        runs(theOriginalHost, "/trip/all").ShouldBeTrue();

        // Another process, like the command line
        await using (var elsewhere = DocumentStore.For(m =>
                     {
                         m.Connection(Servers.PostgresConnectionString);
                         m.DatabaseSchemaName = "csp";
                         m.DisableNpgsqlLogging = true;
                         m.Projections.Add<Trip2Projection>(ProjectionLifecycle.Async, x => x.StartWhenReleased());
                     }))
        {
            (await ((IEventStore)elsewhere).ProjectionRollouts!.ReleaseAsync("Trip", 2,
                TestContext.Current.CancellationToken)).ShouldBeTrue();
        }

        await waitForAsync(() => runs(green, "/trip/all/v2"));

        // Blue is still the leader, never gets the version it doesn't have, and keeps its own
        theOriginalHost.GetRuntime().IsLeader().ShouldBeTrue();
        runs(theOriginalHost, "/trip/all/v2").ShouldBeFalse();
        runs(theOriginalHost, "/trip/all").ShouldBeTrue();
    }

    private static bool runs(IHost host, string shard) => host.GetRuntime().Agents.AllRunningAgentUris()
        .Any(x => x.Scheme == EventSubscriptionAgentFamily.SchemeName && x.AbsolutePath.EndsWith(shard));

    private static async Task waitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (!condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "The agents were not assigned as expected in time");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
