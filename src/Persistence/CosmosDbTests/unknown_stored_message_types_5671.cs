using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;

namespace CosmosDbTests;

// GH-5671
[Collection("cosmosdb")]
public class unknown_stored_message_types_on_cosmosdb : UnknownStoredMessageTypesCompliance
{
    private readonly AppFixture _fixture;

    public unknown_stored_message_types_on_cosmosdb(AppFixture fixture)
    {
        _fixture = fixture;
    }

    protected override Task beforeEachAsync() => _fixture.ClearAll();

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
        opts.Services.AddSingleton(_fixture.Client);
    }
}
