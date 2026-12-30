// AOT smoke test #5 (GH-4765) — see the csproj header for the full story. Boots a SQLITE-BACKED
// Wolverine host inside a REAL Native AOT binary and drives a saga through it, which is the first time
// any CI lane has executed a persistence-composed chain in a native image.
//
// Exit 0 only when the saga's state actually changed. Every failure path says which stage broke, because
// the point of this lane is to tell "the saga frame was trimmed" apart from "nothing was discovered at
// all" apart from "the store did not persist".
//
// `codegen write` refreshes the committed pre-gen under Internal/Generated/ — run it under plain
// `dotnet run` from THIS directory, never from the native binary.
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Sqlite;

var isCli = args.Length > 0 && args[0] is "codegen" or "describe" or "help" or "?";

// A fresh file per run. A database left behind by a previous run could let the assertions below pass on
// stale rows — the same class of measurement error the perf rig's per-run schema drop exists to avoid.
var databasePath = Path.Combine(Path.GetTempPath(), $"wolverine_aot_saga_{Guid.NewGuid():n}.db");

var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    opts.ServiceName = "aot-saga-smoke";

    // Solo: one SQLite file takes one writer, and a native smoke has no business electing a leader.
    opts.Durability.Mode = DurabilityMode.Solo;

    opts.PersistMessagesWithSqlite($"Data Source={databasePath}")
        // GH-4805. The seam this lane exists to prove: without it, the first saga insert in a native
        // image throws "Reflection-based serialization has been disabled for this application" and an
        // application has no way to intervene -- the schema used JsonSerializerOptions.Default.
        .UseSagaSerializerOptions(new JsonSerializerOptions { TypeInfoResolver = AotSagaJsonContext.Default })
        .EnableMessageTransport(transport => transport.AutoProvision());

    opts.Discovery.DisableConventionalDiscovery()
        .IncludeType(typeof(AotSaga))
        .IncludeType(typeof(AotLamp));

    // GH-7093. An actor with lifecycle methods: its OnActivated and OnPassivating run through generated code that
    // belongs to no handler chain, and that ActorRuntime finds by name under TypeLoadMode.Static. The actor's messages
    // can come through a SQLite queue, so they need a source generated serializer. The startup check asks for one that
    // knows every message a slot can receive. GH-7106: those of Wolverine.Actors are not listed in the context, because
    // the package brings its own metadata for them
    opts.UseSystemTextJsonForSerialization(AotSagaJsonContext.Default);
    opts.Services.AddSingleton<AotLampLog>();
    opts.UseActors(actors =>
    {
        actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("aot_actors", 2));
        actors.ReminderPollingTime = 100.Milliseconds();
    });

    // GH-4811. Inferred grouping asks every chain for a message identity property and builds a grouping
    // accessor from it -- inside HandlerGraph.Compile(), which runs at startup under TypeLoadMode.Static
    // with the generated code already compiled in. For a saga chain the property it finds is the saga's
    // own identity, so this closes an accessor over a GUID, and GH-4805 measured that no rooting
    // mechanism can make ILC generate code for a value-type instantiation. The local-queue subscription
    // is what lets the assertion below build a route and read the group id back out; nothing is sent.
    opts.MessagePartitioning.UseInferredMessageGrouping();
    opts.PublishMessage<StartAotSaga>().ToLocalQueue("aot-partition");

    if (!isCli)
    {
        opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
        opts.Services.CritterStackDefaults(cr =>
        {
            cr.Production.AssertAllPreGeneratedTypesExist = true;
            cr.Development.AssertAllPreGeneratedTypesExist = true;
        });
    }
});

var host = builder.Build();

if (isCli)
{
    return await host.RunJasperFxCommands(args);
}

