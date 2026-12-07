using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Events;
using MartenTests.Distribution.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace MartenTests.Distribution;

// FindAgentUriAsync for a tenant's shard of a VERSIONED projection on a tenant-partitioned store. The tenant rides in
// the shard's RelativeUrl after the version (versionedcounter/all/v2/tenant1), and the per-tenant lookup composed the
// tenant's shard as ShardName.Compose(name, shardKey, tenantId), dropping the version, so it matched nothing. Tooling
// that pauses or restarts one tenant's shard (CritterWatch) was told there was no such agent while it was running.
// The unversioned projection beside it is the control.
public class find_agent_uri_for_versioned_tenant_shard(ITestOutputHelper output) : PostgresqlContext, IAsyncLifetime
{
    // Letters/digits/underscores only: the tenant id doubles as the partition suffix.
    private const string Tenant1 = "tenant1";
    private const string Tenant2 = "tenant2";

    private IHost theHost = null!;

    // Unique schema per run: managed partitions created in one run break the next run's resource setup.
    private readonly string theSchema = "fau_ver_" + Guid.NewGuid().ToString("N")[..8];

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();

                opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = theSchema;

                        m.Events.StreamIdentity = StreamIdentity.AsString;
                        m.Events.TenancyStyle = TenancyStyle.Conjoined;
                        m.Events.AppendMode = EventAppendMode.Quick;
                        m.Events.UseTenantPartitionedEvents = true;

                        m.Schema.For<VersionedCounter>().MultiTenanted();
                        m.Schema.For<UnversionedCounter>().MultiTenanted();
                        m.Projections.Snapshot<VersionedCounter>(SnapshotLifecycle.Async);
                        m.Projections.Snapshot<UnversionedCounter>(SnapshotLifecycle.Async);
                    })
                    .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = true);

                opts.Services.AddSingleton<ILoggerProvider>(new OutputLoggerProvider(output));
                opts.Discovery.DisableConventionalDiscovery();
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
            }).StartAsync();

        await theHost.Services.GetRequiredService<IDocumentStore>().Advanced.AddMartenManagedTenantsAsync(default,
            new Dictionary<string, string> { [Tenant1] = Tenant1, [Tenant2] = Tenant2 });
    }

    public async ValueTask DisposeAsync()
    {
        theHost.GetRuntime().Agents.DisableHealthChecks();
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task resolves_a_tenant_shard_of_a_versioned_projection()
    {
        await theHost.WaitUntilAssumesLeadershipAsync(10.Seconds());

        // Two projections x two tenants
        await theHost.WaitUntilAssignmentsChangeTo(w =>
        {
            w.AgentScheme = EventSubscriptionAgentFamily.SchemeName;
            w.ExpectRunningAgents(theHost, 4);
        }, 60.Seconds());

        var family = theHost.Services.GetServices<IAgentFamily>().OfType<EventSubscriptionAgentFamily>().Single();
        var known = await family.SupportedAgentsAsync();
        foreach (var uri in known) output.WriteLine(uri.ToString());

        var control = await family.FindAgentUriAsync("UnversionedCounter:All", Tenant1,
            TestContext.Current.CancellationToken);
        control.ShouldNotBeNull();
        control.AbsolutePath.ShouldEndWith("/unversionedcounter/all/tenant1");

        var versioned = await family.FindAgentUriAsync("VersionedCounter:V2:All", Tenant1,
            TestContext.Current.CancellationToken);
        versioned.ShouldNotBeNull();
        versioned.AbsolutePath.ShouldEndWith("/versionedcounter/all/v2/tenant1");
        known.ShouldContain(versioned);

        // The other tenant's shard, not the first match on the projection
        (await family.FindAgentUriAsync("VersionedCounter:V2:All", Tenant2, TestContext.Current.CancellationToken))!
            .AbsolutePath.ShouldEndWith("/versionedcounter/all/v2/tenant2");

        // A version that is not registered still resolves to nothing
        (await family.FindAgentUriAsync("VersionedCounter:V3:All", Tenant1, TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }
}

public record VersionedCounterChanged(int Amount);

[ProjectionVersion(2)]
public class VersionedCounter
{
    public string Id { get; set; } = null!;
    public int Total { get; set; }
    public void Apply(VersionedCounterChanged e) => Total += e.Amount;
}

public class UnversionedCounter
{
    public string Id { get; set; } = null!;
    public int Total { get; set; }
    public void Apply(VersionedCounterChanged e) => Total += e.Amount;
}
