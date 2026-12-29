using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-7060, the Polecat twin of the event-sourced round-trip check: CheckActorRoundTripAsync rebuilds an event-sourced
// actor from its stream's events alone (IEventSourcingFrameProvider.AggregateStreamAsync), never from the inline
// snapshot, and compares it with the copy its slot holds in memory
public class polecat_event_sourced_actor_round_trip_7060 : IAsyncLifetime
{
    private const string Schema = "polecat_es_round_trip_7060";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolecatOdometerActor>();
                PolecatActorHost.Configure(opts, Schema, "odometers", 2);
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

    [Fact]
    public async Task an_actor_whose_whole_state_comes_from_its_events_survives_a_rebuild()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartPolecatOdometer(id));
        await sendAsync(new DrivePolecatOdometer(id, 3));
        await sendAsync(new DrivePolecatOdometer(id, 4));

        var roundTrip = await _host.CheckActorRoundTripAsync<PolecatOdometerActor>(id,
            token: TestContext.Current.CancellationToken);

        roundTrip.Passed.ShouldBeTrue(roundTrip.ToString());
        roundTrip.RebuiltFromStream.ShouldBeTrue();
        roundTrip.ToString().ShouldBe($"Actor actor://polecat-odometer/{id} survives a rebuild from its stream");
    }

    [Fact]
    public async Task a_member_no_event_records_is_reported_as_a_difference()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartPolecatOdometer(id));
        await sendAsync(new DrivePolecatOdometer(id, 3));
        await sendAsync(new LabelPolecatOdometer(id, "groceries"));

        var roundTrip = await _host.CheckActorRoundTripAsync<PolecatOdometerActor>(id,
            token: TestContext.Current.CancellationToken);

        roundTrip.Passed.ShouldBeFalse();
        var difference = roundTrip.Differences.ShouldHaveSingleItem();
        difference.Member.ShouldBe(nameof(PolecatOdometerActor.Label));
        difference.InMemory.ShouldBe("\"groceries\"");
        difference.Reloaded.ShouldBe("null");

        Should.Throw<ActorRoundTripException>(() => roundTrip.AssertPassed()).Message
            .ShouldContain("Label is \"groceries\" in memory and null after the rebuild from its stream");
    }

    // GH-7072. The labelled event has no Apply method. The actor still stays in memory after it, as after any other
    // event, and the next message runs against the right state
    [Fact]
    public async Task the_actor_stays_in_memory_after_an_event_it_has_no_apply_method_for_7072()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartPolecatOdometer(id));
        await sendAsync(new DrivePolecatOdometer(id, 3));
        await sendAsync(new LabelPolecatOdometer(id, "groceries"));

        isInMemory(id).ShouldBeTrue();

        await sendAsync(new DrivePolecatOdometer(id, 4));

        isInMemory(id).ShouldBeTrue();
        var roundTrip = await _host.CheckActorRoundTripAsync<PolecatOdometerActor>(id,
            token: TestContext.Current.CancellationToken);
        roundTrip.Differences.ShouldHaveSingleItem().Member.ShouldBe(nameof(PolecatOdometerActor.Label));
    }

    private bool isInMemory(Guid id)
    {
        var identity = $"actor://polecat-odometer/{id}";
        var actors = _host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation) && activation.IsLoaded;
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-odometer")]
public class PolecatOdometerActor : EventSourcedActor
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    // A mistake on purpose: set by a handler, not by an Apply method, so the rebuilt actor does not have it
    public string? Label { get; set; }

    public static PolecatOdometerStarted Start(StartPolecatOdometer command) => new(command.Id);

    public PolecatOdometerAdded Handle(DrivePolecatOdometer command) => new(command.Amount);

    public PolecatOdometerLabelled Handle(LabelPolecatOdometer command)
    {
        Label = command.Label;
        return new PolecatOdometerLabelled(command.Label);
    }

    public void Apply(PolecatOdometerStarted e) => Id = e.Id;

    public void Apply(PolecatOdometerAdded e) => Total += e.Amount;
}

public record StartPolecatOdometer(Guid Id);

public record DrivePolecatOdometer(Guid Id, int Amount);

public record LabelPolecatOdometer(Guid Id, string Label);

public record PolecatOdometerStarted(Guid Id);

public record PolecatOdometerAdded(int Amount);

public record PolecatOdometerLabelled(string Label);
