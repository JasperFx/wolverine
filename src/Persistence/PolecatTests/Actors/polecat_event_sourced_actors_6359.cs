using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-6359, the Polecat twin of GH-6258. Event-sourced actors on Polecat: an EventSourcedActor's messages run in its own
// mailbox on the node that owns its slot, its handlers return events, the inline snapshot is written with them, and the
// stream version is the fence
public class polecat_event_sourced_actors_6359 : IAsyncLifetime
{
    private const string Schema = "polecat_es_actors_6359";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        PolecatAccountActor.Statements.Clear();
        PolecatAccountActor.DepositsSeen.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolecatAccountActor>();
                PolecatActorHost.Configure(opts, Schema, "accounts", 2,
                    actors => actors.ReminderPollingTime = 100.Milliseconds());
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private async Task<PolecatAccountActor?> snapshotAsync(Guid id)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        return await session.LoadAsync<PolecatAccountActor>(id);
    }

    private ActorSlot slotOf(string identity)
    {
        var actors = _host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant);
    }

    [Fact]
    public async Task a_run_of_messages_appends_events_through_the_actors_mailbox()
    {
        var id = Guid.NewGuid();
        var session = await sendAsync(new OpenPolecatAccount(id));
        session.Sent.SingleEnvelope<OpenPolecatAccount>().ActorId.ShouldBe($"actor://polecat-account/{id}");

        await _host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async c =>
            {
                for (var i = 1; i <= 5; i++) await c.SendAsync(new PolecatDeposit(id, i));
            }));

        // The inline snapshot was written with the events, in order
        var snapshot = await snapshotAsync(id);
        snapshot!.Balance.ShouldBe(15);
        snapshot.Deposits.ShouldBe([1m, 2m, 3m, 4m, 5m]);

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var query = store.QuerySession();
        // The declared statement reminder appends events of its own every second
        (await query.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken))
            .Count(x => x.Data is not PolecatStatementSent).ShouldBe(6);

        // Registered like any other actor
        (await theRegistry.FindAsync(new Uri($"actor://polecat-account/{id}"), TestContext.Current.CancellationToken))!
            .Record.Status.ShouldBe(ActorStatus.Active);
    }

    [Fact]
    public async Task the_actor_stays_in_memory_and_the_store_fast_forwards_it_after_each_commit()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenPolecatAccount(id));

        for (var i = 1; i <= 6; i++)
        {
            await sendAsync(new PolecatDeposit(id, i));
        }

        // Every deposit ran against the state every deposit before it left
        var seen = PolecatAccountActor.DepositsSeen[id].ToArray();
        seen.Select(x => x.BalanceBefore).ShouldBe([0m, 1m, 3m, 6m, 10m, 15m]);

        // The first deposit loaded the actor from the store. Every one after it was handed the copy its slot keeps in
        // memory, which the store's inline projection fast-forwarded after the commit
        seen.Skip(1).Select(x => x.Instance).Distinct().Count().ShouldBe(1);

        var identity = $"actor://polecat-account/{id}";
        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();
    }

    [Fact]
    public async Task an_append_from_outside_the_actor_is_seen_by_its_next_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenPolecatAccount(id));
        await sendAsync(new PolecatDeposit(id, 1));

        // The stream moves past the version the slot's copy reflects
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Events.Append(id, new PolecatDeposited(100));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await sendAsync(new PolecatDeposit(id, 10));

        (await snapshotAsync(id))!.Balance.ShouldBe(111);
    }

    [Fact]
    public async Task the_actor_is_loaded_from_its_stream_after_its_slot_restarts()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://polecat-account/{id}";
        await sendAsync(new OpenPolecatAccount(id));
        await sendAsync(new PolecatDeposit(id, 1));
        await sendAsync(new PolecatDeposit(id, 2));

        var slot = slotOf(identity);
        var runtime = _host.GetRuntime();
        await runtime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await runtime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // An event-sourced actor is loaded by its first message after the slot starts, from its stream
        await sendAsync(new PolecatDeposit(id, 3));

        PolecatAccountActor.DepositsSeen[id].Last().BalanceBefore.ShouldBe(3m);
        (await snapshotAsync(id))!.Balance.ShouldBe(6);
    }

    [Fact]
    public async Task a_declared_reminder_fires_and_advances_with_the_events()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenPolecatAccount(id));

        var reminder = (await theRegistry.RemindersAsync(new Uri($"actor://polecat-account/{id}"),
                TestContext.Current.CancellationToken))
            .Single();
        reminder.Name.ShouldBe("statement");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (PolecatAccountActor.Statements.GetValueOrDefault(id) < 2)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await Task.Delay(300, TestContext.Current.CancellationToken);
        (await snapshotAsync(id))!.StatementCount.ShouldBeGreaterThanOrEqualTo(2);

        var after = (await theRegistry.RemindersAsync(new Uri($"actor://polecat-account/{id}"),
                TestContext.Current.CancellationToken))
            .Single();
        after.NextDue.ShouldBeGreaterThan(reminder.NextDue);
    }

    [Fact]
    public async Task completing_the_actor_removes_its_registry_row_and_reminders()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenPolecatAccount(id));
        await sendAsync(new ClosePolecatAccount(id));

        (await theRegistry.FindAsync(new Uri($"actor://polecat-account/{id}"), TestContext.Current.CancellationToken))
            .ShouldBeNull();
        (await theRegistry.RemindersAsync(new Uri($"actor://polecat-account/{id}"), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task the_actor_type_is_described_as_event_sourced()
    {
        var capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
        var actor = capabilities.Sagas.Single(x => x.StateType.FullName == typeof(PolecatAccountActor).FullName)
            .Actor.ShouldNotBeNull();

        actor.Alias.ShouldBe("polecat-account");
        actor.IsEventSourced.ShouldBeTrue();
        actor.Topology.SlotCount.ShouldBe(2);
        actor.Reminders.Single().Name.ShouldBe("statement");
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-account")]
[ActorReminder("statement", typeof(PolecatMonthlyStatement), IntervalSeconds = 1)]
public class PolecatAccountActor : EventSourcedActor
{
    public static readonly ConcurrentDictionary<Guid, int> Statements = new();

    // The instance each deposit ran against, and the balance it saw
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<(int Instance, decimal BalanceBefore)>> DepositsSeen =
        new();

    public Guid Id { get; set; }
    public decimal Balance { get; set; }
    public List<decimal> Deposits { get; set; } = new();
    public int StatementCount { get; set; }

    public static PolecatAccountOpened Start(OpenPolecatAccount command) => new(command.Id);

    public PolecatDeposited Handle(PolecatDeposit command)
    {
        DepositsSeen.GetOrAdd(Id, _ => new ConcurrentQueue<(int, decimal)>())
            .Enqueue((RuntimeHelpers.GetHashCode(this), Balance));
        return new PolecatDeposited(command.Amount);
    }

    public PolecatStatementSent Handle(PolecatMonthlyStatement statement)
    {
        Statements.AddOrUpdate(Id, 1, (_, n) => n + 1);
        return new PolecatStatementSent();
    }

    public PolecatAccountClosed Handle(ClosePolecatAccount command)
    {
        MarkCompleted();
        return new PolecatAccountClosed();
    }

    public void Apply(PolecatAccountOpened e) => Id = e.Id;

    public void Apply(PolecatDeposited e)
    {
        Balance += e.Amount;
        Deposits.Add(e.Amount);
    }

    public void Apply(PolecatStatementSent e) => StatementCount++;

    public void Apply(PolecatAccountClosed e)
    {
    }
}

public record OpenPolecatAccount(Guid Id);

public record PolecatDeposit(Guid Id, decimal Amount);

public record ClosePolecatAccount(Guid Id);

public class PolecatMonthlyStatement;

public record PolecatAccountOpened(Guid Id);

public record PolecatDeposited(decimal Amount);

public record PolecatStatementSent;

public record PolecatAccountClosed;
