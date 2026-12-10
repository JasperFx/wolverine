using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.EfCore;

// GH-6355. Actors stored through EF Core, in the DbContext's own transaction: a stepped import commits each chunk's
// rows, its cursor, the next step and its reminders together, the mapped concurrency token fences a stale copy, and a
// slot loads its EF Core actors when it starts
public abstract class efcore_actors_6355<TBackend> : IAsyncLifetime where TBackend : IEfCoreActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("efcore_actors_6355");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        EfImportActor.Reset();
        EfTallyActor.Reset();
        EfBeaconActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<EfImportActor>()
                    .IncludeType<EfTallyActor>()
                    .IncludeType<EfBeaconActor>();

                Backend.PersistMessages(opts, Schema);

                #region sample_efcore_actor_storage

                // The actors are mapped in this DbContext, and saved in its transaction together with whatever else
                // the handler changed through it, the messages it sends and its reminders
                opts.Services.AddDbContextWithWolverineIntegration<ActorWorkDbContext>(x => Backend.UseDatabase(x), Schema);

                opts.UseEntityFrameworkCoreTransactions();

                #endregion

                opts.Services.ConfigureDbContext<ActorWorkDbContext>(x => x.AddInterceptors(new CommitProbe(Schema)));

                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Services.AddResourceSetupOnStartup();

                // A step that fails is retried from the state its last commit saved
                opts.OnException<ImportInterruptedException>().RetryOnce();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "efcore", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private async Task<T> readAsync<T>(Func<ActorWorkDbContext, Task<T>> read)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ActorWorkDbContext>();
        return await read(db);
    }

    private ActorSlot slotOf(string identity)
    {
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
    }

    [Fact]
    public async Task a_stepped_import_commits_each_chunk_with_its_cursor_and_applies_every_chunk_once()
    {
        var id = Guid.NewGuid();

        // Chunk 3's transaction dies after every write was sent and before the commit: the chunk's rows, the cursor and
        // the next step all go with it, and the retry starts from the cursor chunk 2 committed
        EfImportActor.CrashBeforeCommitting[id] = 3;

        await _host.MessageBus().SendAsync(new StartEfImport(id, Chunks: 6, RowsPerChunk: 4));
        await Poll.UntilAsync(
            async () => (await readAsync(db => db.Imports.SingleOrDefaultAsync(x => x.Id == id)))?.Done == true,
            60.Seconds());

        // Chunk 3 was committed twice, and the first one never happened
        EfImportActor.CommitsAttempted.Where(x => x.Id == id).Select(x => x.Chunk).ToArray()
            .ShouldBe([0, 1, 2, 3, 3, 4, 5]);

        // Each row's key is (ImportId, Chunk, Line), so a chunk applied twice could not have committed at all
        var rows = await readAsync(db => db.ImportedRows.Where(x => x.ImportId == id)
            .OrderBy(x => x.Chunk).ThenBy(x => x.Line).ToListAsync());
        rows.Count.ShouldBe(24);
        rows.Select(x => x.Chunk).Distinct().ShouldBe([0, 1, 2, 3, 4, 5]);

        var import = await readAsync(db => db.Imports.SingleAsync(x => x.Id == id));
        import.Cursor.ShouldBe(6);
        import.Done.ShouldBeTrue();
    }

    [Fact]
    public async Task the_copy_is_kept_in_memory_and_saved_on_every_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartEfTally(id));
        for (var i = 0; i < 4; i++) await sendAsync(new AddToEfTally(id, 1));

        // After the first, every message ran against the same copy, kept in memory
        EfTallyActor.Instances[id].Skip(1).Distinct().Count().ShouldBe(1);

        var stored = await readAsync(db => db.Tallies.SingleAsync(x => x.Id == id));
        stored.Total.ShouldBe(4);
        stored.Version.ShouldBe(4);
    }

    [Fact]
    public async Task a_stale_copy_fails_the_concurrency_check_and_the_actor_reloads()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartEfTally(id));
        await sendAsync(new AddToEfTally(id, 1));

        // Written outside the actor's mailbox: the slot's copy is now one version behind
        await _host.MessageBus().InvokeAsync(new AddToEfTally(id, 10), TestContext.Current.CancellationToken);
        (await readAsync(db => db.Tallies.SingleAsync(x => x.Id == id))).Total.ShouldBe(11);

        await sendAsync(new AddToEfTally(id, 100));

        // The stale copy's save was refused, the copy was thrown away, and the retry ran against a fresh load
        EfTallyActor.Amounts[id].ShouldBe([1, 10, 100, 100]);

        var stored = await readAsync(db => db.Tallies.SingleAsync(x => x.Id == id));
        stored.Total.ShouldBe(111);
        stored.Version.ShouldBe(3);
    }

    [Fact]
    public async Task a_slot_loads_its_ef_core_actors_when_it_starts()
    {
        var id = Guid.NewGuid();
        var identity = $"actor://ef-tally/{id}";
        await sendAsync(new StartEfTally(id));
        await sendAsync(new AddToEfTally(id, 1));

        // What the slot's exclusive listener agent does when the slot moves away and back
        var slot = slotOf(identity);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // Loaded before any message reached it
        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();

        // And the loaded copy carries the stored version, so the next message saves without a conflict or a retry
        await sendAsync(new AddToEfTally(id, 2));
        EfTallyActor.Amounts[id].ShouldBe([1, 2]);

        var stored = await readAsync(db => db.Tallies.SingleAsync(x => x.Id == id));
        stored.Total.ShouldBe(3);
        stored.Version.ShouldBe(2);
    }

    [Fact]
    public async Task reminders_commit_in_the_actors_own_transaction()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://ef-beacon/{id}");

        await sendAsync(new StartEfBeacon(id));

        // Looked up on the transaction that saved the new actor, just before it committed: the declared reminder was
        // already there
        CommitProbe.RemindersSeenBeforeCommit[actor.ToString()].ShouldBe(1);

        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var before = (await registry.RemindersAsync(actor, TestContext.Current.CancellationToken)).Single();

        await Poll.UntilAsync(() => EfBeaconActor.Counts.GetValueOrDefault(id) >= 2, 20.Seconds());

        // The handler counts before its transaction commits, so wait for the second pulse to be stored rather than a
        // fixed time, which a loaded machine can outrun
        await Poll.UntilAsync(async () => (await readAsync(db => db.Beacons.SingleAsync(x => x.Id == id))).Pulses >= 2,
            20.Seconds());

        var after = (await registry.RemindersAsync(actor, TestContext.Current.CancellationToken)).Single();
        after.NextDue.ShouldBeGreaterThan(before.NextDue);
    }
}

