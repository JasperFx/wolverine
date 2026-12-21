using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Raven.Client.Documents;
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
/// GH-6829. The deterministic case from the issue: a stale execution's save, carrying the inbox mark, for an envelope
/// another execution already marked Handled
/// </summary>
[Collection("raven")]
public class handled_elsewhere_fence_commit_6829 : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore theStore = null!;
    private IHost theHost = null!;

    public handled_elsewhere_fence_commit_6829(DatabaseFixture fixture)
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

    [Fact]
    public async Task a_commit_for_an_envelope_handled_elsewhere_is_refused()
    {
        var runtime = theHost.GetRuntime();

        // The stale node holds the envelope as Incoming, while another execution has already marked it Handled
        var envelope = ObjectMother.Envelope();
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);
        envelope.WasPersistedInInbox = true;
        await runtime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        envelope.Status = EnvelopeStatus.Incoming;

        var context = new MessageContext(runtime);
        context.ReadEnvelope(envelope, Substitute.For<IChannelCallback>());
        using var session = theStore.OpenAsyncSession();
        await context.EnlistInOutboxAsync(new RavenDbEnvelopeTransaction(session, context));

        await session.StoreAsync(new RavenInboxMarkDoc { Id = "stale-work" }, Token);
        RavenDbInboxMarking.QueueInboxMark(context, session);

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(() =>
            RavenDbInboxMarking.SaveChangesAsync(session, context, Token));

        using var check = theStore.OpenAsyncSession();
        (await check.LoadAsync<RavenInboxMarkDoc>("stale-work", Token))
            .ShouldBeNull("The stale execution's work was committed a second time");
    }
}
