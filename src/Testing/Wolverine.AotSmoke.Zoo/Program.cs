// GH-4810. The shape zoo for the startup close census -- see the csproj header. A JIT-only, TypeLoadMode.Static
// host that carries every shape no native lane has, so the census (build/StartupCloseCensus.cs) sees the
// reflective closes each one performs at startup. Exit 0 only when every shape actually ran: a host that boots
// and skips a shape would hand the census an empty trace for it, and an empty trace passes.
//
// `codegen write` refreshes the committed pre-gen under Internal/Generated/ -- run it from THIS directory.
using Fisher;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Events.Projections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Fisher;
using Wolverine.Persistence.Sagas;
using Wolverine.Sqlite;

var isCli = args.Length > 0 && args[0] is "codegen" or "describe" or "help" or "?";

// Fresh files per run, for the reason the Saga smoke spells out: rows left behind by a previous run could let
// the assertions below pass on stale data.
var folder = Path.Combine(Path.GetTempPath(), $"wolverine_aot_zoo_{Guid.NewGuid():n}");
Directory.CreateDirectory(folder);
string connectionTo(string name) => $"Data Source={Path.Combine(folder, name + ".db")}";

var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    opts.ServiceName = "aot-zoo-smoke";

    // Solo: SQLite files take one writer each, and a smoke has no business electing a leader.
    opts.Durability.Mode = DurabilityMode.Solo;

    // A multi-tenanted message store is what Wolverine-managed EF Core multi-tenancy builds on: each tenant's
    // DbContext gets that tenant's connection string from it.
    opts.PersistMessagesWithSqlite(connectionTo("main"))
        .RegisterStaticTenants(tenants =>
        {
            tenants.Register("red", connectionTo("red"));
            tenants.Register("blue", connectionTo("blue"));
        });

    // Shape: an EF Core DbContext with Wolverine-managed multi-tenancy. EFCorePersistenceFrameProvider closes
    // CreateTenantedDbContext<T> over it while the transactional policy is applied (GH-4803).
    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ZooDbContext>(
        (dbContext, connectionString, _) => dbContext.UseSqlite(connectionString.Value));

    // Shape: an [AggregateHandler] (decider) chain. Event sourcing needs an event store, and an ANCILLARY Fisher
    // store is the one that coexists with the tenanted SQLite message store above.
    opts.Services.AddFisherStore<IZooEventStore>(fisher =>
        {
            fisher.Connection(connectionTo("events"));
            fisher.AutoCreateSchemaObjects = AutoCreate.All;
            fisher.Projections.Snapshot<ZooAccount>(SnapshotLifecycle.Inline);
        })
        .ApplyAllDatabaseChangesOnStartup()
        .IntegrateWithWolverine();

    // Registered AFTER the Fisher store on purpose: see ZooSagasStayLightweight.
    opts.Services.AddSingleton<IWolverineExtension, ZooSagasStayLightweight>();

    opts.Policies.AutoApplyTransactions();

    opts.Discovery.DisableConventionalDiscovery()
        .IncludeType(typeof(ZooAccountHandler))
        .IncludeType(typeof(ZooItemHandler))
        .IncludeType(typeof(ZooIntSaga))
        .IncludeType(typeof(ZooLongSaga))
        .IncludeType(typeof(ZooStringSaga))
        .IncludeType(typeof(ZooValueHandler))
        .IncludeType(typeof(ZooStreamHandler));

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

    // ── Value-type returns (GH-4848's shape, and a user struct). Not int or long: handler discovery has
    // always excluded a method returning a primitive ("Returns a primitive type"), so decimal stands in. ──
    if (await bus.InvokeAsync<decimal>(new ZooDecimalQuery(21m)) != 42m) return fail("the decimal-returning handler");

    var guid = Guid.NewGuid();
    if (await bus.InvokeAsync<Guid>(new ZooGuidQuery(guid)) != guid) return fail("the Guid-returning handler");

    if (await bus.InvokeAsync<ZooPoint>(new ZooPointQuery(3, 4)) != new ZooPoint(3, 4))
        return fail("the struct-returning handler");

    // ── IAsyncEnumerable<T> return: every yielded message cascades and is handled ──
    await bus.InvokeAsync(new ZooStream(5));
    if (!await eventually(() => ZooStreamHandler.Received == 5))
        return fail($"the IAsyncEnumerable<T> handler (cascaded {ZooStreamHandler.Received} of 5)");

    // ── Lightweight sagas keyed by int, long and string ──
    await bus.InvokeAsync(new StartZooIntSaga(7));
    await bus.InvokeAsync(new AdvanceZooIntSaga(7));
    await bus.InvokeAsync(new StartZooLongSaga(7_000_000_000L));
    await bus.InvokeAsync(new AdvanceZooLongSaga(7_000_000_000L));
    await bus.InvokeAsync(new StartZooStringSaga("seven"));
    await bus.InvokeAsync(new AdvanceZooStringSaga("seven"));
    if (!ZooIntSaga.Advanced || !ZooLongSaga.Advanced || !ZooStringSaga.Advanced)
    {
        return fail(
            $"the sagas (int {ZooIntSaga.Advanced}, long {ZooLongSaga.Advanced}, string {ZooStringSaga.Advanced} advanced)");
    }

    // ── EF Core with Wolverine-managed multi-tenancy: each tenant writes to its own file ──
    await bus.InvokeForTenantAsync("red", new AddZooItem(Guid.NewGuid(), "red one"));
    await bus.InvokeForTenantAsync("red", new AddZooItem(Guid.NewGuid(), "red two"));
    await bus.InvokeForTenantAsync("blue", new AddZooItem(Guid.NewGuid(), "blue one"));
    var red = await bus.InvokeForTenantAsync<int>("red", new CountZooItems());
    var blue = await bus.InvokeForTenantAsync<int>("blue", new CountZooItems());
    if (red != 2 || blue != 1) return fail($"the multi-tenanted DbContext (red {red}, expected 2; blue {blue}, expected 1)");

    // ── [AggregateHandler] on the ancillary Fisher store ──
    var accountId = Guid.NewGuid();
    var store = host.Services.GetRequiredService<IZooEventStore>();
    await using (var session = store.LightweightSession())
    {
        session.Events.StartStream<ZooAccount>(accountId, new ZooAccountOpened());
        await session.SaveChangesAsync();
    }

    await bus.InvokeAsync(new ZooDeposit(accountId, 12.5m));
    await using (var session = store.LightweightSession())
    {
        var account = await session.LoadAsync<ZooAccount>(accountId);
        if (account?.Balance != 12.5m) return fail($"the [AggregateHandler] chain (balance {account?.Balance})");
    }

    await host.StopAsync();
    Console.WriteLine("OK: AOT shape zoo smoke passed (value-type and IAsyncEnumerable returns, int/long/string sagas, multi-tenanted EF Core, [AggregateHandler]).");
    return 0;
}
catch (Exception e)
{
    await Console.Error.WriteLineAsync("FAIL: AOT shape zoo smoke crashed:");
    await Console.Error.WriteLineAsync(e.ToString());
    return 1;
}
finally
{
    try
    {
        Directory.Delete(folder, true);
    }
    catch
    {
        // A leftover temp folder is not worth failing the smoke over.
    }
}

