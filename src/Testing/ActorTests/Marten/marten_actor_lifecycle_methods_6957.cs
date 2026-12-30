using System.Text.Json.Serialization;
using ActorTests.Backends;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Marten;

// GH-6957. An actor's OnActivated and OnPassivating methods, and members that are not saved, for an actor kept as a
// Marten document and for an event-sourced actor: the members are in neither the document nor the snapshot, and
// OnActivated rebuilds them after everything that takes the copy out of memory
public abstract class marten_actor_lifecycle_methods_6957<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6957");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<MartenTillActor>()
                    .IncludeType<LedgerTillActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.Services.AddSingleton<TillFloor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tills", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private TillFloor theFloor => _host.Services.GetRequiredService<TillFloor>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private Task sendAndRetryAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(Uri actor)
    {
        var actors = theRuntime.ActorRuntime()!;
        actors.TryResolve(actor.ToString(), out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, actor.ToString(), tenant);
    }

    private bool isInMemory(Uri actor) =>
        slotOf(actor).TryFind(actor.ToString(), out var activation) && activation.IsLoaded;

    private async Task<(T Stored, string Json)> storedAsync<T>(Guid id) where T : class
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        var stored = await session.LoadAsync<T>(id, TestContext.Current.CancellationToken);
        var json = await session.Json.FindByIdAsync<T>(id, TestContext.Current.CancellationToken);
        return (stored.ShouldNotBeNull(), json.ShouldNotBeNull());
    }

    private async Task passivateAsync(Uri actor)
    {
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        (await registry.PassivateAsync(actor, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => !isInMemory(actor), 30.Seconds());
    }

    private async Task moveTheSlotAsync(Uri actor)
    {
        var slot = slotOf(actor);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, TestContext.Current.CancellationToken);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, TestContext.Current.CancellationToken);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_document_actors_unsaved_members_are_not_stored_and_on_activated_rebuilds_them()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://marten-till/{id}");

        await sendAsync(new OpenMartenTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpMartenTill(id));
        await sendAsync(new RingUpMartenTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, json) = await storedAsync<MartenTillActor>(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(TillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();
        json.ShouldNotContain("label", Case.Insensitive);
        json.ShouldNotContain("drawer", Case.Insensitive);

        await passivateAsync(actor);
        theFloor.PassivationsOf(id).ShouldBe(1);
        await sendAsync(new RingUpMartenTill(id));
        theFloor.ActivationsOf(id).ShouldBe(2);

        await sendAndRetryAsync(new RingUpMartenTillOnAStickyKey(id));
        theFloor.ActivationsOf(id).ShouldBe(3);
        theFloor.PassivationsOf(id).ShouldBe(1);

        await moveTheSlotAsync(actor);
        theFloor.PassivationsOf(id).ShouldBe(2);
        theFloor.ActivationsOf(id).ShouldBe(3);

        await sendAsync(new RingUpMartenTill(id));
        theFloor.ActivationsOf(id).ShouldBe(4);

        (stored, _) = await storedAsync<MartenTillActor>(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(TillActor.Everything);
    }

    [Fact]
    public async Task an_event_sourced_actors_unsaved_members_are_not_in_its_snapshot_and_on_activated_rebuilds_them()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://ledger-till/{id}");

        await sendAsync(new OpenLedgerTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpLedgerTill(id));
        await sendAsync(new RingUpLedgerTill(id));

        // The event store hands the same copy back after each commit, so it is activated once
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, json) = await storedAsync<LedgerTillActor>(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(TillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();
        json.ShouldNotContain("label", Case.Insensitive);
        json.ShouldNotContain("drawer", Case.Insensitive);

        await passivateAsync(actor);
        theFloor.PassivationsOf(id).ShouldBe(1);
        await sendAsync(new RingUpLedgerTill(id));
        theFloor.ActivationsOf(id).ShouldBe(2);

        await sendAndRetryAsync(new RingUpLedgerTillOnAStickyKey(id));
        theFloor.ActivationsOf(id).ShouldBe(3);
        theFloor.PassivationsOf(id).ShouldBe(1);

        // An event-sourced actor is not loaded as its slot starts: its next message loads it
        await moveTheSlotAsync(actor);
        theFloor.PassivationsOf(id).ShouldBe(2);

        await sendAsync(new RingUpLedgerTill(id));
        theFloor.ActivationsOf(id).ShouldBe(4);

        (stored, _) = await storedAsync<LedgerTillActor>(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(TillActor.Everything);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("marten-till")]
public class MartenTillActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public int Rings { get; set; }
    public string Saw { get; set; } = "";

    // Not saved: a private field is never serialized
    private TillDrawer? _drawer;

    // Not saved: Marten's serializer leaves it out
    [JsonIgnore]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static MartenTillActor Start(OpenMartenTill command) => new() { Id = command.Id };

    public void OnActivated(TillFloor floor)
    {
        _drawer = new TillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    public void OnPassivating(TillFloor floor) => floor.Passivating(Id);

    public void Handle(RingUpMartenTill command) => ring();

    [RetryNow(typeof(StickyKeyException), 50)]
    public void Handle(RingUpMartenTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new StickyKeyException();

        ring();
    }

    private void ring()
    {
        Rings++;
        Saw = TillMembers.Describe(_drawer != null, Label != null);
    }
}

public record OpenMartenTill(Guid Id);

public record RingUpMartenTill(Guid Id);

public record RingUpMartenTillOnAStickyKey(Guid Id);

/// <summary>A till whose state is its own event stream</summary>
[WolverineIgnore]
[Actor("ledger-till")]
public class LedgerTillActor : EventSourcedActor
{
    public Guid Id { get; set; }
    public int Rings { get; set; }
    public string Saw { get; set; } = "";

    // Not saved: a private field is never in the snapshot
    private TillDrawer? _drawer;

    // Not saved: the snapshot's serializer leaves it out
    [JsonIgnore]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static LedgerTillOpened Start(OpenLedgerTill command) => new(command.Id);

    public async Task OnActivatedAsync(TillFloor floor, CancellationToken cancellation)
    {
        await Task.Yield();
        _drawer = new TillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    public void OnPassivating(TillFloor floor) => floor.Passivating(Id);

    public LedgerTillRang Handle(RingUpLedgerTill command) => rang();

    [RetryNow(typeof(StickyKeyException), 50)]
    public LedgerTillRang Handle(RingUpLedgerTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new StickyKeyException();

        return rang();
    }

    // What the handler saw goes into the event, and from there into the state
    private LedgerTillRang rang() => new(TillMembers.Describe(_drawer != null, Label != null));

    public void Apply(LedgerTillOpened e) => Id = e.Id;

    public void Apply(LedgerTillRang e)
    {
        Rings++;
        Saw = e.Saw;
    }
}

public record OpenLedgerTill(Guid Id);

public record RingUpLedgerTill(Guid Id);

public record RingUpLedgerTillOnAStickyKey(Guid Id);

public record LedgerTillOpened(Guid Id);

public record LedgerTillRang(string Saw);

// The backends this specification runs on
public class marten_actor_lifecycle_methods_6957_on_postgresql : marten_actor_lifecycle_methods_6957<PostgresqlActors>;
