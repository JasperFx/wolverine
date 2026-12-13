// AOT smoke test #7 (GH-4825) — see the csproj header for the full story. The FISHER twin of
// Wolverine.AotSmoke.Marten: the same three endpoint and handler shapes, against a SQLite file instead of
// a Postgres server. Exit 0 only when both endpoints answer, the stream was really started, and the
// handler's side effect really ran.
//
// `codegen write` refreshes the committed pre-gen under Internal/Generated/ — run it under plain
// `dotnet run` from THIS directory, never from the native binary.
using System.Net;
using System.Text.Json.Serialization;
using Fisher;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Http.HttpResults;
using Weasel.Core;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Http;

var isCli = args.Length > 0 && args[0] is "codegen" or "describe" or "help" or "?";

// A fresh file per run, for the reason Wolverine.AotSmoke.Saga spells out: a database left behind by a
// previous run could let the assertions below pass on stale rows.
var databasePath = Path.Combine(Path.GetTempPath(), $"wolverine_aot_fisher_{Guid.NewGuid():n}.db");

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, AotFisherJsonContext.Default));

builder.Services.AddFisher(opts =>
    {
        opts.Connection($"Data Source={databasePath}");
        opts.AutoCreateSchemaObjects = AutoCreate.All;

        // Reflection-based serialization is off in a native image, so the store needs a
        // source-generated resolver -- the GH-4805 lesson from the saga lane, through the document and
        // event serializer rather than the saga one.
        opts.ConfigureSerialization(configure: o =>
            o.TypeInfoResolverChain.Insert(0, AotFisherJsonContext.Default));

        // Fisher, not Wolverine: StorageFeatures closes a mapping builder over the document type with
        // CloseAndBuildAs, so a type whose mapping is first demanded at RUNTIME is missing native code.
        // Registering it here makes ILC generate the instantiation. Same note as the Marten lane.
        opts.Schema.For<AotFisherPing>();
    })
    .ApplyAllDatabaseChangesOnStartup()
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.ServiceName = "aot-fisher-smoke";

    // Solo: one SQLite file takes one writer, and Fisher refuses HotCold anyway.
    opts.Durability.Mode = DurabilityMode.Solo;

    opts.Discovery.DisableConventionalDiscovery()
        .IncludeType(typeof(AotFisherHandler))
        .IncludeType(typeof(AotFisherMarkerHandler))
        .IncludeType(typeof(AotFisherLookupHandler))
        .IncludeType(typeof(AotFisherAccountHandler));

    opts.Policies.AutoApplyTransactions();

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

builder.Services.AddWolverineHttp();
builder.WebHost.UseUrls("http://127.0.0.1:0");

var app = builder.Build();

// Before the CLI branch, so `codegen write` sees the endpoints.
app.MapWolverineEndpoints();

if (isCli)
{
    return await app.RunJasperFxCommands(args);
}