try
{
    await host.StartAsync();

    // GH-4810. Every type the generated registries root has to have survived ILC. RootedTypes() names them with
    // typeof tokens in a method this line calls BY NAME, so it stays alive without reflection -- the roots type
    // itself is invisible to reflection in a native image -- and a root that was emitted but never generated
    // (a [DynamicDependency] over a value-type instantiation, GH-4805) fails here instead of in production.
    var rooted = new Internal.Generated.WolverineHandlers.GeneratedHandlerRegistry().RootedTypes()
        .ToArray();
    if (rooted.Length == 0)
    {
        await Console.Error.WriteLineAsync(
            "FAIL: the generated registries root nothing, so the check below would pass vacuously. Regenerate the pre-gen with `codegen write`.");
        return 1;
    }

    var unrooted = Wolverine.Configuration.AotRootVerification.Verify(rooted);
    if (unrooted.Count > 0)
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: {unrooted.Count} of {rooted.Length} rooted types did not survive ILC:{Environment.NewLine}  " +
            string.Join(Environment.NewLine + "  ", unrooted));
        return 1;
    }

    var bus = host.Services.GetRequiredService<IMessageBus>();
    var id = Guid.NewGuid();

    // GH-4811. Building the route runs the grouping accessor that Compile() closed over the Guid saga
    // identity, and Envelope.GroupId is the value it produced. Asserted rather than left implicit,
    // because an accessor that was never built produces no group id and no error -- the lane would boot
    // clean and prove nothing, the same vacuity the AotSaga.Advanced guard below exists to catch.
    var partitionId = Guid.NewGuid();
    var groupId = bus.PreviewSubscriptions(new StartAotSaga(partitionId)).Single().GroupId;
    if (groupId != partitionId.ToString())
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: inferred message grouping produced a GroupId of '{groupId}' instead of '{partitionId}'. The grouping accessor was either never built from the saga identity property or is reading the wrong one.");
        return 1;
    }

    // Start the saga, then advance it. Two messages rather than one so the lane covers the LOAD path as
    // well as the start path: loading is where ISagaStorage<TId, TSaga> — the variable type that made
    // de-genericizing this frame impossible, and rooting it necessary — actually gets used.
    await bus.InvokeAsync(new StartAotSaga(id));
    await bus.InvokeAsync(new AdvanceAotSaga(id));

    // The vacuity guard, and the whole reason this lane is worth having. Wolverine.AotSmoke.Http booted
    // clean in a native image having discovered ZERO endpoints before its guard was added; the
    // store-backed equivalent is a host that starts, finds no saga chain, invokes nothing, exits 0 and
    // tells us the rooting works when it was never tested.
    if (!AotSaga.Advanced)
    {
        await Console.Error.WriteLineAsync(
            "FAIL: the host booted and both messages were invoked, but the saga never handled AdvanceAotSaga. Either the saga chain was not discovered, or the saga was not loaded back out of the store.");
        return 1;
    }

    // GH-7093. The lamp comes into memory, leaves it, and comes back: OnActivated must have run before each of the
    // two handlers that needed what it rebuilds, and OnPassivating once in between. Sent, not invoked: InvokeAsync() runs
    // an actor's message inline, on a copy of its own
    var lampLog = host.Services.GetRequiredService<AotLampLog>();
    var lampId = Guid.NewGuid();
    await bus.SendAsync(new InstallAotLamp(lampId));
    await bus.SendAsync(new SwitchAotLamp(lampId));
    if (!await lampLog.ReachesAsync("switched 1 with a bulb"))
    {
        return await failedLamp("the first message", lampLog);
    }

    var passivation = await host.Services.GetRequiredService<IActorRegistry>()
        .PassivateAsync(ActorIdentity.UriFor("aot-lamp", lampId), CancellationToken.None);
    if (passivation.Outcome != ActorControlOutcome.Accepted || !await lampLog.ReachesAsync("passivating"))
    {
        return await failedLamp($"the passivation, which was {passivation.Outcome}", lampLog);
    }

    await bus.SendAsync(new SwitchAotLamp(lampId));
    if (!await lampLog.ReachesAsync("switched 2 with a bulb"))
    {
        return await failedLamp("the message after the passivation", lampLog);
    }

    // GH-7106. A reminder's message is written to and read from the reminder table as JSON, which reflection cannot do in
    // a native image
    await bus.SendAsync(new DimAotLampLater(lampId, "bedtime <22:00>", AotGlow.Low, AotGlow.Off));
    if (!await lampLog.ReachesAsync("dimmed to Low, then Off, for bedtime <22:00>"))
    {
        return await failedLamp("the reminder", lampLog);
    }

    string[] expected =
    [
        "activated", "switched 1 with a bulb", "passivating", "activated", "switched 2 with a bulb",
        "dimmed to Low, then Off, for bedtime <22:00>"
    ];
    if (!lampLog.Entries.SequenceEqual(expected))
    {
        return await failedLamp("the whole run", lampLog);
    }

    await host.StopAsync();

    Console.WriteLine("OK: Native AOT Sqlite-backed saga and actor smoke passed.");
    return 0;
}
catch (Exception e)
{
    await Console.Error.WriteLineAsync("FAIL: Native AOT saga smoke crashed:");
    await Console.Error.WriteLineAsync(e.ToString());
    return 1;
}
finally
{
    try
    {
        if (File.Exists(databasePath)) File.Delete(databasePath);
    }
    catch
    {
        // A leftover temp file is not worth failing the lane over.
    }
}

