using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.RavenDb;

namespace RavenDbTests;

// GH-6204. The RavenDB outbox recovery took every row for a destination, whatever its owner, and claimed them with an
// unconditional patch
[Collection("raven")]
public class outbox_recovery_ownership_6204 : OutboxRecoveryOwnershipCompliance
{
    private readonly IDocumentStore _store;

    public outbox_recovery_ownership_6204(DatabaseFixture fixture)
    {
        // A brand new database for every test method
        _store = fixture.StartRavenStore();
    }

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.UseRavenDbPersistence();

        // An instance rather than a factory, so the host does not dispose the fixture's store
        opts.Services.AddSingleton(_store);
    }
}
