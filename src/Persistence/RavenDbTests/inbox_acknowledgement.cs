using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.Indexes;
using Wolverine;
using Wolverine.RavenDb.Internals;
using Wolverine.Transports;

namespace RavenDbTests;

[Collection("raven")]
public class inbox_acknowledgement(DatabaseFixture fixture)
{
    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task batch_completes_a_document_that_arrives_after_the_first_write(MessageIdentity identity)
    {
        using var store = fixture.StartRavenStore();
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        await using var provider = new RavenDbMessageStore(store, options);
        var present = message(Guid.NewGuid(), "present");
        var late = message(identity == MessageIdentity.IdOnly ? Guid.NewGuid() : present.Id, "late");
        var control = message(identity == MessageIdentity.IdOnly ? Guid.NewGuid() : present.Id, "control");
        await provider.Inbox.StoreIncomingAsync([present, control]);
        await store.Maintenance.SendAsync(new StopIndexingOperation(), TestContext.Current.CancellationToken);

        var completion = provider.Inbox.MarkIncomingEnvelopeAsHandledAsync([present, late, present]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        // The present document becoming Handled proves Raven has seen the incomplete batch.
        await waitForFirstWrite(provider, present, completion, timeout.Token);

        var firstWrite = await settlement(store, provider.IdentityFor(present), timeout.Token);
        await provider.Inbox.StoreIncomingAsync(late);
        await completion.WaitAsync(timeout.Token);

        Assert.Equal(firstWrite, await settlement(store, provider.IdentityFor(present), timeout.Token));
        await settlement(store, provider.IdentityFor(late), timeout.Token);
        using var session = store.OpenAsyncSession();
        var untouched = await session.LoadAsync<IncomingMessage>(provider.IdentityFor(control), timeout.Token);
        Assert.Equal(EnvelopeStatus.Incoming, untouched.Status);
        Assert.Equal(control.OwnerId, untouched.OwnerId);
        Assert.Null(untouched.KeepUntil);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task repeated_single_and_batch_completions_preserve_the_original_expiry(bool numericEnums)
    {
        using var database = fixture.StartRavenStore();
        using var store = new DocumentStore { Urls = database.Urls, Database = database.Database };
        store.Conventions.SaveEnumsAsIntegers = numericEnums;
        store.Initialize();
        var logger = Substitute.For<ILogger<RavenDbMessageStore>>();
        await using var provider = new RavenDbMessageStore(store, new WolverineOptions(), logger);
        var envelope = message(Guid.NewGuid(), "repeat");
        var id = provider.IdentityFor(envelope);
        var token = TestContext.Current.CancellationToken;
        await provider.Inbox.StoreIncomingAsync(envelope);

        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        var first = await settlement(store, id, token);
        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync([envelope, envelope]);

        Assert.Equal(first, await settlement(store, id, token));
        Assert.Empty(logger.ReceivedCalls());
    }

    [Fact]
    public async Task a_purged_document_is_reported_once()
    {
        using var store = fixture.StartRavenStore();
        var logger = Substitute.For<ILogger<RavenDbMessageStore>>();
        var clock = new ImmediateRetryClock();
        await using var provider = new RavenDbMessageStore(store, new WolverineOptions(), logger)
        {
            AcknowledgementRetryClock = clock
        };
        var envelope = message(Guid.NewGuid(), "purged");
        var token = TestContext.Current.CancellationToken;
        await provider.Inbox.StoreIncomingAsync(envelope);
        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        var first = await settlement(store, provider.IdentityFor(envelope), token);
        Assert.Equal(1, await provider.DeleteExpiredHandledAsync(first.KeepUntil.AddMinutes(1), 10, token));

        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope)
            .WaitAsync(TimeSpan.FromSeconds(20), token);

        Assert.True(clock.GetUtcNow() > clock.Start);
        var warning = Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));
        Assert.Equal(LogLevel.Warning, warning.GetArguments()[0]);
        var detail = warning.GetArguments()[2]!.ToString();
        Assert.Contains(provider.IdentityFor(envelope), detail);
        using var after = store.OpenAsyncSession();
        Assert.Null(await after.LoadAsync<IncomingMessage>(provider.IdentityFor(envelope), token));
    }

    [Fact]
    public async Task an_id_in_another_collection_is_ignored()
    {
        using var store = fixture.StartRavenStore();
        var logger = Substitute.For<ILogger<RavenDbMessageStore>>();
        await using var provider = new RavenDbMessageStore(store, new WolverineOptions(), logger);
        var envelope = message(Guid.NewGuid(), "collision");
        var id = provider.IdentityFor(envelope);
        var token = TestContext.Current.CancellationToken;
        using var before = store.OpenAsyncSession();
        var other = new OtherDocument();
        await before.StoreAsync(other, id, token);
        await before.SaveChangesAsync(token);

        await provider.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        using var after = store.OpenAsyncSession();
        var untouched = await after.LoadAsync<OtherDocument>(id, token);
        Assert.Equal(before.Advanced.GetChangeVectorFor(other), after.Advanced.GetChangeVectorFor(untouched));
        Assert.Empty(logger.ReceivedCalls());
    }

    [Fact]
    public async Task shutdown_cancels_a_pending_acknowledgement()
    {
        using var store = fixture.StartRavenStore();
        var options = new WolverineOptions();
        await using var provider = new RavenDbMessageStore(store, options);
        var present = message(Guid.NewGuid(), "present");
        await provider.Inbox.StoreIncomingAsync(present);
        var completion = provider.Inbox.MarkIncomingEnvelopeAsHandledAsync([present, message(Guid.NewGuid(), "late")]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await waitForFirstWrite(provider, present, completion, timeout.Token);

        options.Durability.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
    }

    private static async Task waitForFirstWrite(RavenDbMessageStore provider, Envelope present, Task completion,
        CancellationToken token)
    {
        while (!completion.IsCompleted && !await provider.Inbox.IsHandledAsync(present, token))
        {
            await Task.Delay(10, token);
        }
    }

    private static async Task<(DateTimeOffset KeepUntil, string Version)> settlement(IDocumentStore store,
        string id, CancellationToken token)
    {
        using var session = store.OpenAsyncSession();
        var row = await session.LoadAsync<IncomingMessage>(id, token);
        Assert.Equal(EnvelopeStatus.Handled, row.Status);
        Assert.Equal(TransportConstants.AnyNode, row.OwnerId);
        Assert.NotNull(row.KeepUntil);
        Assert.Equal(row.KeepUntil, DateTimeOffset.Parse(session.Advanced.GetMetadataFor(row).GetString("@expires")));
        return (row.KeepUntil.Value, session.Advanced.GetChangeVectorFor(row));
    }

    private sealed class ImmediateRetryClock : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Advance(dueTime);
            return timer;
        }
    }

    private class OtherDocument;

    private static Envelope message(Guid id, string queue) => new()
    {
        Id = id,
        Destination = new Uri($"local://{queue}/"),
        MessageType = "Synthetic",
        Data = [1],
        OwnerId = 13,
        Status = EnvelopeStatus.Incoming
    };
}