static int fail(string shape)
{
    Console.Error.WriteLine($"FAIL: the host booted, but {shape} did not do what it was asked.");
    return 1;
}

static async Task<bool> eventually(Func<bool> condition)
{
    for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(100);
    return condition();
}

/// <summary>
///     Keeps the sagas on the lightweight SQLite saga storage of the main message store, which is the shape this
///     smoke exists to carry. An ancillary Fisher store inserts <c>FisherPersistenceFrameProvider</c> FIRST among
///     the persistence strategies, and its <c>CanPersist</c> claims every type, so without this every saga here
///     is routed to a main Fisher store that does not exist and <c>codegen write</c> fails with an unresolvable
///     <c>OutboxedSessionFactory</c>. Remove this once GH-6476 is fixed.
/// </summary>
public class ZooSagasStayLightweight : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        var providers = options.CodeGeneration.PersistenceProviders();
        providers.RemoveAll(x => x is LightweightSagaPersistenceFrameProvider);
        providers.Insert(0, new LightweightSagaPersistenceFrameProvider());
    }
}

// ── Value-type returns ──
public record ZooDecimalQuery(decimal Value);
public record ZooGuidQuery(Guid Id);
public record ZooPointQuery(int X, int Y);
public readonly record struct ZooPoint(int X, int Y);

