using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;
using Wolverine.CosmosDb.Internals;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace CosmosDbTests;

/// <summary>
/// GH-6316. The eager idempotency check writes the Handled document and relies on the write failing for an
/// envelope that was already handled. <c>UpsertItemAsync</c> overwrote an existing document instead of raising a
/// 409 Conflict, so the check never reported a duplicate and a redelivered message was handled again.
/// </summary>
[Collection("cosmosdb")]
public class eager_idempotency_detects_a_duplicate_6316 : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private IHost theHost = null!;

    public eager_idempotency_detects_a_duplicate_6316(AppFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ClearAll();

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                opts.Services.AddSingleton(_fixture.Client);
                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    // GH-6826: the check claims the message, and the commit turns the claim into the Handled record
    private async Task<bool> checkAsync(Envelope envelope)
    {
        var context = new MessageContext(theHost.GetRuntime());
        context.ReadEnvelope(envelope, Substitute.For<IChannelCallback>());
        var transaction = new CosmosDbEnvelopeTransaction(_fixture.Container, context);

        var ok = await transaction.TryMakeEagerIdempotencyCheckAsync(envelope, new DurabilitySettings(), Token);
        if (ok) await transaction.CommitAsync(Token);

        return ok;
    }

    [Fact]
    public async Task the_first_check_succeeds()
    {
        var envelope = ObjectMother.Envelope();

        (await checkAsync(envelope)).ShouldBeTrue();

        var persisted = (await theHost.GetRuntime().Storage.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        persisted.Status.ShouldBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task a_second_check_for_a_handled_envelope_is_a_duplicate()
    {
        var envelope = ObjectMother.Envelope();
        (await checkAsync(envelope)).ShouldBeTrue();

        // The redelivery: same envelope id
        envelope.WasPersistedInInbox = false;

        (await checkAsync(envelope)).ShouldBeFalse();
    }
}