#region sample_efcore_actor_dbcontext

public class ActorWorkDbContext : DbContext
{
    public ActorWorkDbContext(DbContextOptions<ActorWorkDbContext> options) : base(options)
    {
    }

    public DbSet<EfImportActor> Imports => Set<EfImportActor>();
    public DbSet<ImportedRow> ImportedRows => Set<ImportedRow>();
    public DbSet<EfTallyActor> Tallies => Set<EfTallyActor>();
    public DbSet<EfBeaconActor> Beacons => Set<EfBeaconActor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actors");

        modelBuilder.Entity<EfImportActor>(map =>
        {
            map.ToTable("imports");
            map.HasKey(x => x.Id);

            // Required for an actor: EF Core checks the version this copy was read at on every update, so a stale copy
            // of the actor can never overwrite a newer one. Wolverine increments Version whenever the actor changes
            map.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<ImportedRow>(map =>
        {
            map.ToTable("imported_rows");
            map.HasKey(x => new { x.ImportId, x.Chunk, x.Line });
        });

        modelBuilder.Entity<EfTallyActor>(map =>
        {
            map.ToTable("tallies");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<EfBeaconActor>(map =>
        {
            map.ToTable("beacons");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

#endregion

#region sample_efcore_stepped_import_actor

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("ef-import")]
public partial class EfImportActor : Actor
{
    public Guid Id { get; set; }
    public int Chunks { get; set; }
    public int RowsPerChunk { get; set; }

    // The next chunk to import, saved in the same transaction as the rows of the chunk before it
    public int Cursor { get; set; }
    public bool Done { get; set; }

    public static (EfImportActor, ImportEfChunk) Start(StartEfImport command) =>
        (new EfImportActor { Id = command.Id, Chunks = command.Chunks, RowsPerChunk = command.RowsPerChunk },
            new ImportEfChunk(command.Id));

    // One chunk per message. The chunk's rows, the cursor, and the next step all commit in the DbContext's transaction,
    // or none of them does: a crash anywhere in a step leaves the import where the last step left it, and the retry
    // imports the same chunk again from scratch
    public ImportEfChunk? Handle(ImportEfChunk step, ActorWorkDbContext db)
    {
        for (var line = 0; line < RowsPerChunk; line++)
        {
            db.ImportedRows.Add(new ImportedRow { ImportId = Id, Chunk = Cursor, Line = line });
        }

        Cursor++;
        if (Cursor < Chunks) return new ImportEfChunk(Id);

        Done = true;
        return null;
    }
}

#endregion

public partial class EfImportActor
{
    // Every commit of a chunk that was attempted, and the chunks whose commit a test wants to crash, see CommitProbe
    public static readonly ConcurrentQueue<(Guid Id, int Chunk)> CommitsAttempted = new();
    public static readonly ConcurrentDictionary<Guid, int> CrashBeforeCommitting = new();

    public static void Reset()
    {
        CommitsAttempted.Clear();
        CrashBeforeCommitting.Clear();
    }
}

public class ImportedRow
{
    public Guid ImportId { get; set; }
    public int Chunk { get; set; }
    public int Line { get; set; }
}

public record StartEfImport(Guid Id, int Chunks, int RowsPerChunk);

public record ImportEfChunk(Guid Id);

public class ImportInterruptedException() : Exception("The import's transaction was interrupted before it committed");

[WolverineIgnore]
[Actor("ef-tally")]
public class EfTallyActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, List<int>> Instances = new();
    public static readonly ConcurrentDictionary<Guid, List<int>> Amounts = new();

    public static void Reset()
    {
        Instances.Clear();
        Amounts.Clear();
    }

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static EfTallyActor Start(StartEfTally command) => new() { Id = command.Id };

    public void Handle(AddToEfTally command)
    {
        Total += command.Amount;
        Instances.GetOrAdd(Id, _ => new List<int>()).Add(RuntimeHelpers.GetHashCode(this));
        Amounts.GetOrAdd(Id, _ => new List<int>()).Add(command.Amount);
    }
}

public record StartEfTally(Guid Id);

public record AddToEfTally(Guid Id, int Amount);

[WolverineIgnore]
[Actor("ef-beacon")]
[ActorReminder("pulse", typeof(EfPulse), IntervalSeconds = 1)]
public class EfBeaconActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Counts = new();

    public static void Reset() => Counts.Clear();

    public Guid Id { get; set; }

    // The stored count, as opposed to the static one the test polls
    public int Pulses { get; set; }

    public static EfBeaconActor Start(StartEfBeacon command) => new() { Id = command.Id };

    public void Handle(EfPulse pulse)
    {
        Pulses++;
        Counts.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }
}

public record StartEfBeacon(Guid Id);

public class EfPulse;

/// <summary>
///     Runs just before the DbContext's transaction commits, on that transaction, after SaveChanges has sent every write:
///     fails the commit of the import chunk a test asked to crash, and counts the reminder rows of a beacon the first time
///     one is saved, as the actor's own transaction sees them
/// </summary>
public class CommitProbe(string schema) : DbTransactionInterceptor
{
    public static readonly ConcurrentDictionary<string, int> RemindersSeenBeforeCommit = new();

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not ActorWorkDbContext db) return result;

        foreach (var beacon in db.ChangeTracker.Entries<EfBeaconActor>().Select(x => x.Entity).ToArray())
        {
            var actor = $"actor://ef-beacon/{beacon.Id}";
            if (RemindersSeenBeforeCommit.ContainsKey(actor)) continue;

            await using var cmd = transaction.Connection!.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"select count(*) from {schema}.wolverine_actor_reminders where uri = @uri";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "uri";
            parameter.Value = actor;
            cmd.Parameters.Add(parameter);
            RemindersSeenBeforeCommit[actor] = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken));
        }

        // The chunk's rows are still tracked after SaveChanges, which is how this knows which chunk is committing
        var chunk = db.ChangeTracker.Entries<ImportedRow>().Select(x => x.Entity).FirstOrDefault();
        if (chunk == null) return result;

        EfImportActor.CommitsAttempted.Enqueue((chunk.ImportId, chunk.Chunk));
        if (EfImportActor.CrashBeforeCommitting.TryRemove(new KeyValuePair<Guid, int>(chunk.ImportId, chunk.Chunk)))
        {
            throw new ImportInterruptedException();
        }

        return result;
    }
}

// The backends this specification runs on
public class efcore_actors_6355_on_postgresql : efcore_actors_6355<EfCorePostgresqlActors>;

public class efcore_actors_6355_on_sqlserver : efcore_actors_6355<EfCoreSqlServerActors>;