public static class ZooValueHandler
{
    public static decimal Handle(ZooDecimalQuery query) => query.Value * 2;
    public static Guid Handle(ZooGuidQuery query) => query.Id;
    public static ZooPoint Handle(ZooPointQuery query) => new(query.X, query.Y);
}

// ── IAsyncEnumerable<T> return ──
public record ZooStream(int Count);
public record ZooStreamed(int Index);

public static class ZooStreamHandler
{
    public static int Received;

    public static async IAsyncEnumerable<ZooStreamed> Handle(ZooStream command)
    {
        for (var i = 0; i < command.Count; i++)
        {
            await Task.Yield();
            yield return new ZooStreamed(i);
        }
    }

    public static void Handle(ZooStreamed message) => Interlocked.Increment(ref Received);
}

// ── Sagas keyed by int, long and string ──
public record StartZooIntSaga(int Id);
public record AdvanceZooIntSaga(int Id);

public class ZooIntSaga : Saga
{
    public static bool Advanced;
    public int Id { get; set; }
    public static ZooIntSaga Start(StartZooIntSaga command) => new() { Id = command.Id };
    public void Handle(AdvanceZooIntSaga command) => Advanced = true;
}

public record StartZooLongSaga(long Id);
public record AdvanceZooLongSaga(long Id);

public class ZooLongSaga : Saga
{
    public static bool Advanced;
    public long Id { get; set; }
    public static ZooLongSaga Start(StartZooLongSaga command) => new() { Id = command.Id };
    public void Handle(AdvanceZooLongSaga command) => Advanced = true;
}

public record StartZooStringSaga(string Id);
public record AdvanceZooStringSaga(string Id);

public class ZooStringSaga : Saga
{
    public static bool Advanced;
    public string Id { get; set; } = "";
    public static ZooStringSaga Start(StartZooStringSaga command) => new() { Id = command.Id };
    public void Handle(AdvanceZooStringSaga command) => Advanced = true;
}

// ── EF Core with Wolverine-managed multi-tenancy ──
public class ZooItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class ZooDbContext(DbContextOptions<ZooDbContext> options) : DbContext(options)
{
    public DbSet<ZooItem> Items => Set<ZooItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ZooItem>(item =>
        {
            item.ToTable("zoo_items");
            item.HasKey(x => x.Id);
        });
    }
}

public record AddZooItem(Guid Id, string Name);
public record CountZooItems;

public static class ZooItemHandler
{
    // The table is created here rather than by a migration: each tenant's file is created by Wolverine's own
    // message store, and the smoke only needs one table in each.
    private const string CreateTable =
        "CREATE TABLE IF NOT EXISTS zoo_items (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL)";

    public static async Task Handle(AddZooItem command, ZooDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(CreateTable);
        db.Items.Add(new ZooItem { Id = command.Id, Name = command.Name });
    }

    public static async Task<int> Handle(CountZooItems query, ZooDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(CreateTable);
        return await db.Items.CountAsync();
    }
}

// ── [AggregateHandler] on an ancillary Fisher store ──
public interface IZooEventStore : IDocumentStore;

public record ZooAccountOpened;
public record ZooDeposited(decimal Amount);
public record ZooDeposit(Guid ZooAccountId, decimal Amount);

public class ZooAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public void Apply(ZooAccountOpened opened)
    {
    }

    public void Apply(ZooDeposited deposited) => Balance += deposited.Amount;
}

[AggregateHandler]
[FisherStore(typeof(IZooEventStore))]
public static class ZooAccountHandler
{
    public static ZooDeposited Handle(ZooDeposit command, ZooAccount account) => new(command.Amount);
}
