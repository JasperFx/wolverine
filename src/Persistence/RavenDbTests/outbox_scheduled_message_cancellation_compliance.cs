using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.RavenDb;

namespace RavenDbTests;

// GH-6200. Scheduled messages still waiting, unsent, in the RavenDB outbox
[Collection("raven")]
public class outbox_scheduled_message_cancellation_compliance : OutboxScheduledMessageCancellationCompliance
{
    private readonly IDocumentStore _store;

    public outbox_scheduled_message_cancellation_compliance(DatabaseFixture fixture)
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
