using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.RavenDb;
using Wolverine.Tracking;

namespace RavenDbTests;

/// <summary>
/// GH-RAVEN-EAGER. The RavenDB transactional middleware never emitted the Eager idempotency check, so
/// <c>AutoApplyTransactions(IdempotencyStyle.Eager)</c> and <c>[Transactional(IdempotencyStyle.Eager)]</c> did nothing
/// on RavenDB: no Handled document was written, and a redelivery of the same message ran the handler again. GH-6316
/// fixed the check itself, but nothing called it from a transactional handler.
/// </summary>
[Collection("raven")]
public class eager_idempotency_on_transactional_handlers : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore theStore = null!;
    private IHost theHost = null!;

    public eager_idempotency_on_transactional_handlers(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theStore = _fixture.StartRavenStore();

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RavenEagerHandler));

                opts.Services.AddSingleton(theStore);
                opts.UseRavenDbPersistence();
                opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theStore.Dispose();
    }

    [Fact]
    public async Task an_eager_transactional_handler_records_the_message_as_handled()
    {
        await theHost.SendMessageAndWaitAsync(new RavenEagerMessage(Guid.NewGuid().ToString()));

        var counts = await theHost.GetRuntime().Storage.Admin.FetchCountsAsync();
        counts.Handled.ShouldBe(1, "No Eager idempotency check ran, so a redelivery of this message would run again");
    }
}

public record RavenEagerMessage(string Id);

[WolverineIgnore]
public static class RavenEagerHandler
{
    public static Task Handle(RavenEagerMessage message, IAsyncDocumentSession session)
    {
        return session.StoreAsync(new RavenInboxMarkDoc { Id = message.Id });
    }
}
