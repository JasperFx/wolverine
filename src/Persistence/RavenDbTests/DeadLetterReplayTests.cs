using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.DataArchival;
using Raven.Client.Documents.Subscriptions;
using Raven.Client.Exceptions;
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

    private static Task<IHost> startHost(IDocumentStore store, MessageIdentity identity = MessageIdentity.IdOnly,
        bool quickRetries = false)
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
                if (quickRetries)
                {
                    opts.ConfigureRavenDbDeadLetterReplay(x =>
                    {
                        x.RetryDelay = TimeSpan.FromMilliseconds(100);
                        x.MaxRetryDelay = TimeSpan.FromMilliseconds(500);
                    });
                }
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

    // GH-6545. Attempts reset and the scheduled time cleared are checked for every store by
    // MessageStoreCompliance; this is the end to end half: a dead letter left with a future scheduled time is run
    // straight away, rather than rescheduled by the inbox recovery
    [Theory]
    [InlineData(null)]
    [InlineData("edited")]
    public async Task ReplayRunsNowWithTheRequestedBody(string? replacement)
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var envelope = new Envelope(new ReplayMessage("original"))
        {
            Attempts = 3,
            ScheduledTime = DateTimeOffset.UtcNow.AddDays(1),
            Destination = new Uri("local://replays"),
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

        var handled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.Zero;
                opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);
                opts.Services.AddSingleton(store);
                opts.Services.AddSingleton(handled);
                opts.UseRavenDbPersistence();
                // A local queue reschedules a recovered envelope still carrying a future scheduled time
                opts.LocalQueue("replays");
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReplayMessageHandler));
            }).StartAsync(token);

        (await handled.Task.WaitAsync(TimeSpan.FromSeconds(15), token)).ShouldBe(replacement ?? "original");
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

    // GH-6545. A definition mismatch is logged and replay skipped; it no longer fails host startup
    [Fact]
    public async Task AnIncompatibleArchivePolicyDoesNotFailStartup()
    {
        using var store = fixture.StartRavenStore();
        await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable, new PredicateSubscriptionCreationOptions
        {
            Name = Name, ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.IncludeArchived
        }, token: token);

        using var host = await startHost(store);
        (await replaySubscription(store)).ArchivedDataProcessingBehavior.ShouldBe(ArchivedDataProcessingBehavior.IncludeArchived);
        shouldBeDegraded(host, RavenDbDeadLetterReplayState.DefinitionMismatch);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task AnUnrelatedSubscriptionDoesNotFailStartupAndReplayResumesOnceItIsGone()
    {
        using var store = fixture.StartRavenStore();
        const string query = "from Orders";
        await store.Subscriptions.CreateAsync(new SubscriptionCreationOptions { Name = Name, Query = query }, token: token);

        using var host = await startHost(store, quickRetries: true);
        (await store.Subscriptions.GetSubscriptionStateAsync(Name, token: token)).Query.ShouldBe(query);
        var health = shouldBeDegraded(host, RavenDbDeadLetterReplayState.DefinitionMismatch);
        health.LastError!.ShouldContain(Name);

        // Correcting the subscription in RavenDB is enough, no restart
        await store.Subscriptions.DeleteAsync(Name, token: token);
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var envelope = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(envelope));
        (await replaySubscription(store)).SubscriptionName.ShouldBe(Name);
        health.State.ShouldBe(RavenDbDeadLetterReplayState.Running);
        await host.StopAsync(token);
    }

    private static RavenDbDeadLetterReplayHealth shouldBeDegraded(IHost host, RavenDbDeadLetterReplayState state)
    {
        var health = host.Services.GetRequiredService<RavenDbDeadLetterReplayHealth>();
        health.State.ShouldBe(state);
        health.Evaluate().Status.ShouldBe(HealthStatus.Degraded);
        return health;
    }

    // GH-6545. One unreadable body used to fail its whole batch, retried every few seconds forever
    [Fact]
    public async Task SkipsAPoisonBodyAndReplaysTheRestOfTheBatch()
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var poison = await enqueue(messages);
        using (var session = store.OpenAsyncSession())
        {
            var letter = await session.LoadAsync<DeadLetterMessage>($"dlq/{poison.Id}", token);
            letter.Body = [0xFF, 0xFE, 0x01, 0x02, 0x03];
            await session.SaveChangesAsync(token);
        }

        // Both are waiting before the host starts, so they arrive in one batch
        var good = await enqueue(messages);

        using var host = await startHost(store);
        await waitForIncoming(store, messages.IdentityFor(good));

        var left = await waitForDeadLetter(store, poison.Id, x => !x.Replayable);
        left.Body.ShouldBe(new byte[] { 0xFF, 0xFE, 0x01, 0x02, 0x03 });
        host.Services.GetRequiredService<RavenDbDeadLetterReplayHealth>().SkippedDeadLetters.ShouldBe(1);
        await host.StopAsync(token);
    }

    // GH-6545. The insert-only inbox write used to fail the whole batch while the inbox identity still existed
    [Fact]
    public async Task AnExistingInboxIdentityDoesNotStallTheBatch()
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        var taken = await enqueue(messages);
        var id = messages.IdentityFor(taken);
        using (var session = store.OpenAsyncSession())
        {
            // A Handled record kept for idempotency
            await session.StoreAsync(new IncomingMessage { Id = id, EnvelopeId = taken.Id, Status = EnvelopeStatus.Handled }, token);
            await session.SaveChangesAsync(token);
        }

        var free = await enqueue(messages);

        using var host = await startHost(store);
        await waitForIncoming(store, messages.IdentityFor(free));

        var left = await waitForDeadLetter(store, taken.Id, x => !x.Replayable);
        left.ShouldNotBeNull();
        using (var session = store.OpenAsyncSession())
        {
            (await session.LoadAsync<IncomingMessage>(id, token)).Status.ShouldBe(EnvelopeStatus.Handled);
        }

        await host.StopAsync(token);
    }

    // GH-6545. The worker used to stop for good on anything but a failed batch, here the subscription being deleted
    [Fact]
    public async Task KeepsReplayingAfterTheSubscriptionIsDeleted()
    {
        using var store = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(store, new WolverineOptions());
        using var host = await startHost(store, quickRetries: true);
        var before = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(before));

        await store.Subscriptions.DeleteAsync(Name, token: token);

        var after = await enqueue(messages);
        await waitForIncoming(store, messages.IdentityFor(after));
        (await replaySubscription(store)).SubscriptionName.ShouldBe(Name);
        await host.StopAsync(token);
    }

    // GH-6545. RavenDB unreachable for longer than the worker's MaxErroneousPeriod used to stop replay for good
    [Fact]
    public async Task KeepsReplayingAfterATransientFailure()
    {
        using var database = fixture.StartRavenStore();
        var messages = new RavenDbMessageStore(database, new WolverineOptions());
        var outage = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The host's own store onto the same database, since a request hook has to be added before Initialize()
        using var store = new DocumentStore { Urls = database.Urls, Database = database.Database };
        store.OnBeforeRequest += (_, args) =>
        {
            // The subscription worker asks for the server's TCP details before every connection attempt
            if (Volatile.Read(ref outage) == 0 || !args.Url.Contains("/info/remote-task/tcp")) return;
            failed.TrySetResult();
            throw new AllTopologyNodesDownException("Simulated RavenDB outage");
        };
        store.Initialize();

        Interlocked.Exchange(ref outage, 1);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DurabilityAgentEnabled = false;
                opts.Services.AddSingleton<IDocumentStore>(store);
                opts.UseRavenDbPersistence();
                opts.ConfigureRavenDbDeadLetterReplay(x =>
                {
                    x.RetryDelay = TimeSpan.FromMilliseconds(100);
                    x.MaxRetryDelay = TimeSpan.FromMilliseconds(500);

                    // An outage longer than this is handed back to Wolverine, which used to stop replaying for good
                    x.ConfigureWorker = worker =>
                    {
                        worker.TimeToWaitBeforeConnectionRetry = TimeSpan.FromMilliseconds(100);
                        worker.MaxErroneousPeriod = TimeSpan.FromMilliseconds(500);
                    };
                });
            }).StartAsync(token);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        var health = host.Services.GetRequiredService<RavenDbDeadLetterReplayHealth>();
        await waitFor(() => health.State == RavenDbDeadLetterReplayState.Retrying);
        health.Evaluate().Status.ShouldBe(HealthStatus.Degraded);

        Interlocked.Exchange(ref outage, 0);
        var envelope = await enqueue(messages);
        await waitForIncoming(database, messages.IdentityFor(envelope));
        await waitFor(() => health.State == RavenDbDeadLetterReplayState.Running);
        await host.StopAsync(token);
    }

    // GH-6545. Versions before #6511 created an unnamed subscription on every host start
    [Fact]
    public async Task OptInCleanupRemovesLegacyReplaySubscriptionsOnly()
    {
        using var store = fixture.StartRavenStore();
        var legacy = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            legacy.Add(await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable,
                new PredicateSubscriptionCreationOptions { ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived },
                token: token));
        }

        var unrelated = await store.Subscriptions.CreateAsync(new SubscriptionCreationOptions { Query = "from Orders" }, token: token);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DurabilityAgentEnabled = false;
                opts.Services.AddSingleton(store);
                opts.UseRavenDbPersistence();
                opts.ConfigureRavenDbDeadLetterReplay(x => x.RemoveLegacySubscriptionsOnStartup = true);
            }).StartAsync(token);

        var names = (await store.Subscriptions.GetSubscriptionsAsync(0, 100, token: token)).Select(x => x.SubscriptionName).ToArray();
        names.ShouldContain(Name);
        names.ShouldContain(unrelated);
        foreach (var name in legacy) names.ShouldNotContain(name);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task CleanupLeavesALegacySubscriptionWithAConnectedClient()
    {
        using var store = fixture.StartRavenStore();
        var idle = await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable,
            new PredicateSubscriptionCreationOptions { ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived },
            token: token);
        var busy = await store.Subscriptions.CreateAsync<DeadLetterMessage>(x => x.Replayable,
            new PredicateSubscriptionCreationOptions { ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived },
            token: token);

        // An old host still running its worker, connected once it has been handed a batch
        await enqueue(new RavenDbMessageStore(store, new WolverineOptions()));
        await using var worker = store.Subscriptions.GetSubscriptionWorker<DeadLetterMessage>(busy);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = worker.Run(_ => connected.TrySetResult(), stop.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(15), token);

        var removed = await store.RemoveLegacyWolverineReplaySubscriptionsAsync(token);
        removed.ShouldBe([idle]);

        var names = (await store.Subscriptions.GetSubscriptionsAsync(0, 100, token: token)).Select(x => x.SubscriptionName).ToArray();
        names.ShouldContain(busy);
        names.ShouldNotContain(idle);

        await stop.CancelAsync();
        try
        {
            await running;
        }
        catch (Exception)
        {
            // Raven reports the cancelled TCP read in one way or another
        }
    }

    private static async Task<DeadLetterMessage> waitForDeadLetter(IDocumentStore store, Guid id, Func<DeadLetterMessage, bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            using var session = store.OpenAsyncSession();
            var letter = await session.LoadAsync<DeadLetterMessage>($"dlq/{id}", timeout.Token);
            if (letter != null && condition(letter)) return letter;
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task waitFor(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!condition()) await Task.Delay(50, timeout.Token);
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
    public static void Handle(ReplayMessage message, TaskCompletionSource<string> handled)
    {
        handled.TrySetResult(message.Value);
    }
}
