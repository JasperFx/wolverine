using Alba;
using IntegrationTests;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.AspNetCore.Builder;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace IncidentService.Tests;

// GH-6188: the incident service of the IncidentService sample, kept here when the sample moved to
// https://github.com/JasperFx/CritterStackSamples/tree/main/IncidentService for the GH-5004 check in event_model_specs:
// the spec manifest Bobcat.Generators writes into this assembly links the incident slices to IncidentSpecs. The
// application's Program.cs became this fixture.
public sealed class IncidentHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(Servers.PostgresConnectionString);
                opts.DatabaseSchemaName = "incidents";
                opts.DisableNpgsqlLogging = true;

                opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);

                // Use PostgreSQL partitioning
                opts.Events.UseArchivedStreamPartitioning = true;

                opts.Projections.UseIdentityMapForAggregates = true;
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Host.UseWolverine(opts =>
        {
            opts.Policies.AutoApplyTransactions();
            opts.Discovery.IncludeAssembly(typeof(IncidentHost).Assembly);
        });

        builder.Services.AddWolverineHttp();

        Host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints()).StartAsync();
        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

[CollectionDefinition(nameof(IncidentCollection))]
public class IncidentCollection : ICollectionFixture<IncidentHost>;
