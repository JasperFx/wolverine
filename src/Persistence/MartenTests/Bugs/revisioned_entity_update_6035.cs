using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;

namespace MartenTests.Bugs;

// GH-6035: Update<T> of an IRevisioned Marten document loaded with [Entity]
public class revisioned_entity_update_6035 : RevisionedEntityUpdateCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(x =>
        {
            x.Connection(Servers.PostgresConnectionString);
            x.DatabaseSchemaName = "revisioned_entity_update";
            x.AutoCreateSchemaObjects = AutoCreate.All;
        }).IntegrateWithWolverine();

        opts.Services.AddSingleton<IRevisionedCounterRacer, MartenRevisionedCounterRacer>();
    }

    protected override async Task<RevisionedCounter?> LoadAsync(Guid id)
    {
        await using var session = Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        return await session.LoadAsync<RevisionedCounter>(id);
    }
}

public class MartenRevisionedCounterRacer(IDocumentStore store) : IRevisionedCounterRacer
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
