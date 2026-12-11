using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RavenDb;

namespace RavenDbTests;

// GH-6429: counting a RavenDB saga that was never stored creates no collection and no auto-index (a query on a field
// creates one), and reads zero
[Collection("raven")]
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private DatabaseFixture? _driver;
    private IDocumentStore? _store;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddSingleton(_store!);
        opts.UseRavenDbPersistence();
    }

    protected override Task DropSagaStorageAsync()
    {
        // A new database for every test
        _driver = new DatabaseFixture();
        _store = _driver.StartRavenStore();
        return Task.CompletedTask;
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        var statistics = await _store!.Maintenance.SendAsync(new GetCollectionStatisticsOperation());
        var collection = _store.Conventions.FindCollectionName(typeof(NeverStartedCountedSaga));
        if (statistics.Collections.ContainsKey(collection)) return true;

        var indexes = await _store.Maintenance.SendAsync(new GetIndexNamesOperation(0, 1000));
        return indexes.Any(x => x.Contains(collection, StringComparison.OrdinalIgnoreCase));
    }

    protected override ValueTask CleanUpAsync()
    {
        _store?.Dispose();
        _driver?.Dispose();
        return ValueTask.CompletedTask;
    }
}
