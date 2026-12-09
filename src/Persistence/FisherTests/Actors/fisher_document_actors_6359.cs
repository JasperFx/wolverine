using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
using Wolverine.Fisher;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace FisherTests.Actors;

// GH-6359, the Fisher twin of GH-6255. Actors stored as Fisher documents: the document must implement IRevisioned,
// the copy is kept in memory between messages, Fisher's revision check fences a stale copy, and a slot loads its
// registered actors when it starts
public class fisher_document_actors_6359 : IAsyncLifetime
{
    private const string Schema = "fisher_actors_6359";

    private IHost _host = null!;
    private FisherTestDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        FisherTallyActor.Instances.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<FisherTallyActor>();
                _database = FisherActorHost.Configure(opts, Schema, "tallies", 2);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database?.Dispose();
    }

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private async Task<FisherTallyActor> loadAsync(Guid id)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        return (await session.LoadAsync<FisherTallyActor>(id))!;
    }

    private ActorSlot slotOf(string identity)
    {
        var actors = _host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant);
    }

    [Fact]
    public async Task the_document_is_kept_in_memory_and_saved_on_every_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartFisherTally(id));
        for (var i = 0; i < 4; i++) await sendAsync(new AddToFisherTally(id, 1));

        FisherTallyActor.Instances[id].Skip(1).Distinct().Count().ShouldBe(1);

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(4);
        stored.Version.ShouldBe(5);
    }

    [Fact]
    public async Task a_stale_copy_fails_the_revision_check_and_the_actor_reloads()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartFisherTally(id));
        await sendAsync(new AddToFisherTally(id, 1));

        // Written outside the actor's mailbox: the slot's copy is now one revision behind
        await _host.MessageBus().InvokeAsync(new AddToFisherTally(id, 10), TestContext.Current.CancellationToken);
        (await loadAsync(id)).Total.ShouldBe(11);

        await sendAsync(new AddToFisherTally(id, 100));

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(111);
    }

    [Fact]
    public async Task a_slot_loads_its_registered_actors_when_it_starts()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://fisher-tally/{id}";
        await sendAsync(new StartFisherTally(id));
        await sendAsync(new AddToFisherTally(id, 1));

        // What the slot's exclusive listener agent does when the slot moves away and back
        var slot = slotOf(identity);
        var runtime = _host.GetRuntime();
        await runtime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await runtime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // Loaded through LoadActorAsync before any message reached it
        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();

        // And the loaded copy carries the stored revision, so the next message saves without a conflict
        var before = FisherTallyActor.Instances[id].Count;
        await sendAsync(new AddToFisherTally(id, 2));

        FisherTallyActor.Instances[id].Count.ShouldBe(before + 1);
        var stored = await loadAsync(id);
        stored.Total.ShouldBe(3);
        stored.Version.ShouldBe(3);
    }
}

public class fisher_actor_without_a_revision_is_refused_6359
{
    [Fact]
    public async Task startup_names_irevisioned()
    {
        FisherTestDatabase? database = null;
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<UnrevisionedFisherActor>();
                    database = FisherActorHost.Configure(opts, "fisher_unrevisioned_6359", "unrevisioned", 1);
                }).StartAsync();
        });

        ex.Message.ShouldContain("IRevisioned");
        ex.Message.ShouldContain("Fisher");
        database?.Dispose();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("fisher-tally")]
public class FisherTallyActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, List<int>> Instances = new();

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static FisherTallyActor Start(StartFisherTally command) => new() { Id = command.Id };

    public void Handle(AddToFisherTally command)
    {
        Total += command.Amount;
        Instances.GetOrAdd(Id, _ => new List<int>()).Add(RuntimeHelpers.GetHashCode(this));
    }
}

public record StartFisherTally(Guid Id);

public record AddToFisherTally(Guid Id, int Amount);

[WolverineIgnore]
[Actor("fisher-unrevisioned")]
public class UnrevisionedFisherActor : Actor
{
    public Guid Id { get; set; }

    public static UnrevisionedFisherActor Start(StartUnrevisionedFisher command) => new() { Id = command.Id };
}

public record StartUnrevisionedFisher(Guid Id);