static async Task<int> failedLamp(string stage, AotLampLog log)
{
    await Console.Error.WriteLineAsync(
        $"FAIL: the actor's lifecycle methods and handlers did not run as expected at {stage}. They ran: {(log.Entries.Length == 0 ? "nothing" : string.Join(", ", log.Entries))}.");
    return 1;
}

// Names of enums in messages, which a stored reminder does not take over
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(AotSaga))]
[JsonSerializable(typeof(AotLamp))]
[JsonSerializable(typeof(InstallAotLamp))]
[JsonSerializable(typeof(SwitchAotLamp))]
[JsonSerializable(typeof(DimAotLampLater))]
[JsonSerializable(typeof(DimAotLamp))]
// GH-7093. An actor slot can receive any message the application handles, so the saga's messages too
[JsonSerializable(typeof(StartAotSaga))]
[JsonSerializable(typeof(AdvanceAotSaga))]
internal partial class AotSagaJsonContext : JsonSerializerContext;

public record StartAotSaga(Guid Id);

public record AdvanceAotSaga(Guid Id);

/// <summary>
///     The reason this lane exists. <c>SagaPersistenceChainPolicy</c> closes
///     <c>EnrollAndFetchSagaStorageFrame&lt;Guid, AotSaga&gt;</c> over this type during POLICY
///     application, which runs at startup under <see cref="TypeLoadMode.Static" /> with the generated code
///     already compiled in. Nothing names that instantiation statically, so it survives only because the
///     frame contributes its own root through <c>IAotRootSource</c> (GH-4765 / #4801).
/// </summary>
public class AotSaga : Saga
{
    /// <summary>
    ///     Static, because the assertion has to survive the saga instance being persisted and reloaded —
    ///     and because what is being proven is that the handler RAN, not what the row contains.
    /// </summary>
    public static bool Advanced;

    public Guid Id { get; set; }

    public static AotSaga Start(StartAotSaga command)
    {
        return new AotSaga { Id = command.Id };
    }

    public void Handle(AdvanceAotSaga command)
    {
        Advanced = true;
    }
}

public record InstallAotLamp(Guid Id);

public record SwitchAotLamp(Guid Id);

public enum AotGlow
{
    Off,
    Low
}

public record DimAotLampLater(Guid Id, string Why, AotGlow To, AotGlow? Then);

/// <summary>GH-7106. The message of the lamp's reminder</summary>
public record DimAotLamp(Guid Id, string Why, AotGlow To, AotGlow? Then);

/// <summary>What the lamp's lifecycle methods and handlers did, in order</summary>
public class AotLampLog
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

    public string[] Entries => _entries.ToArray();

    public void Note(string what) => _entries.Enqueue(what);

    public async Task<bool> ReachesAsync(string entry)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (!Entries.Contains(entry))
        {
            if (DateTimeOffset.UtcNow > deadline) return false;
            await Task.Delay(50.Milliseconds());
        }

        return true;
    }
}

/// <summary>
///     GH-7093. An actor whose lifecycle methods take a service and rebuild a member that is not saved. In a native image
///     both the methods and the generated code that calls them survive only through the emitted roots
/// </summary>
[Actor("aot-lamp")]
public class AotLamp : Actor
{
    private string? _bulb;

    public Guid Id { get; set; }

    public int Switched { get; set; }

    public static AotLamp Start(InstallAotLamp command) => new() { Id = command.Id };

    public async Task OnActivatedAsync(AotLampLog log, CancellationToken cancellation)
    {
        await Task.Delay(1.Milliseconds(), cancellation);
        _bulb = "a bulb";
        log.Note("activated");
    }

    public void OnPassivating(AotLampLog log) => log.Note("passivating");

    public void Handle(SwitchAotLamp command, AotLampLog log)
    {
        Switched++;
        log.Note($"switched {Switched} with {_bulb ?? "nothing"}");
    }

    public void Handle(DimAotLampLater command, TimeProvider time) =>
        ScheduleReminder("dim", new DimAotLamp(command.Id, command.Why, command.To, command.Then), time.GetUtcNow().AddMilliseconds(500));

    public void Handle(DimAotLamp command, AotLampLog log) => log.Note($"dimmed to {command.To}, then {command.Then}, for {command.Why}");
}
