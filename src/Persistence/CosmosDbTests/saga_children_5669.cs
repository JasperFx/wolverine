using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.CosmosDb;

namespace CosmosDbTests;

// GH-5669: parent and child saga links kept with each saga's state
[Collection("cosmosdb")]
public class saga_children_5669 : SagaChildrenCompliance
{
    private readonly AppFixture _fixture;

    public saga_children_5669(AppFixture fixture)
    {
        _fixture = fixture;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddSingleton(_fixture.Client);
        opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
    }
}
