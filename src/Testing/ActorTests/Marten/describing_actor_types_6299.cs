using System.Text.Json;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.Marten;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6299. A monitoring tool reads how each actor type is configured from the service capabilities: the saga
// descriptor of an actor type carries an ActorDescriptor, and every other saga's is null
public class describing_actor_types_6299 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "describe_actors_6299";

    private static readonly Guid DeclaredId = Guid.Parse("b5a1f00d-6299-4d8a-9a27-7c0a6f3e6299");

    private IHost _host = null!;
    private ServiceCapabilities _capabilities = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<DescribedCounterActor>()
                    .IncludeType<DescribedPulseActor>()
                    .IncludeType<DescribedImportActor>()
                    .IncludeType<DescribedLedgerActor>()
                    .IncludeType<DescribedOrderSaga>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                #region sample_describing_actor_types
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "actors", 3));
                    actors.MaxConcurrentActorsPerSlot = 20;

                    actors.ForActor<DescribedCounterActor>(x =>
                    {
                        x.IdleTimeout = 5.Minutes();
                        x.KeepCompletedFor = 1.Days();
                    });

                    // Heavy imports run on two slots of their own, one import at a time in each
                    actors.ForActor<DescribedImportActor>(x =>
                    {
                        x.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "imports", 2));
                        x.MaxConcurrentActorsPerSlot = 1;
                    });

                    // A well-known actor, started once
                    actors.Declare(new StartDescribedCounter(DeclaredId));
                });
                #endregion

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();

        _capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private SagaDescriptor sagaFor<T>() =>
        _capabilities.Sagas.Single(x => x.StateType.FullName == typeof(T).FullName);

    private ActorDescriptor actorFor<T>() => sagaFor<T>().Actor.ShouldNotBeNull();

    [Fact]
    public void a_plain_actor_is_described()
    {
        var actor = actorFor<DescribedCounterActor>();

        actor.Alias.ShouldBe("described-counter");
        actor.TenantPlacement.ShouldBeTrue();
        actor.IsEventSourced.ShouldBeFalse();
        actor.IdleTimeout.ShouldBe(5.Minutes());
        actor.KeepCompletedFor.ShouldBe(1.Days());

        actor.Topology.Name.ShouldBe(Backend.SlotTopologyName(Schema, "actors"));
        actor.Topology.SlotCount.ShouldBe(3);
        actor.Topology.HasOwnSlots.ShouldBeFalse();
        actor.Topology.MaxConcurrentActorsPerSlot.ShouldBe(20);
        actor.Topology.SlotEndpoints.Count.ShouldBe(3);
        actor.Topology.SlotEndpoints.ShouldAllBe(x => x.Contains("actors"));

        actor.Reminders.ShouldBeEmpty();
        actor.StepMessages.ShouldBeEmpty();
    }

    [Fact]
    public void the_alias_defaults_to_the_type_name_in_lower_case()
    {
        var actor = actorFor<DescribedPulseActor>();

        actor.Alias.ShouldBe("describedpulseactor");
        actor.TenantPlacement.ShouldBeFalse();
        actor.IdleTimeout.ShouldBeNull();
        actor.Declared.ShouldBeEmpty();
    }

    [Fact]
    public void an_event_sourced_actor_is_described()
    {
        var actor = actorFor<DescribedLedgerActor>();

        actor.Alias.ShouldBe("described-ledger");
        actor.IsEventSourced.ShouldBeTrue();
        sagaFor<DescribedLedgerActor>().IsEventSourced.ShouldBeTrue();
    }

    [Fact]
    public void declared_reminders_are_described()
    {
        var reminders = actorFor<DescribedPulseActor>().Reminders;
        reminders.Select(x => x.Name).ShouldBe(["nightly", "pulse"]);

        var nightly = reminders[0];
        nightly.MessageType.FullName.ShouldBe(typeof(DescribedNightly).FullName);
        nightly.Cron.ShouldBe("0 2 * * *");
        nightly.Interval.ShouldBeNull();

        var pulse = reminders[1];
        pulse.MessageType.FullName.ShouldBe(typeof(DescribedPulse).FullName);
        pulse.Interval.ShouldBe(30.Seconds());
        pulse.Cron.ShouldBeNull();
    }

    [Fact]
    public void messages_whose_handler_takes_an_actor_step_are_described()
    {
        var actor = actorFor<DescribedImportActor>();

        actor.StepMessages.Select(x => x.FullName).ShouldBe([typeof(RunDescribedImport).FullName]);

        // An actor type with slots of its own
        actor.Topology.Name.ShouldBe(Backend.SlotTopologyName(Schema, "imports"));
        actor.Topology.SlotCount.ShouldBe(2);
        actor.Topology.HasOwnSlots.ShouldBeTrue();
        actor.Topology.MaxConcurrentActorsPerSlot.ShouldBe(1);
    }

    [Fact]
    public void a_declared_well_known_actor_is_described()
    {
        var declared = actorFor<DescribedCounterActor>().Declared.ShouldHaveSingleItem();

        declared.MessageType.FullName.ShouldBe(typeof(StartDescribedCounter).FullName);
        declared.Identity.ShouldBe($"actor://described-counter/{DeclaredId}");
    }

    [Fact]
    public void a_saga_that_is_not_an_actor_has_no_actor_description()
    {
        sagaFor<DescribedOrderSaga>().Actor.ShouldBeNull();
    }

    [Fact]
    public void the_actor_descriptions_survive_a_json_round_trip()
    {
        var json = JsonSerializer.Serialize(_capabilities);
        var copy = JsonSerializer.Deserialize<ServiceCapabilities>(json)!;

        var counter = copy.Sagas.Single(x => x.StateType.FullName == typeof(DescribedCounterActor).FullName).Actor!;
        counter.Alias.ShouldBe("described-counter");
        counter.TenantPlacement.ShouldBeTrue();
        counter.IdleTimeout.ShouldBe(5.Minutes());
        counter.KeepCompletedFor.ShouldBe(1.Days());
        counter.Topology.SlotCount.ShouldBe(3);
        counter.Topology.SlotEndpoints.ShouldBe(actorFor<DescribedCounterActor>().Topology.SlotEndpoints);
        counter.Declared.ShouldHaveSingleItem().Identity.ShouldBe($"actor://described-counter/{DeclaredId}");

        var pulse = copy.Sagas.Single(x => x.StateType.FullName == typeof(DescribedPulseActor).FullName).Actor!;
        pulse.Reminders.Select(x => (x.Name, x.MessageType.FullName, x.Interval, x.Cron)).ToArray().ShouldBe(
            new (string, string, TimeSpan?, string?)[]
            {
                ("nightly", typeof(DescribedNightly).FullName!, null, "0 2 * * *"),
                ("pulse", typeof(DescribedPulse).FullName!, 30.Seconds(), null)
            });

        var import = copy.Sagas.Single(x => x.StateType.FullName == typeof(DescribedImportActor).FullName).Actor!;
        import.StepMessages.ShouldHaveSingleItem().FullName.ShouldBe(typeof(RunDescribedImport).FullName);
        import.Topology.HasOwnSlots.ShouldBeTrue();

        copy.Sagas.Single(x => x.StateType.FullName == typeof(DescribedLedgerActor).FullName).Actor!
            .IsEventSourced.ShouldBeTrue();

        copy.Sagas.Single(x => x.StateType.FullName == typeof(DescribedOrderSaga).FullName).Actor.ShouldBeNull();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("described-counter", TenantPlacement = true)]
