using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace FisherTests.Actors;

// GH-7093, the Fisher twin of GH-6957's Marten tests. An actor's OnActivated and OnPassivating methods, and members that
// are not saved, for an actor kept as a Fisher document and for an event-sourced actor: the members are in neither the
// document nor the snapshot, and OnActivated rebuilds them after everything that takes the copy out of memory
public class fisher_actor_lifecycle_methods_7093 : IAsyncLifetime
{
    private IHost _host = null!;
    private FisherTestDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FisherTillActor>()
                    .IncludeType<FisherLedgerTillActor>();
                opts.Services.AddSingleton<FisherTillFloor>();
                _database = FisherActorHost.Configure(opts, "fisher_actors_7093", "tills", 2);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database?.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private FisherTillFloor theFloor => _host.Services.GetRequiredService<FisherTillFloor>();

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
        var json = await session.LoadJsonAsync<T>(id, TestContext.Current.CancellationToken);
        return (stored.ShouldNotBeNull(), json.ShouldNotBeNull());
    }

    private static void hasNoUnsavedMembers(string json)
    {
        json.ShouldNotContain("label", Case.Insensitive);
        json.ShouldNotContain("drawer", Case.Insensitive);

        // Nor that this copy was activated, or the next one never would be
        json.ShouldNotContain("activated", Case.Insensitive);
    }

    // OnActivated runs once for each copy that comes into memory, and the handlers see both unsaved members on every one
    private async Task rebuiltEachTimeAsync(Uri actor, Guid id, Func<object> ringUp, Func<object> ringUpOnAStickyKey)
    {
        // Passivated by an operator
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        (await registry.PassivateAsync(actor, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        (await Polling.UntilAsync(() => !isInMemory(actor), 30.Seconds())).ShouldBeTrue();
        theFloor.PassivationsOf(id).ShouldBe(1);

        await sendAsync(ringUp());
        theFloor.ActivationsOf(id).ShouldBe(2);

        // A failed message throws the copy away without OnPassivating, and its retry loads the till again
        await sendAndRetryAsync(ringUpOnAStickyKey());
        theFloor.ActivationsOf(id).ShouldBe(3);
        theFloor.PassivationsOf(id).ShouldBe(1);

        // The slot moves
        var slot = slotOf(actor);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, TestContext.Current.CancellationToken);
        theFloor.PassivationsOf(id).ShouldBe(2);

        await theRuntime.Endpoints.StartListenerAsync(slot.External, TestContext.Current.CancellationToken);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        theFloor.ActivationsOf(id).ShouldBe(3);

        await sendAsync(ringUp());
        theFloor.ActivationsOf(id).ShouldBe(4);
    }

    [Fact]
    public async Task a_document_actors_unsaved_members_are_not_stored_and_on_activated_rebuilds_them()
    {
        var id = Guid.NewGuid();

        // Start created the till, and OnActivated waits for the next message
        await sendAsync(new OpenFisherTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpFisherTill(id));
        await sendAsync(new RingUpFisherTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, json) = await storedAsync<FisherTillActor>(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(FisherTillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();
        hasNoUnsavedMembers(json);

        await rebuiltEachTimeAsync(new Uri($"actor://fisher-till/{id}"), id, () => new RingUpFisherTill(id),
            () => new RingUpFisherTillOnAStickyKey(id));

        (stored, _) = await storedAsync<FisherTillActor>(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(FisherTillActor.Everything);
    }

    [Fact]
    public async Task an_event_sourced_actors_unsaved_members_are_not_in_its_snapshot_and_on_activated_rebuilds_them()
    {
        var id = Guid.NewGuid();

        await sendAsync(new OpenFisherLedgerTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        // The event store hands the same copy back after each commit, so it is activated once
        await sendAsync(new RingUpFisherLedgerTill(id));
        await sendAsync(new RingUpFisherLedgerTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, json) = await storedAsync<FisherLedgerTillActor>(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(FisherTillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();
        hasNoUnsavedMembers(json);

        await rebuiltEachTimeAsync(new Uri($"actor://fisher-ledger-till/{id}"), id, () => new RingUpFisherLedgerTill(id),
            () => new RingUpFisherLedgerTillOnAStickyKey(id));

        (stored, _) = await storedAsync<FisherLedgerTillActor>(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(FisherTillActor.Everything);
    }
}

/// <summary>What the tills' lifecycle methods did. A service, so the generated code has something to inject</summary>
public class FisherTillFloor
{
    private readonly ConcurrentDictionary<Guid, int> _activations = new();
    private readonly ConcurrentDictionary<Guid, int> _passivations = new();

    public void Activated(Guid till) => _activations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public void Passivating(Guid till) => _passivations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public int ActivationsOf(Guid till) => _activations.GetValueOrDefault(till);

    public int PassivationsOf(Guid till) => _passivations.GetValueOrDefault(till);
}

/// <summary>What a till keeps in memory and never saves</summary>
public class FisherTillDrawer
{
    public bool Open { get; set; } = true;
}

public class FisherStickyKeyException() : Exception("The key stuck");

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("fisher-till")]
public class FisherTillActor : Actor, IRevisioned
{
    public const string Everything = "both";

    public Guid Id { get; set; }
    public int Rings { get; set; }

    /// <summary>Which of the unsaved members the last handler found filled in</summary>
    public string Saw { get; set; } = "";

    // Not saved: a private field is never serialized
    private FisherTillDrawer? _drawer;

    // Not saved: Fisher's serializer leaves it out
    [JsonIgnore]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static string Describe(bool drawer, bool label) =>
        drawer && label ? Everything : drawer ? "the private field only" : label ? "the ignored property only" : "neither";

    public static FisherTillActor Start(OpenFisherTill command) => new() { Id = command.Id };

    public void OnActivated(FisherTillFloor floor)
    {
        _drawer = new FisherTillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    public void OnPassivating(FisherTillFloor floor) => floor.Passivating(Id);

    public void Handle(RingUpFisherTill command) => ring();

    [RetryNow(typeof(FisherStickyKeyException), 50)]
    public void Handle(RingUpFisherTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new FisherStickyKeyException();

        ring();
    }

    private void ring()
    {
        Rings++;
        Saw = Describe(_drawer != null, Label != null);
    }
}

public record OpenFisherTill(Guid Id);

public record RingUpFisherTill(Guid Id);

/// <summary>Fails on its first attempt</summary>
public record RingUpFisherTillOnAStickyKey(Guid Id);

/// <summary>A till whose state is its own event stream</summary>
[WolverineIgnore]
[Actor("fisher-ledger-till")]
public class FisherLedgerTillActor : EventSourcedActor
{
    public Guid Id { get; set; }
    public int Rings { get; set; }
    public string Saw { get; set; } = "";

    // Not saved: a private field is never in the snapshot
    private FisherTillDrawer? _drawer;

    // Not saved: the snapshot's serializer leaves it out
    [JsonIgnore]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static FisherLedgerTillOpened Start(OpenFisherLedgerTill command) => new(command.Id);

    public async Task OnActivatedAsync(FisherTillFloor floor, CancellationToken cancellation)
    {
        await Task.Yield();
        _drawer = new FisherTillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    public void OnPassivating(FisherTillFloor floor) => floor.Passivating(Id);

    public FisherLedgerTillRang Handle(RingUpFisherLedgerTill command) => rang();

    [RetryNow(typeof(FisherStickyKeyException), 50)]
    public FisherLedgerTillRang Handle(RingUpFisherLedgerTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new FisherStickyKeyException();

        return rang();
    }

    // What the handler saw goes into the event, and from there into the state
    private FisherLedgerTillRang rang() => new(FisherTillActor.Describe(_drawer != null, Label != null));

    public void Apply(FisherLedgerTillOpened e) => Id = e.Id;

    public void Apply(FisherLedgerTillRang e)
    {
        Rings++;
        Saw = e.Saw;
    }
}

public record OpenFisherLedgerTill(Guid Id);

public record RingUpFisherLedgerTill(Guid Id);

public record RingUpFisherLedgerTillOnAStickyKey(Guid Id);

public record FisherLedgerTillOpened(Guid Id);

public record FisherLedgerTillRang(string Saw);
