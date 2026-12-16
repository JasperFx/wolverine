using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RavenDb;

namespace RavenDbTests;

// GH-5669: parent and child saga links kept with each saga's state as RavenDB documents
[Collection("raven")]
public class saga_children_5669 : SagaChildrenCompliance
{
    private DatabaseFixture? _driver;
    private IDocumentStore? _store;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        // The same store for the host that restarts the application
        _driver ??= new DatabaseFixture();
        _store ??= _driver.StartRavenStore();

        opts.Services.AddSingleton(_store);
        opts.UseRavenDbPersistence();
    }

    protected override ValueTask CleanUpAsync()
    {
        _store?.Dispose();
        _driver?.Dispose();
        return ValueTask.CompletedTask;
    }
}
