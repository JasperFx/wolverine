using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.DataArchival;
using Raven.Client.Documents.Subscriptions;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.Runtime.Serialization;

namespace RavenDbTests;

[Collection("raven")]
public class DeadLetterReplayTests(DatabaseFixture fixture)
{
    private const string Name = "WolverineDeadLetterReplay";
    private static CancellationToken token => TestContext.Current.CancellationToken;

    private static Task<IHost> startHost(IDocumentStore store, MessageIdentity identity = MessageIdentity.IdOnly)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageIdentity = identity;
                // Inspect the persisted move before the inbox poller can claim it.
                opts.Durability.DurabilityAgentEnabled = false;
                opts.Services.AddSingleton(store);
                opts.UseRavenDbPersistence();
            })
            .StartAsync(token);
    }

    private static async Task<SubscriptionState> replaySubscription(IDocumentStore store)
    {
        var subscriptions = await store.Subscriptions.GetSubscriptionsAsync(0, 100, token: token);
        return subscriptions.Where(x => x.Query.Contains("Replayable")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ReusesTheReplaySubscriptionAfterRestart()
    {
        using var store = fixture.StartRavenStore();
        long originalId;
        using (var first = await startHost(store))
        {
            originalId = (await replaySubscription(store)).SubscriptionId;
            await first.StopAsync(token);
        }

        using var second = await startHost(store);
        (await replaySubscription(store)).SubscriptionId.ShouldBe(originalId);
        await second.StopAsync(token);
    }

    [Theory]
    [InlineData(NodeRole.Warmup, NodeWorkloads.All, false)]
    [InlineData(NodeRole.Serving, NodeWorkloads.None, false)]
    [InlineData(NodeRole.Serving, NodeWorkloads.Messaging, true)]
    public async Task OnlyServingMessagingNodesProvisionReplay(NodeRole role, NodeWorkloads workloads, bool expected)
    {
        using var store = fixture.StartRavenStore();
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.NodeRole = role;
                opts.Durability.Workloads = workloads;
                opts.Services.AddSingleton(store);
                opts.UseRavenDbPersistence();
            }).StartAsync(token);

        var subscriptions = await store.Subscriptions.GetSubscriptionsAsync(0, 100, token: token);
        subscriptions.Any(x => x.Query.Contains("Replayable")).ShouldBe(expected);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task ConcurrentHostsProvisionOneSubscription()
    {
        using var store = fixture.StartRavenStore();
        var hosts = await Task.WhenAll(startHost(store), startHost(store));
        using var first = hosts[0];
        using var second = hosts[1];
        var subscription = await replaySubscription(store);
        subscription.SubscriptionName.ShouldBe(Name);
        subscription.ArchivedDataProcessingBehavior.ShouldBe(ArchivedDataProcessingBehavior.ExcludeArchived);
        await Task.WhenAll(first.StopAsync(token), second.StopAsync(token));
    }

    [Fact]
    public async Task AStandbyTakesOverWhenTheActiveHostStops()
    {
        using var store = fixture.StartRavenStore();
        using var first = await startHost(store);
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var before = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(before));

        using var standby = await startHost(store);
        await first.StopAsync(token);
        var after = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(after));
        await standby.StopAsync(token);
    }

    private static async Task<Envelope> enqueue(RavenDbMessageStore messages)
    {
        var envelope = ObjectMother.Envelope();
        await messages.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException());
        await messages.DeadLetters.EditAndReplayAsync(envelope.Id, [9, 8, 7], token);
        return envelope;
    }

    private static async Task<IncomingMessage> waitForIncoming(IDocumentStore store, string id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            using var session = store.OpenAsyncSession();
            var incoming = await session.LoadAsync<IncomingMessage>(id, timeout.Token);
            if (incoming != null) return incoming;
            await Task.Delay(50, timeout.Token);
        }
    }

    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task ReplaysEditedBacklogAndChangesMadeDuringDowntime(MessageIdentity identity)
    {
        using var store = fixture.StartRavenStore();
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        var messages = new RavenDbMessageStore(store, options);
        var backlog = await enqueue(messages);
        var later = ObjectMother.Envelope();
        await messages.Inbox.MoveToDeadLetterStorageAsync(later, new Exception());

        using (var first = await startHost(store, identity))
        {
            var incoming = await waitForIncoming(store, messages.IdentityFor(backlog));
            incoming.Status.ShouldBe(EnvelopeStatus.Incoming);
            incoming.OwnerId.ShouldBe(0);
            incoming.Attempts.ShouldBe(0);
            incoming.Read().Data.ShouldBe(new byte[] { 9, 8, 7 });
            (await messages.DeadLetters.DeadLetterEnvelopeByIdAsync(backlog.Id)).ShouldBeNull();
            await first.StopAsync(token);
        }

        await messages.DeadLetters.EditAndReplayAsync(later.Id, [5, 6], token);
        using var second = await startHost(store, identity);
        var replay = await waitForIncoming(store, messages.IdentityFor(later));
        replay.Read().Data.ShouldBe(new byte[] { 5, 6 });
        await second.StopAsync(token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("edited")]
    public async Task ReplayStartsAtAttemptOneWithTheRequestedBody(string? replacement)
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var envelope = new Envelope(new ReplayMessage("original"))
        {
            Attempts = 3,
            Destination = new Uri("stub://inbox"),
            ContentType = EnvelopeConstants.JsonContentType,
            Data = JsonSerializer.SerializeToUtf8Bytes(new ReplayMessage("original"))
        };
        await messages.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException());
        if (replacement == null)
        {
            await messages.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([envelope.Id]), token);
        }
        else
        {
            await messages.DeadLetters.EditAndReplayAsync(envelope.Id,
                JsonSerializer.SerializeToUtf8Bytes(new ReplayMessage(replacement)), token);
        }

        var handled = new TaskCompletionSource<(string Value, int Attempts)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.Zero;
                opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);
                opts.Services.AddSingleton(store);
                opts.Services.AddSingleton(handled);
                opts.UseRavenDbPersistence();
                opts.ListenForMessagesFrom("stub://inbox");
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReplayMessageHandler));
            }).StartAsync(token);

        var result = await handled.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        result.Value.ShouldBe(replacement ?? "original");
        result.Attempts.ShouldBe(1);
        await host.StopAsync(token);
    }

    public enum ConcurrentChange
    {
        Handled,
        Archived,
        Edited,
        FailedSave
    }

    [Theory]
    [InlineData(ConcurrentChange.Handled)]
    [InlineData(ConcurrentChange.Archived)]
    [InlineData(ConcurrentChange.Edited)]
    [InlineData(ConcurrentChange.FailedSave)]
    public async Task RetriesAnUnacknowledgedBatchWithoutApplyingStaleChanges(ConcurrentChange race)
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var envelope = await enqueue(messages);
        var id = messages.IdentityFor(envelope);
        var letterId = $"dlq/{envelope.Id}";
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Change the server state after delivery, just before the worker saves its batch.
        store.OnBeforeStore += (_, args) =>
        {
            if (args.Entity is not IncomingMessage incoming || incoming.Id != id || !attempted.TrySetResult()) return;

            using var competing = store.OpenSession();
            var letter = competing.Load<DeadLetterMessage>(letterId);
            switch (race)
            {
                case ConcurrentChange.Handled:
                    // Another mover already committed and the handler finished before redelivery.
                    competing.Delete(letter);
                    competing.Store(new IncomingMessage { Id = id, EnvelopeId = envelope.Id, Status = EnvelopeStatus.Handled });
                    break;
                case ConcurrentChange.Archived:
                    letter.ArchivedAt = DateTimeOffset.UtcNow;
                    letter.Replayable = false;
                    break;
                case ConcurrentChange.Edited:
                    envelope.Data = [4, 5];
                    letter.Body = EnvelopeSerializer.Serialize(envelope);
                    break;
                case ConcurrentChange.FailedSave:
                    throw new InvalidOperationException("Simulated failure before commit");
            }

            competing.SaveChanges();
        };

        using var host = await startHost(store);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        var next = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(next));
        using var session = store.OpenAsyncSession();
        var result = await session.LoadAsync<IncomingMessage>(id, token);
        if (race == ConcurrentChange.Archived)
        {
            result.ShouldBeNull();
            (await session.LoadAsync<DeadLetterMessage>(letterId, token)).ArchivedAt.ShouldNotBeNull();
        }
        else
        {
            result.ShouldNotBeNull();
            if (race == ConcurrentChange.Handled) result.Status.ShouldBe(EnvelopeStatus.Handled);
            else result.Read().Data.ShouldBe(race == ConcurrentChange.Edited ? new byte[] { 4, 5 } : new byte[] { 9, 8, 7 });
            (await session.LoadAsync<DeadLetterMessage>(letterId, token)).ShouldBeNull();
        }

        await host.StopAsync(token);
    }

    [Fact]
    public async Task ResumesAfterACommitThatCouldNotBeAcknowledged()
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var envelope = await enqueue(messages);
        var id = messages.IdentityFor(envelope);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnAfterSaveChanges += (_, args) =>
        {
            if (args.Entity is IncomingMessage incoming && incoming.Id == id && committed.TrySetResult())
            {
                throw new InvalidOperationException("The move committed before the subscriber returned");
            }
        };

        using var host = await startHost(store);
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        await messages.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        var next = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(next));

        using var session = store.OpenAsyncSession();
        (await session.LoadAsync<IncomingMessage>(id, token)).Status.ShouldBe(EnvelopeStatus.Handled);
        (await messages.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id)).ShouldBeNull();
        await host.StopAsync(token);
    }

    [Fact]
    public async Task RejectsAnIncompatibleArchivePolicy()
    {
        using var store = fixture.StartRavenStore();
        await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable, new PredicateSubscriptionCreationOptions
        {
            Name = Name, ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.IncludeArchived
        }, token: token);

        await Should.ThrowAsync<InvalidOperationException>(() => startHost(store));
        (await replaySubscription(store)).ArchivedDataProcessingBehavior.ShouldBe(ArchivedDataProcessingBehavior.IncludeArchived);
    }

    [Fact]
    public async Task RejectsAnUnrelatedSubscriptionWithoutChangingIt()
    {
        using var store = fixture.StartRavenStore();
        const string query = "from Orders";
        await store.Subscriptions.CreateAsync(new SubscriptionCreationOptions { Name = Name, Query = query }, token: token);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => startHost(store));
        error.Message.ShouldContain(Name);
        (await store.Subscriptions.GetSubscriptionStateAsync(Name, token: token)).Query.ShouldBe(query);
    }

    [Fact]
    public async Task RespectsADisabledSubscription()
    {
        using var store = fixture.StartRavenStore();
        await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable, new PredicateSubscriptionCreationOptions
        {
            Name = Name, Disabled = true, ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived
        }, token: token);

        using var host = await startHost(store);
        (await replaySubscription(store)).Disabled.ShouldBeTrue();
        await host.StopAsync(token);
    }
}

public record ReplayMessage(string Value);

[WolverineIgnore]
public static class ReplayMessageHandler
{
    public static void Handle(ReplayMessage message, Envelope envelope,
        TaskCompletionSource<(string Value, int Attempts)> handled)
    {
        handled.TrySetResult((message.Value, envelope.Attempts));
    }
}
