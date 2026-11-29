using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Fisher;

namespace FisherTests;

// GH-6035: Update<T> of an IRevisioned Fisher document loaded with [Entity]
public class revisioned_entity_update_6035 : RevisionedEntityUpdateCompliance
{
    private FisherTestDatabase? _database;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        _database = Servers.CreateDatabase("revisioned_entity_update");
        opts.Services.AddFisher(m =>
            {
                m.Connection(_database.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        opts.Services.AddSingleton<IRevisionedCounterRacer, FisherRevisionedCounterRacer>();
    }

    protected override async Task<RevisionedCounter?> LoadAsync(Guid id)
    {
        await using var session = Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        return await session.LoadAsync<RevisionedCounter>(id);
    }

    protected override ValueTask CleanUpAsync()
    {
        _database?.Dispose();
        return ValueTask.CompletedTask;
    }
}

public class FisherRevisionedCounterRacer(IDocumentStore store) : IRevisionedCounterRacer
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
