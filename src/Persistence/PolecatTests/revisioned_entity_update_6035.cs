using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Polecat;

namespace PolecatTests;

// GH-6035: Update<T> of an IRevisioned Polecat document loaded with [Entity], the ShipmentTracking shape
public class revisioned_entity_update_6035 : RevisionedEntityUpdateCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = "revisioned_entity_update";
        }).IntegrateWithWolverine();

        opts.Services.AddResourceSetupOnStartup();
        opts.Services.AddSingleton<IRevisionedCounterRacer, PolecatRevisionedCounterRacer>();
    }

    protected override async Task<RevisionedCounter?> LoadAsync(Guid id)
    {
        await using var session = Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        return await session.LoadAsync<RevisionedCounter>(id);
    }
}

public class PolecatRevisionedCounterRacer(IDocumentStore store) : IRevisionedCounterRacer
{
    public async Task WriteAsync(Guid id)
    {
        await using var session = store.LightweightSession();
        var counter = (await session.LoadAsync<RevisionedCounter>(id))!;
        counter.Count += IRevisionedCounterRacer.Bump;
        session.UpdateRevision(counter, counter.Version + 1);
        await session.SaveChangesAsync();
    }
}
