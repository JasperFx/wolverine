using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Raven.Client.Documents;
using Raven.Client.Exceptions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace RavenDbTests;

/// <summary>
/// GH-6316. The eager idempotency check writes the Handled document and relies on the write failing for an
/// envelope that was already handled. <c>session.StoreAsync</c> replaced an existing document instead, so the
/// check never reported a duplicate and a redelivered message was handled again.
/// </summary>
[Collection("raven")]
public class eager_idempotency_detects_a_duplicate_6316 : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore theStore = null!;
    private IHost theHost = null!;

    public eager_idempotency_detects_a_duplicate_6316(DatabaseFixture fixture)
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
                opts.Discovery.DisableConventionalDiscovery();
                opts.Services.AddSingleton(theStore);
                opts.UseRavenDbPersistence();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theStore.Dispose();
    }

    private async Task<bool> checkAndCommitAsync(Envelope envelope)
    {
        using var session = theStore.OpenAsyncSession();
        var transaction = transactionFor(session, envelope);

        var ok = await transaction.TryMakeEagerIdempotencyCheckAsync(envelope, new DurabilitySettings(), Token);
        if (ok) await session.SaveChangesAsync(Token);

        return ok;
    }

    private RavenDbEnvelopeTransaction transactionFor(Raven.Client.Documents.Session.IAsyncDocumentSession session,
        Envelope envelope)
    {
        var context = new MessageContext(theHost.GetRuntime());
        context.ReadEnvelope(envelope, Substitute.For<IChannelCallback>());
        return new RavenDbEnvelopeTransaction(session, context);
    }

    [Fact]
    public async Task the_first_check_succeeds()
    {
        var envelope = ObjectMother.Envelope();

        (await checkAndCommitAsync(envelope)).ShouldBeTrue();

        var persisted = (await theHost.GetRuntime().Storage.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        persisted.Status.ShouldBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task a_second_check_for_a_handled_envelope_is_a_duplicate()
    {
        var envelope = ObjectMother.Envelope();
        (await checkAndCommitAsync(envelope)).ShouldBeTrue();

        // The redelivery: same envelope id, fresh session
        envelope.WasPersistedInInbox = false;

        (await checkAndCommitAsync(envelope)).ShouldBeFalse();
    }

    [Fact]
    public async Task two_concurrent_checks_cannot_both_commit()
    {
        var envelope = ObjectMother.Envelope();

        using var first = theStore.OpenAsyncSession();
        using var second = theStore.OpenAsyncSession();

        // Both look before either commits, so neither sees the other's document
        (await transactionFor(first, envelope)
            .TryMakeEagerIdempotencyCheckAsync(envelope, new DurabilitySettings(), Token)).ShouldBeTrue();
        envelope.WasPersistedInInbox = false;
        (await transactionFor(second, envelope)
            .TryMakeEagerIdempotencyCheckAsync(envelope, new DurabilitySettings(), Token)).ShouldBeTrue();

        await first.SaveChangesAsync(Token);

        // The second commit must fail rather than overwrite the first one's Handled document
        await Should.ThrowAsync<ConcurrencyException>(() => second.SaveChangesAsync(Token));
    }
}
