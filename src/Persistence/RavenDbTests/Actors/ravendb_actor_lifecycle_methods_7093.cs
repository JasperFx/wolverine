using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Commands;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.RabbitMQ;
using Wolverine.RavenDb;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace RavenDbTests.Actors;

// GH-7093, the RavenDb twin of GH-6957's tests. An actor's OnActivated and OnPassivating methods, and members that are not
// saved, for an actor kept as a RavenDb document. The RavenDb client serializes with Newtonsoft.Json, so what a document
// leaves out is not quite what System.Text.Json would
[Collection("raven")]
public class ravendb_actor_lifecycle_methods_7093 : IAsyncLifetime
{
    private IHost _host = null!;
    private IDocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = new DatabaseFixture().StartRavenStore();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RavenDbTillActor>();
                opts.Services.AddSingleton<RavenDbTillFloor>();

                opts.UseRavenDbPersistence();
                opts.Services.AddSingleton(_store);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors => actors.GlobalPartitioned(t =>
                    t.UseShardedRabbitQueues($"tills-ravendb-{Guid.NewGuid():N}"[..30], 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private RavenDbTillFloor theFloor => _host.Services.GetRequiredService<RavenDbTillFloor>();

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

    private async Task<(RavenDbTillActor Stored, string Json)> storedAsync(string id)
    {
        using var session = _store.OpenAsyncSession();
        var stored = await session.LoadAsync<RavenDbTillActor>(id, TestContext.Current.CancellationToken);

        var command = new GetDocumentsCommand(_store.Conventions, id, null, false);
        await session.Advanced.RequestExecutor.ExecuteAsync(command, session.Advanced.Context, null,
            TestContext.Current.CancellationToken);
        return (stored.ShouldNotBeNull(), command.Result.Results[0].ToString()!);
    }

    // OnActivated runs once for each copy that comes into memory, and the handlers see both unsaved members on every one
    private async Task rebuiltEachTimeAsync(Uri actor, string id, Func<object> ringUp, Func<object> ringUpOnAStickyKey)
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
    public async Task unsaved_members_are_not_stored_and_on_activated_rebuilds_them_each_time_the_actor_comes_into_memory()
    {
        var id = $"till-{Guid.NewGuid():N}"[..14];

        // Start created the till, and OnActivated waits for the next message
        await sendAsync(new OpenRavenDbTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpRavenDbTill(id));
        await sendAsync(new RingUpRavenDbTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, _) = await storedAsync(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(RavenDbTillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();

        await rebuiltEachTimeAsync(ActorIdentity.UriFor("ravendb-till", id), id, () => new RingUpRavenDbTill(id),
            () => new RingUpRavenDbTillOnAStickyKey(id));

        (stored, var json) = await storedAsync(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(RavenDbTillActor.Everything);
        json.ShouldNotContain("label", Case.Insensitive);
        json.ShouldNotContain("drawer", Case.Insensitive);

        // Nor that this copy was activated, or the next one never would be
        json.ShouldNotContain("activated", Case.Insensitive);
    }

    // The trap the documentation warns about
    [Fact]
    public async Task a_private_property_and_one_with_system_text_jsons_json_ignore_are_saved()
    {
        var id = $"till-{Guid.NewGuid():N}"[..14];

        await sendAsync(new OpenRavenDbTill(id));
        await sendAsync(new RingUpRavenDbTill(id));

        var (stored, json) = await storedAsync(id);
        json.ShouldContain("wrongAttribute", Case.Insensitive);
        stored.WrongAttribute.ShouldBe("saved after all");
        json.ShouldContain("saved too");
    }
}

/// <summary>What the tills' lifecycle methods did. A service, so the generated code has something to inject</summary>
public class RavenDbTillFloor
{
    private readonly ConcurrentDictionary<string, int> _activations = new();
    private readonly ConcurrentDictionary<string, int> _passivations = new();

    public void Activated(string till) => _activations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public void Passivating(string till) => _passivations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public int ActivationsOf(string till) => _activations.GetValueOrDefault(till);

    public int PassivationsOf(string till) => _passivations.GetValueOrDefault(till);
}

/// <summary>What a till keeps in memory and never saves</summary>
public class RavenDbTillDrawer
{
    public bool Open { get; set; } = true;
}

public class RavenDbStickyKeyException() : Exception("The key stuck");

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("ravendb-till")]
public class RavenDbTillActor : Actor
{
    public const string Everything = "both";

    public string Id { get; set; } = null!;
    public int Rings { get; set; }

    /// <summary>Which of the unsaved members the last handler found filled in</summary>
    public string Saw { get; set; } = "";

    // Not saved: a private field is never serialized
    private RavenDbTillDrawer? _drawer;

    // Not saved: Newtonsoft.Json's attribute, which the RavenDb client's serializer reads
    [Newtonsoft.Json.JsonIgnore]
    public string? Label { get; set; }

    // Saved: the RavenDb client's serializer does not know System.Text.Json's attribute
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WrongAttribute { get; set; }

    // Saved: the RavenDB client saves a property even when it is private
    private string? Shelf { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static RavenDbTillActor Start(OpenRavenDbTill command) => new() { Id = command.TillId };

    public void OnActivated(RavenDbTillFloor floor)
    {
        _drawer = new RavenDbTillDrawer();
        Label = "till " + Id;
        WrongAttribute = "saved after all";
        Shelf = "saved too";
        floor.Activated(Id);
    }

    public void OnPassivating(RavenDbTillFloor floor) => floor.Passivating(Id);

    public void Handle(RingUpRavenDbTill command) => ring();

    [RetryNow(typeof(RavenDbStickyKeyException), 50)]
    public void Handle(RingUpRavenDbTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new RavenDbStickyKeyException();

        ring();
    }

    private void ring()
    {
        Rings++;
        Saw = _drawer != null && Label != null ? Everything : $"drawer: {_drawer != null}, label: {Label != null}";
    }
}

public record OpenRavenDbTill([property: SagaIdentity] string TillId);

public record RingUpRavenDbTill([property: SagaIdentity] string TillId);

/// <summary>Fails on its first attempt</summary>
public record RingUpRavenDbTillOnAStickyKey([property: SagaIdentity] string TillId);
