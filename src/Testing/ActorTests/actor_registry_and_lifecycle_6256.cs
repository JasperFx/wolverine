using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6256. The wolverine_actors registry, loading actors when a slot starts, passivation, declared actors and
// IActorRegistry
public abstract class actor_registry_and_lifecycle_6256<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6256");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();
        LifecycleActor.Reset();

        _host = await buildHostAsync();
        await _host.ResetResourceState();
    }

    private static Task<IHost> buildHostAsync(string? schema = null, bool declare = false)
    {
        schema ??= Schema;

        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<CounterActor>()
                    .IncludeType<LifecycleActor>();

                Backend.PersistMessages(opts, schema);
                opts.AddSagaType<CounterActor>();
                opts.AddSagaType<LifecycleActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, schema, "lifecycle", 2));
                    actors.PassivationPollingTime = 250.Milliseconds();
                    actors.ForActor<LifecycleActor>(x => x.IdleTimeout = 1.Seconds());
                    if (declare) actors.Declare(new StartLifecycle("well-known"));
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        CounterActor.Release();
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(string identity)
    {
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
    }

    private async Task restartSlotAsync(string identity)
    {
        var slot = slotOf(identity);
        // What the slot's exclusive listener agent does when the slot moves away and back: stop and drain its listener,
        // then start it again
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_registry_row_appears_after_the_first_commit()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));

        var snapshot = await theRegistry.FindAsync(new Uri($"actor://counter/{id}"), TestContext.Current.CancellationToken);
        snapshot.ShouldNotBeNull();
        snapshot.Record.Alias.ShouldBe("counter");
        snapshot.Record.Id.ShouldBe(id.ToString());
        snapshot.Record.Status.ShouldBe(ActorStatus.Active);
        snapshot.Record.PlacementHash.ShouldBe(ActorIdentity.PlacementHash($"actor://counter/{id}"));
        snapshot.LoadedOnThisNode.ShouldBeTrue();

        // GH-6337. Only a Balanced host knows which node owns a slot
        snapshot.OwningNodeNumber.ShouldBeNull();
    }

    [Fact]
    public async Task a_slot_loads_its_registered_actors_when_it_starts()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://counter/{id}";
        await sendAsync(new StartCounter(id));
        await sendAsync(new Increment(id, 1));

        await restartSlotAsync(identity);

        // Loaded before any message reached it
        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();

        // And the loaded copy carries the stored version, so the next message saves without a conflict
        var before = CounterActor.InstancesHandling[id].Count;
        await sendAsync(new Increment(id, 2));
        CounterActor.Counts[id].ShouldBe(2);
        CounterActor.InstancesHandling[id].Count.ShouldBe(before + 1);
    }

    [Fact]
    public async Task an_actor_missing_from_the_registry_loads_with_its_next_message_and_is_registered_again()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://counter/{id}";
        await sendAsync(new StartCounter(id));

        await Backend.ExecuteAsync($"delete from {Schema}.wolverine_actors where uri = @uri", ("uri", identity));

        await restartSlotAsync(identity);
        slotOf(identity).TryFind(identity, out _).ShouldBeFalse();

        await sendAsync(new Increment(id, 1));

        CounterActor.Counts[id].ShouldBe(1);
        (await theRegistry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task an_idle_actor_is_passivated_and_loaded_again_by_its_next_message()
    {
        var name = "idle-" + Guid.NewGuid().ToString("N");
        var identity = $"actor://lifecycle/{name}";
        await sendAsync(new StartLifecycle(name));
        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();

        await Poll.UntilAsync(() => !slotOf(identity).TryFind(identity, out _));

        await Poll.UntilAsync(async () =>
            (await theRegistry.FindAsync(new Uri(identity)))?.Record.Status == ActorStatus.Passivated);

        await sendAsync(new PingLifecycle(name));
        LifecycleActor.Pings[name].ShouldBe(1);
        (await theRegistry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken))!.Record.Status
            .ShouldBe(ActorStatus.Active);
    }

    [Fact]
    public async Task a_declared_actor_is_started_once_and_keeps_a_completed_row()
    {
        var schema = Backend.SchemaFor("actors_6256_declared");
        var identity = new Uri("actor://lifecycle/well-known");

        await Backend.DropSchemasAsync(schema, $"{schema}_queues");

        // The first node declares it at startup and starts it
        using (var first = await buildHostAsync(schema, declare: true))
        {
            await Poll.UntilAsync(() => LifecycleActor.Starts.ContainsKey("well-known"));

            // A second node starting at the same time declares it too, and starts nothing
            var runtime = first.GetRuntime();
            await runtime.ActorRuntime()!.DeclareWellKnownActorsAsync(TestContext.Current.CancellationToken);
            (await SpecAssert.ContinuallyAsync("LifecycleActor.Starts[\"well-known\"]", () => LifecycleActor.Starts["well-known"], 1, 500.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("LifecycleActor.Starts[\"well-known\"] stays 1 for 500.Milliseconds()");

            var registry = first.Services.GetRequiredService<IActorRegistry>();
            (await registry.FindAsync(identity, TestContext.Current.CancellationToken))!.Record.Declared.ShouldBeTrue();

            await first.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
                .SendMessageAndWaitAsync(new FinishLifecycle("well-known"));

            (await registry.FindAsync(identity, TestContext.Current.CancellationToken))!.Record.Status
                .ShouldBe(ActorStatus.Completed);

            await first.StopAsync(TestContext.Current.CancellationToken);
        }

        // The next startup finds the Completed row and does not run it again
        using (var second = await buildHostAsync(schema, declare: true))
        {
            (await SpecAssert.ContinuallyAsync("LifecycleActor.Starts[\"well-known\"]", () => LifecycleActor.Starts["well-known"], 1, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("LifecycleActor.Starts[\"well-known\"] stays 1 for 1.Seconds()");
            await second.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task stop_runs_after_the_messages_already_in_the_mailbox()
    {
        var id = Guid.NewGuid();
        var identity = new Uri($"actor://counter/{id}");
        await sendAsync(new StartCounter(id));

        CounterActor.Hold();
        await _host.MessageBus().SendAsync(new SlowIncrement(id));
        await CounterActor.Holding.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        await _host.MessageBus().SendAsync(new Increment(id, 1));
        await _host.MessageBus().SendAsync(new Increment(id, 2));

        var result = await theRegistry.StopAsync(identity, TestContext.Current.CancellationToken);
        result.Outcome.ShouldBe(ActorControlOutcome.Accepted);

        CounterActor.Release();
        await Poll.UntilAsync(async () => await theRegistry.FindAsync(identity) == null);

        // Everything sent before the stop ran first
        CounterActor.Counts[id].ShouldBe(3);
        (await counterRowExistsAsync(id)).ShouldBeFalse();

        (await theRegistry.StopAsync(identity, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.NotFound);
    }

    // GH-6336. A tenant's actor is stopped from outside like any other: completed where its tenant's sagas are kept
    // (here the main database, since the message store is not multi-tenanted) and gone from the registry
    [Fact]
    public async Task stopping_a_tenants_actor_completes_it_and_drops_it_from_the_registry()
    {
        var id = Guid.NewGuid();
        var identity = new Uri($"actor://counter/stoppable/{id}");
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(new StartCounter(id), new DeliveryOptions { TenantId = "stoppable" }).AsTask());

        (await theRegistry.FindAsync(identity, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (await counterRowExistsAsync(id)).ShouldBeTrue();

        var result = await theRegistry.StopAsync(identity, TestContext.Current.CancellationToken);
        result.Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(async () => await theRegistry.FindAsync(identity) == null);
        await Poll.UntilAsync(async () => !await counterRowExistsAsync(id));
    }

    [Fact]
    public async Task controls_refuse_what_is_not_an_actor()
    {
        (await theRegistry.StopAsync(new Uri("actor://nothing/1"), TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.UnknownActorType);
        (await theRegistry.PassivateAsync(new Uri($"actor://counter/{Guid.NewGuid()}"), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ActorControlOutcome.NotFound);
    }

    [Fact]
    public async Task start_async_returns_the_identity_and_query_pages_by_alias_and_status()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            var started = await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
                .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
                {
                    var uri = await theRegistry.StartAsync(new StartCounter(id));
                    uri.ShouldBe(new Uri($"actor://counter/{id}"));
                }));
        }

        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = "counter", Status = ActorStatus.Active, PageSize = 2 },
            TestContext.Current.CancellationToken);

        page.TotalCount.ShouldBe(3);
        page.Actors.Count.ShouldBe(2);

        var second = await theRegistry.QueryAsync(
            new ActorQuery { Alias = "counter", Status = ActorStatus.Active, PageSize = 2, PageNumber = 2 },
            TestContext.Current.CancellationToken);
        second.Actors.Count.ShouldBe(1);
    }

    [Fact]
    public async Task purging_a_tenant_removes_its_rows_and_its_copies()
    {
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(new StartCounter(mine), new DeliveryOptions { TenantId = "purged" }).AsTask());
        await sendAsync(new StartCounter(other));

        var tenantIdentity = $"actor://counter/purged/{mine}";
        (await theRegistry.FindAsync(new Uri(tenantIdentity), TestContext.Current.CancellationToken)).ShouldNotBeNull();

        (await theRegistry.PurgeTenantAsync("purged", TestContext.Current.CancellationToken)).ShouldBe(1);

        (await theRegistry.FindAsync(new Uri(tenantIdentity), TestContext.Current.CancellationToken)).ShouldBeNull();
        slotOf(tenantIdentity).TryFind(tenantIdentity, out _).ShouldBeFalse();
        (await theRegistry.FindAsync(new Uri($"actor://counter/{other}"), TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
    }

    private static async Task<bool> counterRowExistsAsync(Guid id)
    {
        var count = await Backend.ScalarAsync($"select count(*) from {Schema}.counteractor_saga where id = @id", ("id", id));
        return Convert.ToInt64(count) > 0;
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("lifecycle")]
public class LifecycleActor : Actor
{
    public static readonly ConcurrentDictionary<string, int> Starts = new();
    public static readonly ConcurrentDictionary<string, int> Pings = new();

    public static void Reset()
    {
        Starts.Clear();
        Pings.Clear();
    }

    public string Id { get; set; } = null!;

    public static LifecycleActor Start(StartLifecycle command)
    {
        Starts.AddOrUpdate(command.Id, 1, (_, n) => n + 1);
        return new LifecycleActor { Id = command.Id };
    }

    public void Handle(PingLifecycle command)
    {
        Pings.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }

    public void Handle(FinishLifecycle command)
    {
        MarkCompleted();
    }
}

public record StartLifecycle(string Id);

public record PingLifecycle(string Id);

public record FinishLifecycle(string Id);

// The backends this specification runs on
public class actor_registry_and_lifecycle_6256_on_postgresql : actor_registry_and_lifecycle_6256<PostgresqlActors>;

public class actor_registry_and_lifecycle_6256_on_sqlserver : actor_registry_and_lifecycle_6256<SqlServerActors>;

public class actor_registry_and_lifecycle_6256_on_rabbitmq : actor_registry_and_lifecycle_6256<RabbitMqActors>;