try
{
    await app.StartAsync();

    // GH-4810. Every type the generated registries root has to have survived ILC. RootedTypes() names them with
    // typeof tokens in a method this line calls BY NAME, so it stays alive without reflection -- the roots type
    // itself is invisible to reflection in a native image -- and a root that was emitted but never generated
    // (a [DynamicDependency] over a value-type instantiation, GH-4805) fails here instead of in production.
    var rooted = new Internal.Generated.WolverineHandlers.GeneratedHandlerRegistry().RootedTypes()
        .Concat(new Internal.Generated.WolverineHandlers.GeneratedHttpEndpointRegistry().RootedTypes())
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

    var address = app.Urls.FirstOrDefault();
    if (address == null)
    {
        await Console.Error.WriteLineAsync("FAIL: the host booted but reported no server address.");
        return 1;
    }

    using var client = new HttpClient();

    var id = Guid.NewGuid();
    var started = await client.PostAsync($"{address}/aot/orders/{id}", content: null);
    if (started.StatusCode != HttpStatusCode.Created)
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: the IStartStream endpoint answered {(int)started.StatusCode}, expected 201.");
        return 1;
    }

    var ok = await client.GetAsync($"{address}/aot/pings/{id}");
    if (ok.StatusCode != HttpStatusCode.OK)
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: the Results<Ok<T>, ProblemHttpResult> endpoint answered {(int)ok.StatusCode}, expected 200.");
        return 1;
    }

    var recorded = Guid.NewGuid();
    await app.Services.GetRequiredService<IMessageBus>().InvokeAsync(new RecordAotFisherPing(recorded));

    // GH-4840. The member-less marker interface, through ILC: see AotFisherMarkerHandler.
    var marked = Guid.NewGuid();
    await app.Services.GetRequiredService<IMessageBus>().InvokeAsync(new RecordAotFisherMarker(marked));

    // GH-4848. Request/reply returning a VALUE TYPE. The host has already proved the half that matters by
    // starting at all -- PrepopulateRoutingCache walked System.Guid as a published type and built its
    // router -- so this is the vacuity guard: the value really comes back through the handler.
    var lookedUp = await app.Services.GetRequiredService<IMessageBus>()
        .InvokeAsync<Guid>(new LookUpAotFisherPing(recorded));
    if (lookedUp != recorded)
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: the Guid-returning handler answered {lookedUp}, expected {recorded}.");
        return 1;
    }

    // GH-6478. An [AggregateHandler] (decider) chain over a REFERENCE-TYPE command. The host has already proved
    // the half that matters by starting at all: applying the attribute used to close JasperFx's
    // AggregateVersioning<TCommand> with CloseAndBuildAs, whose constructor ILC trims, so this host died in
    // WolverineRuntime.StartAsync with a MissingMethodException. The deposit is the vacuity guard: the chain
    // really loads the stream, runs the decider and appends what it returned.
    var accountId = Guid.NewGuid();
    await using (var session = app.Services.GetRequiredService<IDocumentStore>().LightweightSession())
    {
        session.Events.StartStream<AotFisherAccount>(accountId, new AotFisherDeposited(10m));
        await session.SaveChangesAsync();
    }

    await app.Services.GetRequiredService<IMessageBus>().InvokeAsync(new AotFisherDeposit(accountId, 5m));

    // Vacuity guard: a 201 only proves the endpoint ran. The side effects must actually have run -- the
    // Http lane booted clean having discovered ZERO endpoints before its own guard was added.
    await using (var session = app.Services.GetRequiredService<IDocumentStore>().LightweightSession())
    {
        var events = await session.Events.FetchStreamAsync(id);
        if (events.Count != 1)
        {
            await Console.Error.WriteLineAsync(
                $"FAIL: expected the endpoint's IStartStream to append 1 event, found {events.Count}.");
            return 1;
        }

        var deposits = await session.Events.FetchStreamAsync(accountId);
        if (deposits.Count != 2)
        {
            await Console.Error.WriteLineAsync(
                $"FAIL: expected the [AggregateHandler] chain to append a second event to the account stream, found {deposits.Count} event(s).");
            return 1;
        }

        if (await session.LoadAsync<AotFisherPing>(recorded) == null)
        {
            await Console.Error.WriteLineAsync(
                "FAIL: the handler returned an IFisherOp but no AotFisherPing document was stored.");
            return 1;
        }

        if (await session.LoadAsync<AotFisherPing>(marked) == null)
        {
            await Console.Error.WriteLineAsync(
                "FAIL: the handler returned a member-less IAotFisherMarkerOp but no AotFisherPing document was stored.");
            return 1;
        }
    }

    await app.StopAsync();

    Console.WriteLine(
        "OK: Native AOT Fisher HTTP boot + IStartStream + Results<Ok<T>, ProblemHttpResult> + handler IFisherOp + member-less marker side effect + Guid-returning handler + [AggregateHandler] decider smoke passed.");
    return 0;
}
catch (Exception e)
{
    await Console.Error.WriteLineAsync("FAIL: Native AOT Fisher HTTP smoke crashed:");
    await Console.Error.WriteLineAsync(e.ToString());
    return 1;
}
finally
{
    foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(databasePath)!,
                 Path.GetFileName(databasePath) + "*"))
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // A leftover temp file is not worth failing the lane over. SQLite's WAL and shm siblings are
            // why this globs rather than deleting one name.
        }
    }
}

public record AotFisherOrderPlaced(Guid Id);

public class AotFisherOrder
{
    public Guid Id { get; set; }
}

public record AotFisherPing(Guid Id);

public record RecordAotFisherPing(Guid Id);

