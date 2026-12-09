using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6336. IActorRegistry.StopAsync() completes a tenant's actor in the tenant's own Marten session, here under
// conjoined tenancy, and drops it from the registry. The same actor id in another tenant is left alone
public abstract class marten_tenant_actor_stop_6336<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6336");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TenantTallyActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;

                    // Every tenant's actors in one table, told apart by their tenant id
                    m.Policies.AllDocumentsAreMultiTenanted();
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tenant-tallies", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task sendAsync(object message, string tenant) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds())
        .ExecuteAndWaitAsync(c => c.SendAsync(message, new DeliveryOptions { TenantId = tenant }).AsTask());

    private async Task<TenantTallyActor?> loadAsync(Guid id, string tenant)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession(tenant);
        return await session.LoadAsync<TenantTallyActor>(id);
    }

    [Fact]
    public async Task stopping_a_tenants_actor_completes_it_in_the_tenants_session()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartTenantTally(id), "red");
        await sendAsync(new StartTenantTally(id), "blue");

        (await loadAsync(id, "red")).ShouldNotBeNull();

        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var red = new Uri($"actor://tenant-tally/red/{id}");

        var result = await registry.StopAsync(red, TestContext.Current.CancellationToken);
        result.Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(async () => await registry.FindAsync(red) == null);
        await Poll.UntilAsync(async () => await loadAsync(id, "red") == null);

        // The same id in another tenant is another actor
        (await loadAsync(id, "blue")).ShouldNotBeNull();
        (await registry.FindAsync(new Uri($"actor://tenant-tally/blue/{id}"), TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("tenant-tally")]
public class TenantTallyActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public static TenantTallyActor Start(StartTenantTally command) => new() { Id = command.Id };

    public void Handle(AddToTenantTally command) => Total += command.Amount;
}

public record StartTenantTally(Guid Id);

public record AddToTenantTally(Guid Id, int Amount);

// The backends this specification runs on
public class marten_tenant_actor_stop_6336_on_postgresql : marten_tenant_actor_stop_6336<PostgresqlActors>;
