using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests;

// GH-6957. An actor's OnActivated and OnPassivating methods, and members that are not saved, for an actor kept in the
// lightweight saga tables: the members are not stored, and OnActivated rebuilds them after everything that takes the
// copy out of memory
public abstract class actor_lifecycle_methods_6957<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6957");

    private IHost _host = null!;
    private bool _stopped;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TillActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<TillActor>();

                opts.Services.AddSingleton<TillFloor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tills", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped) await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private TillFloor theFloor => _host.Services.GetRequiredService<TillFloor>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(Uri actor)
    {
        var actors = theRuntime.ActorRuntime()!;
        actors.TryResolve(actor.ToString(), out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, actor.ToString(), tenant);
    }

    private bool isInMemory(Uri actor) =>
        slotOf(actor).TryFind(actor.ToString(), out var activation) && activation.IsLoaded;

    private async Task<TillActor> storedAsync(Guid id)
    {
        var type = theRuntime.ActorRuntime()!.TypeFor(typeof(TillActor))!;
        var stored = await type.Persistence!.LoadActorAsync(theRuntime, typeof(TillActor), id, null,
            TestContext.Current.CancellationToken);
        return stored.ShouldBeOfType<TillActor>();
    }

    [Fact]
    public async Task unsaved_members_are_not_stored_and_on_activated_rebuilds_them_each_time_the_actor_comes_into_memory()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://till/{id}");
        var registry = _host.Services.GetRequiredService<IActorRegistry>();

        await sendAsync(new OpenTill(id));

        // Start created the till, and OnActivated waits for the next message
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUp(id));
        await sendAsync(new RingUp(id));

        // Once, however many messages the copy in memory handles
        theFloor.ActivationsOf(id).ShouldBe(1);

        // The handler saw both members, and neither one is in what was stored
        var stored = await storedAsync(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(TillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();

        var state = await theRuntime.SagaStorage.ReadSagaAsync(typeof(TillActor).FullNameInCode(), id,
            TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetRawText().ShouldNotContain("label", Case.Insensitive);
        state.State.GetRawText().ShouldNotContain("drawer", Case.Insensitive);

        // Passivated by an operator: OnPassivating, then OnActivated for the copy the next message loads
        (await registry.PassivateAsync(actor, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => !isInMemory(actor), 30.Seconds());
        theFloor.PassivationsOf(id).ShouldBe(1);

        await sendAsync(new RingUp(id));
        theFloor.ActivationsOf(id).ShouldBe(2);

        // A failed message throws the copy away without OnPassivating, and its retry loads the till again
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new RingUpOnAStickyKey(id));
        theFloor.ActivationsOf(id).ShouldBe(3);
        theFloor.PassivationsOf(id).ShouldBe(1);

        // The slot moves: OnPassivating as this node gives it up, OnActivated on the next owner's first message
        var slot = slotOf(actor);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, TestContext.Current.CancellationToken);
        theFloor.PassivationsOf(id).ShouldBe(2);

        await theRuntime.Endpoints.StartListenerAsync(slot.External, TestContext.Current.CancellationToken);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // The slot loaded the till as it started, which is not an activation
        isInMemory(actor).ShouldBeTrue();
        theFloor.ActivationsOf(id).ShouldBe(3);

        await sendAsync(new RingUp(id));
        theFloor.ActivationsOf(id).ShouldBe(4);

        stored = await storedAsync(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(TillActor.Everything);
    }

    [Fact]
    public void the_code_that_calls_the_lifecycle_methods_is_part_of_the_applications_generated_code()
    {
        // What codegen preview and codegen write work from
        var collections = _host.Services.GetServices<JasperFx.CodeGeneration.ICodeFileCollection>().ToArray();
        var lifecycle = collections.SelectMany(x => x.BuildFiles())
            .Where(x => x.FileName.Contains("TillActor") && x.FileName.Contains("Lifecycle"))
            .ToArray();
        lifecycle.Length.ShouldBe(1);

        var builder = new JasperFx.CodeGeneration.DynamicCodeBuilder(_host.Services, collections)
        {
            ServiceVariableSource = _host.Services.GetService<JasperFx.CodeGeneration.Model.IServiceVariableSource>()
        };
        var code = builder.GenerateAllCode();

        var typeName = lifecycle[0].FileName;
        code.ShouldContain($"class {typeName}");
        code.ShouldContain($": {typeof(ActorLifecycleHandler).FullNameInCode()}");
        code.ShouldContain(".OnActivated(");
        code.ShouldContain(".OnPassivating(");

        // Found by name under TypeLoadMode.Static, so the generated handler registry roots it for Native AOT beside
        // the generated handlers
        code.ShouldContain("DynamicDependency(");
        code.ShouldContain($"Internal.Generated.WolverineHandlers.{typeName})");

        // And the actor's handlers activate the copy they are about to run on
        code.ShouldContain($"{typeof(ActorExecution).FullNameInCode()}.{nameof(ActorExecution.ActivateAsync)}(");
    }

    [Fact]
    public async Task on_passivating_runs_when_the_application_stops()
    {
        var id = Guid.NewGuid();

        await sendAsync(new OpenTill(id));
        await sendAsync(new RingUp(id));
        theFloor.PassivationsOf(id).ShouldBe(0);

        var floor = theFloor;
        await _host.StopAsync(TestContext.Current.CancellationToken);
        _stopped = true;

        floor.PassivationsOf(id).ShouldBe(1);
    }
}

/// <summary>What the tills' lifecycle methods did. A service, so the generated code has something to inject</summary>
public class TillFloor
{
    private readonly ConcurrentDictionary<Guid, int> _activations = new();
    private readonly ConcurrentDictionary<Guid, int> _passivations = new();

    public void Activated(Guid till) => _activations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public void Passivating(Guid till) => _passivations.AddOrUpdate(till, 1, (_, count) => count + 1);

    public int ActivationsOf(Guid till) => _activations.GetValueOrDefault(till);

    public int PassivationsOf(Guid till) => _passivations.GetValueOrDefault(till);
}

/// <summary>What a till keeps in memory and never saves</summary>
public class TillDrawer
{
    public bool Open { get; set; } = true;
}

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("till")]
public class TillActor : Actor
{
    public const string Everything = "both";

