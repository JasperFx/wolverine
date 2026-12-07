using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;

namespace CosmosDbTests;

// GH-6205. Scheduled messages still waiting, unsent, in the Cosmos DB outbox
[Collection("cosmosdb")]
public class outbox_scheduled_message_cancellation_compliance : OutboxScheduledMessageCancellationCompliance
{
    private readonly AppFixture _fixture;

    public outbox_scheduled_message_cancellation_compliance(AppFixture fixture)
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