public static class AotFisherHandler
{
    // Returns the IFisherOp INTERFACE, not the concrete op: the variable type is what
    // SideEffectPolicy.findMethod reflects over, and an interface is the shape whose Execute metadata the
    // trimmer drops.
    public static IFisherOp Handle(RecordAotFisherPing command)
    {
        return FisherOps.Store(new AotFisherPing(command.Id));
    }
}

public record RecordAotFisherMarker(Guid Id);

/// <summary>
///     GH-4840. A side-effect interface that declares NOTHING of its own -- the shape CoreTests'
///     aot_roots_for_side_effects fixture has always had, and which no native image had ever been published
///     with. The rooting block names it with DynamicallyAccessedMemberTypes.All, and the open question was
///     whether ILC rejects a root that resolves no members (IL2037). This lane is the measurement: the
///     publish is held to TreatWarningsAsErrors, so an IL2037 here fails the lane rather than printing.
/// </summary>
public interface IAotFisherMarkerOp : IFisherOp;

public class AotFisherMarkerStore(AotFisherPing ping) : IAotFisherMarkerOp
{
    public void Execute(IDocumentSession session)
    {
        session.Store(ping);
    }
}

public static class AotFisherMarkerHandler
{
    // Returns the member-less marker. SideEffectPolicy.findMethod finds nothing declared on it and walks
    // its interfaces to IFisherOp, which is where Execute lives.
    public static IAotFisherMarkerOp Handle(RecordAotFisherMarker command)
    {
        return new AotFisherMarkerStore(new AotFisherPing(command.Id));
    }
}

public record LookUpAotFisherPing(Guid Id);

/// <summary>
///     GH-4848. A handler returning a VALUE TYPE. PublishedTypes() lists the return type, so
///     PrepopulateRoutingCache builds a router for System.Guid at startup; until the routers were
///     de-genericized that was a reflective close of EmptyMessageRouter&lt;Guid&gt;, which no root can reach in
///     a native image, and this host died before serving anything. Measured on this lane before the fix.
/// </summary>
public static class AotFisherLookupHandler
{
    public static Guid Handle(LookUpAotFisherPing query)
    {
        return query.Id;
    }
}

public record AotFisherDeposited(decimal Amount);

/// <summary>
///     GH-6478. A reference-type command for the [AggregateHandler] chain below. Its aggregate id is found by the
///     {AggregateName}Id convention, and it has no version member, which is the ordinary shape.
/// </summary>
public record AotFisherDeposit(Guid AotFisherAccountId, decimal Amount);

public class AotFisherAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public void Apply(AotFisherDeposited e) => Balance += e.Amount;
}

/// <summary>
///     GH-6478. The decider workflow. Applying [AggregateHandler] looks for the command's version member while the
///     chain is configured, which happens at startup under TypeLoadMode.Static whether or not the code is
///     pre-generated. That lookup used to construct AggregateVersioning&lt;AotFisherDeposit&gt; reflectively.
/// </summary>
[AggregateHandler]
public static class AotFisherAccountHandler
{
    public static AotFisherDeposited Handle(AotFisherDeposit command, AotFisherAccount account)
    {
        return new AotFisherDeposited(command.Amount);
    }
}

public static class AotFisherEndpoints
{
    // (IResult, IStartStream?) from an HTTP endpoint -- the shape that threw
    // InvalidSideEffectException in a native image before GH-4825.
    [WolverinePost("/aot/orders/{id}")]
    public static (IResult, IStartStream?) PlaceOrder(Guid id)
    {
        return (Results.Created($"/aot/orders/{id}", null),
            FisherOps.StartStream<AotFisherOrder>(id, new AotFisherOrderPlaced(id)));
    }

    // IEndpointMetadataProvider return type: HttpChain closes its own Applier<T> over this.
    [WolverineGet("/aot/pings/{id}")]
    public static Results<Ok<AotFisherPing>, ProblemHttpResult> Ping(Guid id)
    {
        return id == Guid.Empty ? TypedResults.Problem("empty id") : TypedResults.Ok(new AotFisherPing(id));
    }
}

[JsonSerializable(typeof(AotFisherOrderPlaced))]
[JsonSerializable(typeof(AotFisherPing))]
[JsonSerializable(typeof(AotFisherOrder))]
[JsonSerializable(typeof(AotFisherDeposited))]
[JsonSerializable(typeof(AotFisherAccount))]
internal partial class AotFisherJsonContext : JsonSerializerContext;
