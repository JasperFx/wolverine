using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.RavenDb.Internals.Durability;
using Wolverine.Runtime;

namespace RavenDbTests;

[Collection("raven")]
public class inbox_stale_recovery(DatabaseFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Envelope owned(int owner = 42) => new()
    {
        OwnerId = owner, Status = EnvelopeStatus.Incoming, Destination = new Uri("local://probe/"),
        MessageType = "probe", Data = [1, 2, 3], Attempts = 3
    };

    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task release_and_claim_recheck_live_state_across_pages(MessageIdentity identity)
    {
        using var store = fixture.StartRavenStore();
        var clock = new InboxProbe();
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        options.Durability.Clock = clock;
        options.Durability.RecoveryBatchSize = 35;
        var inbox = new RavenDbMessageStore(store, options);
        var page = Enumerable.Range(0, 76).Select(_ => owned()).ToArray();
        if (identity == MessageIdentity.IdAndDestination)
        {
            page[1].Id = page[0].Id;
            page[1].Destination = new Uri("local://other/");
        }
        await inbox.StoreIncomingAsync(page);
        var ids = page.Select(inbox.IdentityFor).ToArray();
        using (var session = store.OpenAsyncSession())
        {
            session.Advanced.Defer(new Raven.Client.Documents.Commands.Batches.PatchCommandData(ids[2], null,
                new Raven.Client.Documents.Operations.PatchRequest { Script = "delete this.LastOwnershipAt;" }));
            await session.SaveChangesAsync(Token);
        }

        clock.Now = clock.Now.AddHours(1);
        await inbox.RestartStaleClockAsync(42, [page[1], page[1]]);
        await inbox.RestartStaleClockAsync(43, [page[0]]);
        await inbox.MarkIncomingEnvelopeAsHandledAsync(page[3]);
        page[4].ScheduledTime = clock.Now.AddDays(1);
        await inbox.ScheduleExecutionAsync(page[4]);
        // Wait for this exact auto index before the agent's non-blocking query.
        await InboxProbe.WaitForStaleIndex(store, clock.Now.AddHours(-1));
        await inbox.ReleaseStaleIncomingAsync(Token);
        using (var session = store.OpenAsyncSession())
        {
            var rows = await session.LoadAsync<IncomingMessage>(ids, Token);
            rows[ids[0]].OwnerId.ShouldBe(0);
            rows[ids[1]].LastOwnershipAt.ShouldBe(clock.Now);
            rows[ids[2]].OwnerId.ShouldBe(42);
            rows[ids[2]].LastOwnershipAt.ShouldBeNull();
            rows[ids[3]].Status.ShouldBe(EnvelopeStatus.Handled);
            rows[ids[4]].Status.ShouldBe(EnvelopeStatus.Scheduled);
            rows[ids[4]].LastOwnershipAt.ShouldBeNull();
            rows.Values.Count(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId == 0).ShouldBe(72);
        }

        await inbox.RestartStaleClockAsync(42, [page[2]]);
        var other = new RavenDbMessageStore(store, options);
        var claims = await Task.WhenAll(inbox.TryClaimIncomingAsync(5, page), other.TryClaimIncomingAsync(6, page));
        var claimed = claims.SelectMany(x => x).ToList();
        claimed.Count.ShouldBe(72);
        claimed.ShouldAllBe(x => x.Attempts == 3 && x.Store != null);
        using var check = store.OpenAsyncSession();
        (await check.LoadAsync<IncomingMessage>(ids[2], Token)).LastOwnershipAt.ShouldBe(clock.Now);
        (await check.LoadAsync<IncomingMessage>(ids[0], Token)).LastOwnershipAt.ShouldBe(clock.Now);
    }

    [Fact]
    public async Task pass_counts_and_loads_only_eligible_ids()
    {
        using var store = fixture.StartRavenStore();
        var options = new WolverineOptions();
        options.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
        options.Durability.InboxStaleTime = null;
        options.Durability.InboxStaleTime.ShouldBe(TimeSpan.FromMinutes(5));
        var clock = new InboxProbe();
        options.Durability.Clock = clock;
        var inbox = new RavenDbMessageStore(store, options);
        var old = owned();
        var free = owned(0);
        await inbox.StoreIncomingAsync([old, free]);
        var cutoff = clock.Now;
        clock.Now = clock.Now.AddSeconds(1);
        var fresh = owned();
        await inbox.StoreIncomingAsync(fresh);
        await inbox.RestartStaleClockAsync(42, [old]);
        (await inbox.CountRecoverableIncomingAsync(cutoff, [], Token)).ShouldBe(1);
        cutoff = clock.Now;
        (await inbox.CountRecoverableIncomingAsync(null, [], Token)).ShouldBe(1);
        (await inbox.CountRecoverableIncomingAsync(cutoff, [fresh.Id, Guid.NewGuid()], Token)).ShouldBe(2);
        (await inbox.LoadRecoverableIncomingAsync(cutoff, [fresh.Id], 1, Token)).Count.ShouldBe(1);
        (await inbox.LoadRecoverableIncomingAsync(cutoff, [free.Id, fresh.Id], 10, Token)).Single().Id.ShouldBe(old.Id);
    }

    [Fact]
    public async Task heartbeat_and_completion_between_load_and_release_win()
    {
        using var database = fixture.StartRavenStore();
        using var store = new DocumentStore { Urls = database.Urls, Database = database.Database };
        var options = new WolverineOptions();
        var clock = new InboxProbe();
        options.Durability.Clock = clock;
        var writer = new RavenDbMessageStore(database, options);
        var page = new[] { owned(), owned(), owned() };
        await writer.StoreIncomingAsync(page);
        await InboxProbe.WaitForStaleIndex(database, clock.Now);
        clock.Now = clock.Now.AddHours(2);
        var raced = false;
        store.OnBeforeRequest += (_, args) =>
        {
            if (raced || !args.Url.Contains("bulk_docs")) return;
            raced = true;
            writer.RestartStaleClockAsync(42, [page[0]]).GetAwaiter().GetResult();
            writer.MarkIncomingEnvelopeAsHandledAsync(page[1]).GetAwaiter().GetResult();
        };
        store.Initialize();
        await new RavenDbMessageStore(store, options).ReleaseStaleIncomingAsync(Token);
        raced.ShouldBeTrue();
        using var session = database.OpenAsyncSession();
        var ids = page.Select(writer.IdentityFor).ToArray();
        var current = await session.LoadAsync<IncomingMessage>(ids, Token);
        current[ids[0]].OwnerId.ShouldBe(42);
        current[ids[1]].Status.ShouldBe(EnvelopeStatus.Handled);
        current[ids[2]].OwnerId.ShouldBe(0);
    }

    [Fact]
    public async Task receiver_refreshes_running_and_waiting_children()
    {
        using var store = fixture.StartRavenStore();
        var probe = new InboxProbe { Block = true };
        using var host = await probe.Start(store, opts => opts.Durability.InboxStaleTime = TimeSpan.FromSeconds(3));
        try
        {
            await host.MessageBus().SendAsync(new LocalChild());
            await host.MessageBus().SendAsync(new LocalChild());
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            for (var i = 0; i < 3; i++)
            {
                probe.Now = probe.Now.AddSeconds(2);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    using var read = store.OpenAsyncSession();
                    var rows = await read.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
                        .Where(x => x.Status == EnvelopeStatus.Incoming).ToListAsync(Token);
                    if (rows.Count == 2 && rows.All(x => x.LastOwnershipAt == probe.Now)) break;
                    await Task.Delay(50, timeout.Token);
                }

                await probe.Poll(store);
                probe.Runs.Count.ShouldBe(1);
            }
            probe.Release.TrySetResult();
            await probe.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            probe.Runs.Distinct().Count().ShouldBe(2);
        }
        finally
        {
            probe.Release.TrySetResult();
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task disabled_sweep_and_heartbeat_make_no_requests()
    {
        using var database = fixture.StartRavenStore();
        using var store = new DocumentStore { Urls = database.Urls, Database = database.Database };
        var requests = 0;
        store.OnBeforeRequest += (_, _) => Interlocked.Increment(ref requests);
        store.Initialize();
        var options = new WolverineOptions();
        options.RestoreV6Defaults();
        var inbox = new RavenDbMessageStore(store, options);
        await inbox.ReleaseStaleIncomingAsync(Token);
        options.Durability.InboxStaleTime = null;
        await inbox.RestartStaleClockAsync(42, [owned()]);
        await inbox.ReleaseStaleIncomingAsync(Token);
        requests.ShouldBe(0);
        options.Durability.InboxStaleTime = TimeSpan.FromHours(1);
        await Should.ThrowAsync<OperationCanceledException>(() =>
            inbox.ReleaseStaleIncomingAsync(new CancellationToken(true)));
    }

    [Fact]
    public async Task staging_time_is_not_charged_to_the_receiver_or_restarted_by_another_save()
    {
        using var store = fixture.StartRavenStore();
        var probe = new InboxProbe();
        using var host = await probe.Start(store);
        try
        {
            using var session = store.OpenAsyncSession();
            var outbox = new RavenDbOutbox(probe.Runtime, session);
            var first = owned();
            var inbox = (RavenDbMessageStore)probe.Runtime.Storage;
            await outbox.Transaction!.PersistIncomingAsync(first);
            probe.Now = probe.Now.AddHours(2);
            var committed = probe.Now;
            await outbox.SaveChangesAsync(Token);
            // Force OnBeforeStore to run again for the same document in the reused session.
            var tracked = await session.LoadAsync<IncomingMessage>(inbox.IdentityFor(first), Token);
            tracked.Attempts++;
            var second = owned();
            await outbox.Transaction!.PersistIncomingAsync(second);
            probe.Now = probe.Now.AddHours(1);
            await outbox.SaveChangesAsync(Token);
            using var read = store.OpenAsyncSession();
            var row = await read.LoadAsync<IncomingMessage>(inbox.IdentityFor(first), Token);
            row.Attempts.ShouldBe(first.Attempts + 1);
            row.LastOwnershipAt.ShouldBe(committed);
            (await read.LoadAsync<IncomingMessage>(inbox.IdentityFor(second), Token)).LastOwnershipAt.ShouldBe(probe.Now);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task two_live_nodes_recover_one_copy()
    {
        using var store = fixture.StartRavenStore();
        var first = new InboxProbe();
        var second = new InboxProbe();
        using var a = await first.Start(store);
        using var b = await second.Start(store);
        try
        {
            var inbox = (RavenDbMessageStore)first.Runtime.Storage;
            var envelope = new Envelope(new LocalChild())
            {
                Status = EnvelopeStatus.Incoming, OwnerId = first.Runtime.DurabilitySettings.AssignedNodeNumber,
                Destination = new Uri("local://child/"),
                ContentType = "application/json", Data = "{}"u8.ToArray()
            };
            await inbox.StoreIncomingAsync(envelope);
            first.Now = second.Now = first.Now.AddHours(2);
            for (var i = 0; i < 3; i++)
                await Task.WhenAll(first.Poll(store), second.Poll(store));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!await inbox.IsHandledAsync(envelope, Token)) await Task.Delay(20, timeout.Token);
            first.Runs.Concat(second.Runs).ShouldBe(new[] { envelope.Id });
        }
        finally
        {
            await b.StopAsync(CancellationToken.None);
            await a.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task forgotten_child_runs_on_the_live_host(bool scheduled)
    {
        using var store = fixture.StartRavenStore();
        var probe = new InboxProbe();
        using var host = await probe.Start(store);
        try
        {
            var command = new ProduceLocal(Guid.NewGuid().ToString(), scheduled);
            var failure = await Should.ThrowAsync<IOException>(() => host.MessageBus().InvokeAsync(command));
            failure.Message.ShouldBe("lost save response");
            using (var read = store.OpenAsyncSession())
            {
                (await read.LoadAsync<ProducerEffect>(command.Id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
                var child = await read.LoadAsync<IncomingMessage>(probe.Key, TestContext.Current.CancellationToken);
                child.Status.ShouldBe(scheduled ? EnvelopeStatus.Scheduled : EnvelopeStatus.Incoming);
                child.OwnerId.ShouldBe(scheduled ? 0 : probe.Runtime.DurabilitySettings.AssignedNodeNumber);
                child.EnvelopeId.ShouldBe(probe.ChildId);
                child.ReceivedAt.ShouldBe(probe.Destination);
            }

            await probe.Poll(store);
            await probe.Poll(store);
            probe.Runs.ShouldBeEmpty();
            probe.Now = probe.Now.AddHours(1);
            await probe.Poll(store, scheduled);
            await probe.Poll(store);
            await probe.AssertDelivered(store);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}

public record ProduceLocal(string Id, bool Scheduled);
public record ProducerEffect(string Id);
public record LocalChild;

public class InboxProbe : TimeProvider
{
    public bool Block;
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _ticks = DateTimeOffset.UtcNow.Ticks;
    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }
    public override DateTimeOffset GetUtcNow() => Now;
    public readonly ConcurrentQueue<Guid> Runs = new();
    public string Key = null!;
    public Guid ChildId;
    public Uri? Destination;
    public IWolverineRuntime Runtime = null!;
    private RavenDbDurabilityAgent _agent = null!;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async Task<IHost> Start(IDocumentStore store, Action<WolverineOptions>? configure = null)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton(store);
            opts.Services.AddSingleton(this);
            opts.UseRavenDbPersistence();
            opts.Policies.AutoApplyTransactions();
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromDays(1);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(InboxProbeHandler));
            opts.PublishMessage<LocalChild>().ToLocalQueue("child");
            opts.LocalQueue("child").UseDurableInbox().Sequential();
            configure?.Invoke(opts);
        }).StartAsync(Token);
        Runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        Runtime.DurabilitySettings.Clock = this;
        _agent = (RavenDbDurabilityAgent)((RavenDbMessageStore)Runtime.Storage).BuildAgent(Runtime);
        return host;
    }

    public async Task Poll(IDocumentStore store, bool scheduled = false)
    {
        using var session = store.OpenAsyncSession();
        if (scheduled)
        {
            await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
                .Where(x => x.Status == EnvelopeStatus.Scheduled && x.ExecutionTime <= Now)
                .OrderBy(x => x.ExecutionTime).ToListAsync(Token);
        }
        await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.OwnerId == 0 && x.Status == EnvelopeStatus.Incoming)
            .Select(x => new { x.ReceivedAt }).Distinct().ToListAsync(Token);
        if (Runtime.DurabilitySettings.InboxStaleTime is { } threshold)
            await WaitForStaleIndex(store, Now - threshold);
        var method = typeof(RavenDbDurabilityAgent).GetMethod(scheduled ? "runScheduledJobs" : "tryRecoverIncomingMessages",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)method.Invoke(_agent, null)!).WaitAsync(TimeSpan.FromSeconds(15), Token);
        await _agent.WaitForRecoveryLanesAsync().WaitAsync(TimeSpan.FromSeconds(15), Token);
    }

    public static async Task WaitForStaleIndex(IDocumentStore store, DateTimeOffset cutoff)
    {
        using var session = store.OpenAsyncSession();
        await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != 0 &&
                        x.LastOwnershipAt != null && x.LastOwnershipAt <= cutoff)
            .OrderBy(x => x.LastOwnershipAt).ThenBy(x => x.Id).ToListAsync(Token);
    }

    public async Task AssertDelivered(IDocumentStore store)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var read = store.OpenAsyncSession();
            var doc = await read.LoadAsync<IncomingMessage>(Key, Token);
            if (doc.Status == EnvelopeStatus.Handled || timeout.IsCancellationRequested)
            {
                doc.Status.ShouldBe(EnvelopeStatus.Handled);
                Runs.ShouldBe(new[] { ChildId });
                return;
            }
            await Task.Delay(20, Token);
        }
    }
}

[WolverineIgnore]
public static class InboxProbeHandler
{
    public static async Task Handle(ProduceLocal command, IAsyncDocumentSession session, IMessageContext context,
        InboxProbe probe)
    {
        await session.StoreAsync(new ProducerEffect(command.Id));
        session.Advanced.OnBeforeStore += (_, args) =>
        {
            if (args.Entity is not IncomingMessage child) return;
            probe.Key = child.Id;
            probe.ChildId = child.EnvelopeId;
            probe.Destination = child.ReceivedAt;
        };
        session.Advanced.OnAfterSaveChanges += (_, args) =>
        {
            if (args.Entity is ProducerEffect) throw new IOException("lost save response");
        };
        await context.SendAsync(new LocalChild(), new DeliveryOptions
        {
            ScheduleDelay = command.Scheduled ? TimeSpan.FromMinutes(10) : null
        });
    }

    public static async Task Handle(LocalChild child, Envelope envelope, InboxProbe probe)
    {
        probe.Runs.Enqueue(envelope.Id);
        probe.Started.TrySetResult();
        if (probe.Block) await probe.Release.Task;
        if (probe.Runs.Count == 2) probe.Finished.TrySetResult();
    }
}