    public Guid Id { get; set; }
    public int Rings { get; set; }

    /// <summary>Which of the unsaved members the last handler found filled in</summary>
    public string Saw { get; set; } = "";

    // Not saved: a private field is never serialized
    private TillDrawer? _drawer;

    // Not saved: a public property the serializer is told to leave out
    [JsonIgnore]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static TillActor Start(OpenTill command) => new() { Id = command.Id };

    public void OnActivated(TillFloor floor)
    {
        _drawer = new TillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    // An ILogger is the actor type's own
    public void OnPassivating(TillFloor floor, ILogger logger)
    {
        logger.LogDebug("Till {Till} is leaving memory", Id);
        floor.Passivating(Id);
    }

    public void Handle(RingUp command) => ring();

    [RetryNow(typeof(StickyKeyException), 50)]
    public void Handle(RingUpOnAStickyKey command, Envelope envelope)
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

public static class TillMembers
{
    public static string Describe(bool drawer, bool label) =>
        drawer && label ? TillActor.Everything : drawer ? "the private field only" : label ? "the ignored property only" : "neither";
}

public record OpenTill(Guid Id);

public record RingUp(Guid Id);

/// <summary>Fails on its first attempt</summary>
public record RingUpOnAStickyKey(Guid Id);

public class StickyKeyException() : Exception("The key stuck");

// GH-6957 with GH-6949's testing switch: no copy is kept between messages, so OnActivated runs before every message,
// and OnPassivating never runs
public class actor_lifecycle_methods_with_reload_on_every_message_6957 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private static readonly string Schema = Backend.SchemaFor("actors_6957_reload");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TillActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<TillActor>();

                opts.Services.AddSingleton<TillFloor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tills", 2));
                    actors.ReloadOnEveryMessage = true;
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task on_activated_runs_before_every_message()
    {
        var id = Guid.NewGuid();
        var floor = _host.Services.GetRequiredService<TillFloor>();

        Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(message);

        await sendAsync(new OpenTill(id));
        await sendAsync(new RingUp(id));
        await sendAsync(new RingUp(id));
        await sendAsync(new RingUp(id));

        floor.ActivationsOf(id).ShouldBe(3);
        floor.PassivationsOf(id).ShouldBe(0);

        var type = _host.GetRuntime().ActorRuntime()!.TypeFor(typeof(TillActor))!;
        var stored = (TillActor)(await type.Persistence!.LoadActorAsync(_host.GetRuntime(), typeof(TillActor), id, null,
            TestContext.Current.CancellationToken))!;
        stored.Rings.ShouldBe(3);
        stored.Saw.ShouldBe(TillActor.Everything);
    }
}

// The backends this specification runs on
public class actor_lifecycle_methods_6957_on_postgresql : actor_lifecycle_methods_6957<PostgresqlActors>;

public class actor_lifecycle_methods_6957_on_sqlserver : actor_lifecycle_methods_6957<SqlServerActors>;
