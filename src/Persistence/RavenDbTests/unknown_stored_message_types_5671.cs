using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.RavenDb;

namespace RavenDbTests;

// GH-5671
[Collection("raven")]
public class unknown_stored_message_types_on_ravendb : UnknownStoredMessageTypesCompliance
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore _store = null!;

    public unknown_stored_message_types_on_ravendb(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    protected override Task beforeEachAsync()
    {
        _store = _fixture.StartRavenStore();
        return Task.CompletedTask;
    }

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.UseRavenDbPersistence();
        opts.Services.AddSingleton(_store);
    }
}
