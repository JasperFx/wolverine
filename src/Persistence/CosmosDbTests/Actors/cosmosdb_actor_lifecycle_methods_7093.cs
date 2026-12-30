using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json.Linq;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace CosmosDbTests.Actors;

// GH-7093, the CosmosDb twin of GH-6957's tests. An actor's OnActivated and OnPassivating methods, and members that are not
// saved, for an actor kept as a CosmosDb document. The CosmosDb client serializes with Newtonsoft.Json, so what a document
// leaves out is not quite what System.Text.Json would
[Collection("cosmosdb")]
public class cosmosdb_actor_lifecycle_methods_7093(AppFixture fixture) : IAsyncLifetime
{
    private IHost _host = null!;
    private readonly List<string> _tills = [];

    public async ValueTask InitializeAsync()
    {
        
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CosmosDbTillActor>();
                opts.Services.AddSingleton<CosmosDbTillFloor>();

                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
                opts.Services.AddSingleton(fixture.Client);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors => actors.GlobalPartitioned(t =>
                    t.UseShardedRabbitQueues($"tills-cosmosdb-{Guid.NewGuid():N}"[..30], 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

        // The store's reset leaves actor state alone, and a till left in the collection's shared container would be read
        // by another class's idle saga queries as a saga of its own type
        foreach (var id in _tills)
        {
            await fixture.Container.DeleteItemStreamAsync(id, PartitionKey.None);
        }
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private CosmosDbTillFloor theFloor => _host.Services.GetRequiredService<CosmosDbTillFloor>();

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

    private async Task<(CosmosDbTillActor Stored, string Json)> storedAsync(string id)
    {
        var response = await fixture.Container.ReadItemAsync<JObject>(id, PartitionKey.None,
            cancellationToken: TestContext.Current.CancellationToken);
        var stored = await fixture.Container.ReadItemAsync<CosmosDbTillActor>(id, PartitionKey.None,
            cancellationToken: TestContext.Current.CancellationToken);
        return (stored.Resource, response.Resource.ToString());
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
        _tills.Add(id);

        // Start created the till, and OnActivated waits for the next message
        await sendAsync(new OpenCosmosDbTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpCosmosDbTill(id));
        await sendAsync(new RingUpCosmosDbTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        var (stored, _) = await storedAsync(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(CosmosDbTillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();

        await rebuiltEachTimeAsync(ActorIdentity.UriFor("cosmosdb-till", id), id, () => new RingUpCosmosDbTill(id),
            () => new RingUpCosmosDbTillOnAStickyKey(id));

        (stored, var json) = await storedAsync(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(CosmosDbTillActor.Everything);
        json.ShouldNotContain("label", Case.Insensitive);
        json.ShouldNotContain("drawer", Case.Insensitive);

        // Nor that this copy was activated, or the next one never would be
        json.ShouldNotContain("activated", Case.Insensitive);
    }

    // The trap the documentation warns about
    [Fact]
    public async Task system_text_jsons_json_ignore_does_not_keep_a_member_out_of_the_document()
    {
        var id = $"till-{Guid.NewGuid():N}"[..14];
        _tills.Add(id);

        await sendAsync(new OpenCosmosDbTill(id));
        await sendAsync(new RingUpCosmosDbTill(id));

        var (stored, json) = await storedAsync(id);
        json.ShouldContain("wrongAttribute", Case.Insensitive);
        stored.WrongAttribute.ShouldBe("saved after all");
        json.ShouldNotContain("shelf", Case.Insensitive);
    }
}

/// <summary>What the tills' lifecycle methods did. A service, so the generated code has something to inject</summary>
public class CosmosDbTillFloor
{
    private readonly ConcurrentDictionary<string, int> _activations = new();
    private readonly ConcurrentDictionary<string, int> _passivations = new();

    public void Activated(string till) => _activations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public void Passivating(string till) => _passivations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public int ActivationsOf(string till) => _activations.GetValueOrDefault(till);

    public int PassivationsOf(string till) => _passivations.GetValueOrDefault(till);
}

/// <summary>What a till keeps in memory and never saves</summary>
public class CosmosDbTillDrawer
{
    public bool Open { get; set; } = true;
}

public class CosmosDbStickyKeyException() : Exception("The key stuck");

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("cosmosdb-till")]
public class CosmosDbTillActor : Actor
{
    public const string Everything = "both";

    public string Id { get; set; } = null!;
    public int Rings { get; set; }

    /// <summary>Which of the unsaved members the last handler found filled in</summary>
    public string Saw { get; set; } = "";

    // Not saved: a private field is never serialized
    private CosmosDbTillDrawer? _drawer;

    // Not saved: Newtonsoft.Json's attribute, which the CosmosDb client's serializer reads
    [Newtonsoft.Json.JsonIgnore]
    public string? Label { get; set; }

    // Saved: the CosmosDb client's serializer does not know System.Text.Json's attribute
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WrongAttribute { get; set; }

    // Not saved: the CosmosDB client leaves out a property that is not public
    private string? Shelf { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static CosmosDbTillActor Start(OpenCosmosDbTill command) => new() { Id = command.TillId };

    public void OnActivated(CosmosDbTillFloor floor)
    {
        _drawer = new CosmosDbTillDrawer();
        Label = "till " + Id;
        WrongAttribute = "saved after all";
        Shelf = "not this one";
        floor.Activated(Id);
    }

    public void OnPassivating(CosmosDbTillFloor floor) => floor.Passivating(Id);

    public void Handle(RingUpCosmosDbTill command) => ring();

    [RetryNow(typeof(CosmosDbStickyKeyException), 50)]
    public void Handle(RingUpCosmosDbTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new CosmosDbStickyKeyException();

        ring();
    }

    private void ring()
    {
        Rings++;
        Saw = _drawer != null && Label != null ? Everything : $"drawer: {_drawer != null}, label: {Label != null}";
    }
}

public record OpenCosmosDbTill([property: SagaIdentity] string TillId);

public record RingUpCosmosDbTill([property: SagaIdentity] string TillId);

/// <summary>Fails on its first attempt</summary>
public record RingUpCosmosDbTillOnAStickyKey([property: SagaIdentity] string TillId);
