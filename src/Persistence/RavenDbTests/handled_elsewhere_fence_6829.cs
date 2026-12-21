using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace RavenDbTests;

/// <summary>
/// GH-6829. On PostgreSQL a handler's commit is refused when another execution already marked its envelope Handled
/// (GH-5423): a node that stalled mid-handler while its message was recovered and handled elsewhere does not commit
/// that work a second time. RavenDB had no such fence. The inbox mark that rides the handler's own save (GH-6824) now
/// refuses an envelope that is already Handled, which fails the whole batch, and the message is discarded as a
/// duplicate. A handler's own Eager Handled document is not "elsewhere", and still commits.
/// </summary>
[Collection("raven")]
public class handled_elsewhere_fence_6829 : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore theStore = null!;
    private IHost theHost = null!;

    public handled_elsewhere_fence_6829(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        FinishedElsewhereHandler.Attempts = 0;
        theStore = _fixture.StartRavenStore();

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FinishedElsewhereHandler))
                    .IncludeType(typeof(FencedSaga));

                opts.Services.AddSingleton(theStore);
                opts.UseRavenDbPersistence();
                opts.Policies.AutoApplyTransactions();

                opts.LocalQueueFor<FinishedElsewhere>().UseDurableInbox();
                opts.LocalQueueFor<StartFencedSaga>().UseDurableInbox();
                opts.LocalQueueFor<FinishFencedSagaElsewhere>().UseDurableInbox();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theStore.Dispose();
    }

    [Fact]
    public async Task a_handler_whose_message_finished_elsewhere_is_discarded_without_its_work()
    {
        var message = new FinishedElsewhere(Guid.NewGuid().ToString());
        await theHost.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(message);

        FinishedElsewhereHandler.Attempts.ShouldBe(1, "The refused commit was retried instead of discarded");

        using (var session = theStore.OpenAsyncSession())
        {
            (await session.LoadAsync<RavenInboxMarkDoc>(message.Id, Token)).ShouldBeNull();
        }

        var counts = await theHost.GetRuntime().Storage.Admin.FetchCountsAsync();
        counts.DeadLetter.ShouldBe(0, "The duplicate was dead-lettered instead of discarded");
    }

    [Fact]
    public async Task a_saga_commit_for_an_envelope_handled_elsewhere_is_refused()
    {
        var id = Guid.NewGuid().ToString();
        await theHost.SendMessageAndWaitAsync(new StartFencedSaga(id));

        await theHost.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new FinishFencedSagaElsewhere(id));

        using var session = theStore.OpenAsyncSession();
        var saga = await session.LoadAsync<FencedSaga>(id, Token);
        saga.ShouldNotBeNull();
        saga.Count.ShouldBe(0, "The saga's work for a message finished elsewhere was committed");

        (await theHost.GetRuntime().Storage.Admin.FetchCountsAsync()).DeadLetter.ShouldBe(0);
    }
}

public record FinishedElsewhere(string Id);

[WolverineIgnore]
public static class FinishedElsewhereHandler
{
    public static int Attempts;

    public static async Task Handle(FinishedElsewhere message, IAsyncDocumentSession session, Envelope envelope,
        IWolverineRuntime runtime)
    {
        Interlocked.Increment(ref Attempts);
        await session.StoreAsync(new RavenInboxMarkDoc { Id = message.Id });

        // Another node, which recovered this message while this one stalled, finishes it first
        await runtime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
    }
}

public record StartFencedSaga(string Id);

public record FinishFencedSagaElsewhere(string Id);

[WolverineIgnore]
public class FencedSaga : Saga
{
    public string Id { get; set; } = null!;
    public int Count { get; set; }

    public static FencedSaga Start(StartFencedSaga message) => new() { Id = message.Id };

    public async Task Handle(FinishFencedSagaElsewhere message, Envelope envelope, IWolverineRuntime runtime)
    {
        Count++;
        await runtime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
    }
}
