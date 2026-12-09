using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Polecat;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-6359, the Polecat twin of GH-6255. Actors stored as Polecat documents: the document must implement IRevisioned,
// the copy is kept in memory between messages, Polecat's revision check fences a stale copy, and a slot loads its
// registered actors when it starts
public class polecat_document_actors_6359 : IAsyncLifetime
{
    private const string Schema = "polecat_actors_6359";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        PolecatTallyActor.Instances.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolecatTallyActor>();
                PolecatActorHost.Configure(opts, Schema, "tallies", 2);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private async Task<PolecatTallyActor> loadAsync(Guid id)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        return (await session.LoadAsync<PolecatTallyActor>(id))!;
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
        await sendAsync(new StartPolecatTally(id));
        for (var i = 0; i < 4; i++) await sendAsync(new AddToPolecatTally(id, 1));

        PolecatTallyActor.Instances[id].Skip(1).Distinct().Count().ShouldBe(1);

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(4);
        stored.Version.ShouldBe(5);
    }

    [Fact]
    public async Task a_stale_copy_fails_the_revision_check_and_the_actor_reloads()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartPolecatTally(id));
        await sendAsync(new AddToPolecatTally(id, 1));

        // Written outside the actor's mailbox: the slot's copy is now one revision behind
        await _host.MessageBus().InvokeAsync(new AddToPolecatTally(id, 10), TestContext.Current.CancellationToken);
        (await loadAsync(id)).Total.ShouldBe(11);

        await sendAsync(new AddToPolecatTally(id, 100));

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(111);
    }

    [Fact]
    public async Task a_slot_loads_its_registered_actors_when_it_starts()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://polecat-tally/{id}";
        await sendAsync(new StartPolecatTally(id));
        await sendAsync(new AddToPolecatTally(id, 1));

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
        var before = PolecatTallyActor.Instances[id].Count;
        await sendAsync(new AddToPolecatTally(id, 2));

        PolecatTallyActor.Instances[id].Count.ShouldBe(before + 1);
        var stored = await loadAsync(id);
        stored.Total.ShouldBe(3);
        stored.Version.ShouldBe(3);
    }
}

public class polecat_actor_without_a_revision_is_refused_6359
{
    [Fact]
    public async Task startup_names_irevisioned()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<UnrevisionedPolecatActor>();
                    PolecatActorHost.Configure(opts, "polecat_actors_6359", "unrevisioned", 1);
                }).StartAsync();
        });

        ex.Message.ShouldContain("IRevisioned");
        ex.Message.ShouldContain("Polecat");
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-tally")]
public class PolecatTallyActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, List<int>> Instances = new();

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static PolecatTallyActor Start(StartPolecatTally command) => new() { Id = command.Id };

    public void Handle(AddToPolecatTally command)
    {
        Total += command.Amount;
        Instances.GetOrAdd(Id, _ => new List<int>()).Add(RuntimeHelpers.GetHashCode(this));
    }
}

public record StartPolecatTally(Guid Id);

public record AddToPolecatTally(Guid Id, int Amount);

[WolverineIgnore]
[Actor("polecat-unrevisioned")]
public class UnrevisionedPolecatActor : Actor
{
    public Guid Id { get; set; }

    public static UnrevisionedPolecatActor Start(StartUnrevisionedPolecat command) => new() { Id = command.Id };
}

public record StartUnrevisionedPolecat(Guid Id);
