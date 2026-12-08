using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6258. Event-sourced actors on Marten: an EventSourcedActor's messages run in its own mailbox on the node that owns
// its slot, its handlers return events, the inline snapshot is written with them, and the stream version is the fence
public abstract class marten_event_sourced_actors_6258<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6258");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        AccountActor.Statements.Clear();
        AccountActor.DepositsSeen.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<AccountActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "accounts", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });

                opts.Services.AddResourceSetupOnStartup();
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

    private async Task<AccountActor?> snapshotAsync(Guid id)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        return await session.LoadAsync<AccountActor>(id);
    }

    [Fact]
    public async Task a_run_of_messages_appends_events_through_the_actors_mailbox()
    {
        var id = Guid.NewGuid();
        var session = await sendAsync(new OpenAccount(id));
        session.Sent.SingleEnvelope<OpenAccount>().ActorId.ShouldBe($"actor://account/{id}");

        await _host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async c =>
            {
                for (var i = 1; i <= 5; i++) await c.SendAsync(new Deposit(id, i));
            }));

        // The inline snapshot was written with the events, in order
        var snapshot = await snapshotAsync(id);
        snapshot!.Balance.ShouldBe(15);
        snapshot.Deposits.ShouldBe([1m, 2m, 3m, 4m, 5m]);

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var query = store.QuerySession();
        // The declared statement reminder appends events of its own every second
        (await query.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken))
            .Count(x => x.Data is not StatementSent).ShouldBe(6);

        // Registered like any other actor
        (await theRegistry.FindAsync(new Uri($"actor://account/{id}"), TestContext.Current.CancellationToken))!.Record
            .Status.ShouldBe(ActorStatus.Active);
    }

    [Fact]
    public async Task the_actor_stays_in_memory_and_the_store_fast_forwards_it_after_each_commit()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenAccount(id));

        for (var i = 1; i <= 6; i++)
        {
            await sendAsync(new Deposit(id, i));
        }

        // Every deposit ran against the state every deposit before it left
        var seen = AccountActor.DepositsSeen[id].ToArray();
        seen.Select(x => x.BalanceBefore).ShouldBe([0m, 1m, 3m, 6m, 10m, 15m]);

        // The first deposit loaded the actor from the store. Every one after it was handed the copy its slot keeps in
        // memory, which the store's inline projection fast-forwarded after the commit
        seen.Skip(1).Select(x => x.Instance).Distinct().Count().ShouldBe(1);

        var identity = $"actor://account/{id}";
        var actors = _host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();
    }

    [Fact]
    public async Task an_append_from_outside_the_actor_is_seen_by_its_next_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenAccount(id));
        await sendAsync(new Deposit(id, 1));

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Events.Append(id, new Deposited(100));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await sendAsync(new Deposit(id, 10));

        (await snapshotAsync(id))!.Balance.ShouldBe(111);
    }

    [Fact]
    public async Task a_declared_reminder_fires_and_advances_with_the_events()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenAccount(id));

        var reminder = (await theRegistry.RemindersAsync(new Uri($"actor://account/{id}"), TestContext.Current.CancellationToken))
            .Single();
        reminder.Name.ShouldBe("statement");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (AccountActor.Statements.GetValueOrDefault(id) < 2)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await Task.Delay(300, TestContext.Current.CancellationToken);
        (await snapshotAsync(id))!.StatementCount.ShouldBeGreaterThanOrEqualTo(2);

        var after = (await theRegistry.RemindersAsync(new Uri($"actor://account/{id}"), TestContext.Current.CancellationToken))
            .Single();
        after.NextDue.ShouldBeGreaterThan(reminder.NextDue);
    }

    [Fact]
    public async Task completing_the_actor_removes_its_registry_row_and_reminders()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenAccount(id));
        await sendAsync(new CloseAccount(id));

        (await theRegistry.FindAsync(new Uri($"actor://account/{id}"), TestContext.Current.CancellationToken)).ShouldBeNull();
        (await theRegistry.RemindersAsync(new Uri($"actor://account/{id}"), TestContext.Current.CancellationToken))
            .ShouldBeEmpty();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("account")]
[ActorReminder("statement", typeof(MonthlyStatement), IntervalSeconds = 1)]
public class AccountActor : EventSourcedActor
{
    public static readonly ConcurrentDictionary<Guid, int> Statements = new();

    // GH-6258 / C4: the instance each deposit ran against, and the balance it saw
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<(int Instance, decimal BalanceBefore)>> DepositsSeen =
        new();

    public Guid Id { get; set; }
    public decimal Balance { get; set; }
    public List<decimal> Deposits { get; set; } = new();
    public int StatementCount { get; set; }

    public static AccountOpened Start(OpenAccount command) => new(command.Id);

    public Deposited Handle(Deposit command)
    {
        DepositsSeen.GetOrAdd(Id, _ => new ConcurrentQueue<(int, decimal)>())
            .Enqueue((System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this), Balance));
        return new Deposited(command.Amount);
    }

    public StatementSent Handle(MonthlyStatement statement)
    {
        Statements.AddOrUpdate(Id, 1, (_, n) => n + 1);
        return new StatementSent();
    }

    public AccountClosed Handle(CloseAccount command)
    {
        MarkCompleted();
        return new AccountClosed();
    }

    public void Apply(AccountOpened e) => Id = e.Id;

    public void Apply(Deposited e)
    {
        Balance += e.Amount;
        Deposits.Add(e.Amount);
    }

    public void Apply(StatementSent e) => StatementCount++;

    public void Apply(AccountClosed e)
    {
    }
}

public record OpenAccount(Guid Id);

public record Deposit(Guid Id, decimal Amount);

public record CloseAccount(Guid Id);

public class MonthlyStatement;

public record AccountOpened(Guid Id);

public record Deposited(decimal Amount);

public record StatementSent;

public record AccountClosed;

// The backends this specification runs on
public class marten_event_sourced_actors_6258_on_postgresql : marten_event_sourced_actors_6258<PostgresqlActors>;

public class marten_event_sourced_actors_6258_on_rabbitmq : marten_event_sourced_actors_6258<RabbitMqActors>;