public class DescribedCounterActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static DescribedCounterActor Start(StartDescribedCounter command) => new() { Id = command.Id };

    public void Handle(IncrementDescribedCounter command) => Count++;
}

[WolverineIgnore]
[ActorReminder("pulse", typeof(DescribedPulse), IntervalSeconds = 30)]
[ActorReminder("nightly", typeof(DescribedNightly), Cron = "0 2 * * *")]
public class DescribedPulseActor : Actor, IRevisioned
{
    public string Id { get; set; } = null!;

    public static DescribedPulseActor Start(StartDescribedPulse command) => new() { Id = command.Id };

    public void Handle(DescribedPulse pulse)
    {
    }

    public void Handle(DescribedNightly nightly)
    {
    }
}

[WolverineIgnore]
[Actor("described-import")]
public class DescribedImportActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public int Rows { get; set; }

    public static DescribedImportActor Start(StartDescribedImport command) => new() { Id = command.Id };

    // Taking an ActorStep makes this a long-running step that reports progress and can be cancelled
    public async Task Handle(RunDescribedImport command, ActorStep step)
    {
        for (var i = 0; i < command.Rows && !step.IsCancellationRequested; i++)
        {
            Rows++;
            step.Report(i + 1, command.Rows);
            await Task.Yield();
        }
    }
}

[WolverineIgnore]
[Actor("described-ledger")]
public class DescribedLedgerActor : EventSourcedActor
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public static DescribedLedgerOpened Start(OpenDescribedLedger command) => new(command.Id);

    public DescribedLedgerCredited Handle(CreditDescribedLedger command) => new(command.Amount);

    public void Apply(DescribedLedgerOpened e) => Id = e.Id;

    public void Apply(DescribedLedgerCredited e) => Balance += e.Amount;
}

// An ordinary saga beside the actors
[WolverineIgnore]
public class DescribedOrderSaga : Saga
{
    public Guid Id { get; set; }

    public static DescribedOrderSaga Start(StartDescribedOrder command) => new() { Id = command.Id };

    public void Handle(ShipDescribedOrder command) => MarkCompleted();
}

public record StartDescribedCounter(Guid Id);

public record IncrementDescribedCounter(Guid Id);

public record StartDescribedPulse(string Id);

public class DescribedPulse
{
    public string? Id { get; set; }
}

public class DescribedNightly
{
    public string? Id { get; set; }
}

public record StartDescribedImport(Guid Id);

public record RunDescribedImport(Guid Id, int Rows);

public record OpenDescribedLedger(Guid Id);

public record CreditDescribedLedger(Guid Id, decimal Amount);

public record DescribedLedgerOpened(Guid Id);

public record DescribedLedgerCredited(decimal Amount);

public record StartDescribedOrder(Guid Id);

public record ShipDescribedOrder(Guid Id);
