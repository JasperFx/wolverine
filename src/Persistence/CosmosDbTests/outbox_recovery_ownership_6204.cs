using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.CosmosDb;

namespace CosmosDbTests;

// GH-6204. The Cosmos DB outbox recovery took every row for a destination, whatever its owner, and claimed them with an
// unconditional replace
[Collection("cosmosdb")]
public class outbox_recovery_ownership_6204 : OutboxRecoveryOwnershipCompliance
{
    private readonly AppFixture _fixture;

    public outbox_recovery_ownership_6204(AppFixture fixture)
    {
        _fixture = fixture;
    }

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.UseCosmosDbPersistence(AppFixture.DatabaseName);

        // Every test in the "cosmosdb" collection shares the one emulator client
        opts.Services.AddSingleton(_fixture.Client);
    }

    protected override Task resetStateAsync(IHost host)
    {
        return _fixture.ClearAll();
    }
}
