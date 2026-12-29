using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Marten.Publishing;
using Wolverine.MySql;
using Wolverine.Oracle;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Runtime;
using Wolverine.SqlServer;

namespace DurabilityChaosRig;

public record Work(Guid Id, int Flags);

public record LocalStep(Guid Id);

public record DelayedStep(Guid Id);

public class FlakyException() : Exception("First attempt fails on purpose");

public class PoisonException() : Exception("Fails until the driver ships the fix, then succeeds on replay");

/// <summary>
/// What the producer committed, in the same transaction as the outbox rows for it
/// </summary>
public class Sent
{
    public Guid Id { get; set; }
    public int Flags { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// One row per time a handler committed. Written in the handler's own transaction, which also marks the inbox row
/// handled, so two rows for one (message, stage) is a committed duplicate
/// </summary>
public class Processed
{
    public Guid Id { get; set; }
    public Guid MessageId { get; set; }
    public string Stage { get; set; } = "";
    public string Node { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset At { get; set; }

    /// <summary>The Wolverine envelope id of the execution that committed, so a duplicate can be followed through the worker logs (GH-5426)</summary>
    public string EnvelopeId { get; set; } = "";
}

public static class Flags
{
    public const int FailFirstAttempt = 1;
    public const int Delayed = 2;
    public const int Local = 4;
    public const int Poison = 8;

    /// <summary>GH-6937. The actor workload: the message's actor sends a numbered message on to another actor</summary>
    public const int Hop = 16;
}

/// <summary>
/// The handlers' shared logic; the store-specific handler classes below only differ in how they write the ledger
/// </summary>
public static class Steps
{
    public static async Task<OutgoingMessages> WorkAsync(Work work, Envelope envelope, Action<Processed> store)
    {
        // Widen the in-flight window a kill can land in. CHAOS_HANDLER_DELAY=min-max in milliseconds
        await Task.Delay(Node.HandlerDelay());

        if ((work.Flags & Flags.FailFirstAttempt) != 0 && envelope.Attempts <= 1) throw new FlakyException();
        if ((work.Flags & Flags.Poison) != 0 && !File.Exists(Node.PoisonFixedFile)) throw new PoisonException();

        store(Ledger.Record(work.Id, "work", envelope));

        var outgoing = new OutgoingMessages();
        if ((work.Flags & Flags.Local) != 0) outgoing.Add(new LocalStep(work.Id));
        if ((work.Flags & Flags.Delayed) != 0) outgoing.Add(new DelayedStep(work.Id).DelayedFor(2.Seconds()));
        return outgoing;
    }
}

public static class MartenWorkHandler
{
    public static Task<OutgoingMessages> Handle(Work work, IDocumentSession session, Envelope envelope) =>
        Steps.WorkAsync(work, envelope, x => session.Store(x));

    public static async Task Handle(LocalStep step, IDocumentSession session, Envelope envelope)
    {
        await Task.Delay(Random.Shared.Next(0, 20));
        session.Store(Ledger.Record(step.Id, "local", envelope));
    }

    public static void Handle(DelayedStep step, IDocumentSession session, Envelope envelope) =>
        session.Store(Ledger.Record(step.Id, "delayed", envelope));
}

public static class EfWorkHandler
{
    public static Task<OutgoingMessages> Handle(Work work, ChaosDbContext db, Envelope envelope) =>
        Steps.WorkAsync(work, envelope, x => db.Processed.Add(x));

    public static async Task Handle(LocalStep step, ChaosDbContext db, Envelope envelope)
    {
        await Task.Delay(Random.Shared.Next(0, 20));
        db.Processed.Add(Ledger.Record(step.Id, "local", envelope));
    }

    public static void Handle(DelayedStep step, ChaosDbContext db, Envelope envelope) =>
        db.Processed.Add(Ledger.Record(step.Id, "delayed", envelope));
}

/// <summary>
/// MySQL, Oracle and SQLite have no transactional middleware for a plain connection, so these handlers do what the
/// EF Core and Marten integrations do by hand: one ADO.NET transaction holds the ledger row, the cascaded messages
/// (through an enlisted outbox) and the mark that retires this envelope's inbox row, and the cascades are only
/// handed to their queues once it commits
/// </summary>
public static class AdoWorkHandler
{
    public static async Task Handle(Work work, IMessageContext context, IWolverineRuntime runtime, Envelope envelope)
    {
        await Task.Delay(Node.HandlerDelay());

        if ((work.Flags & Flags.FailFirstAttempt) != 0 && envelope.Attempts <= 1) throw new FlakyException();
        if ((work.Flags & Flags.Poison) != 0 && !File.Exists(Node.PoisonFixedFile)) throw new PoisonException();

        await commitAsync(runtime, (MessageContext)context, envelope, Ledger.Record(work.Id, "work", envelope),
            async () =>
            {
                if ((work.Flags & Flags.Local) != 0) await context.PublishAsync(new LocalStep(work.Id));
                if ((work.Flags & Flags.Delayed) != 0)
                {
                    await context.PublishAsync(new DelayedStep(work.Id),
                        new DeliveryOptions { ScheduleDelay = 2.Seconds() });
                }
            });
    }

    public static async Task Handle(LocalStep step, IMessageContext context, IWolverineRuntime runtime, Envelope envelope)
    {
        await Task.Delay(Random.Shared.Next(0, 20));
        await commitAsync(runtime, (MessageContext)context, envelope, Ledger.Record(step.Id, "local", envelope), null);
    }

    public static Task Handle(DelayedStep step, IMessageContext context, IWolverineRuntime runtime, Envelope envelope)
    {
        return commitAsync(runtime, (MessageContext)context, envelope, Ledger.Record(step.Id, "delayed", envelope), null);
    }

    private static async Task commitAsync(IWolverineRuntime runtime, MessageContext context, Envelope envelope,
        Processed processed, Func<Task>? cascade)
    {
        var database = (IMessageDatabase)runtime.Storage;

        await using var conn = Db.Open(Db.NodeConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(database, tx));

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                $"insert into {Db.ProcessedTable} (id, message_id, stage, node, attempts, at, envelope_id) values ({p(0)}, {p(1)}, {p(2)}, {p(3)}, {p(4)}, {p(5)}, {p(6)})";
            add(cmd, 0, Db.Id(processed.Id));
            add(cmd, 1, Db.Id(processed.MessageId));
            add(cmd, 2, processed.Stage);
            add(cmd, 3, processed.Node);
            add(cmd, 4, processed.Attempts);
            add(cmd, 5, Db.Timestamp(processed.At));
            add(cmd, 6, processed.EnvelopeId);
            await cmd.ExecuteNonQueryAsync();
        }

        if (cascade != null) await cascade();

        var marked = false;
        if (envelope.WasPersistedInInbox && envelope.Destination != null)
        {
            await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(conn, tx, envelope,
                DateTimeOffset.UtcNow.Add(runtime.Options.Durability.KeepAfterMessageHandling), CancellationToken.None);
            marked = true;
        }

        await tx.CommitAsync();

        if (marked) envelope.Status = EnvelopeStatus.Handled;

        await context.FlushOutgoingMessagesAsync();
    }

    internal static string p(int i) => Db.Kind == DbKind.Oracle ? $":p{i}" : $"@p{i}";

    internal static void add(System.Data.Common.DbCommand cmd, int i, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = Db.Kind == DbKind.Oracle ? $"p{i}" : $"@p{i}";
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }
}

public class ChaosDbContext(DbContextOptions<ChaosDbContext> options) : DbContext(options)
{
    public DbSet<Sent> Sent => Set<Sent>();
    public DbSet<Processed> Processed => Set<Processed>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Sent>(x =>
        {
            x.ToTable("sent", Node.Schema);
            x.HasKey(e => e.Id);
            x.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            x.Property(e => e.Flags).HasColumnName("flags");
            x.Property(e => e.At).HasColumnName("at");
        });

        modelBuilder.Entity<Processed>(x =>
        {
            x.ToTable("processed", Node.Schema);
            x.HasKey(e => e.Id);
            x.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            x.Property(e => e.MessageId).HasColumnName("message_id");
            x.Property(e => e.Stage).HasColumnName("stage").HasMaxLength(20);
            x.Property(e => e.Node).HasColumnName("node").HasMaxLength(20);
            x.Property(e => e.Attempts).HasColumnName("attempts");
            x.Property(e => e.At).HasColumnName("at");
            x.Property(e => e.EnvelopeId).HasColumnName("envelope_id").HasMaxLength(36);
        });
    }
}

public static class Node
{
    public static string Schema => Environment.GetEnvironmentVariable("CHAOS_SCHEMA") ?? "chaos";

    /// <summary>pgqueue, rabbit or sqlqueue</summary>
    public static string Transport => Environment.GetEnvironmentVariable("CHAOS_TRANSPORT") ?? "pgqueue";

    /// <summary>
    /// marten (PostgreSQL), ef (EF Core over SQL Server), efpg (EF Core over PostgreSQL), or mysql, oracle and sqlite
    /// (plain ADO.NET handlers, see <see cref="AdoWorkHandler"/>)
    /// </summary>
    public static string Store => Environment.GetEnvironmentVariable("CHAOS_STORE") ?? "marten";

    private static (int min, int max)? _handlerDelay;

    /// <summary>CHAOS_HANDLER_DELAY=min-max, in milliseconds. 0-40 by default</summary>
    public static TimeSpan HandlerDelay()
    {
        _handlerDelay ??= Environment.GetEnvironmentVariable("CHAOS_HANDLER_DELAY") is { Length: > 0 } spec &&
                          spec.Split('-') is [var min, var max]
            ? (int.Parse(min), int.Parse(max))
            : (0, 40);

        return TimeSpan.FromMilliseconds(Random.Shared.Next(_handlerDelay.Value.min, _handlerDelay.Value.max + 1));
    }

    /// <summary>CHAOS_RETRY_COOLDOWN, in seconds: how long a FlakyException waits before its scheduled retry. 1 by default</summary>
    public static TimeSpan RetryCooldown =>
        TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("CHAOS_RETRY_COOLDOWN"), out var s) ? s : 1);

    /// <summary>
    /// CHAOS_LISTENER: how the workers listen to the work queue. <c>durable</c> (the default) uses the durable inbox,
    /// <c>nativeack</c> processes in parallel and settles each delivery with the broker (RabbitMQ only, the database
    /// queues have no native acks), and <c>inline</c> processes each delivery before taking the next. Retries scheduled
    /// by the last two park in the inbox at the queue's own address, and come back through the scheduled poller
    /// </summary>
    public static string Listener => Environment.GetEnvironmentVariable("CHAOS_LISTENER") is { Length: > 0 } listener
        ? listener
        : "durable";

    /// <summary>The RabbitMQ user the nodes connect as, which the refuse fault takes the right to publish away from</summary>
    public const string RabbitUser = "chaos";

    private static void listenWith<T>(IListenerConfiguration<T> listener) where T : IListenerConfiguration<T>
    {
        switch (Listener)
        {
            case "durable":
                listener.UseDurableInbox().MaximumParallelMessages(8);
                break;

            case "nativeack":
                listener.ProcessInParallelWithNativeAcks().MaximumParallelMessages(8);
                break;

            case "inline":
                listener.ProcessInline();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(Listener), Listener,
                    "CHAOS_LISTENER must be durable, nativeack or inline");
        }
    }

    public static string Name => Environment.GetEnvironmentVariable("CHAOS_NODE") ?? "node";

    /// <summary>
    /// GH-6937. This process, as opposed to the one that ran under the same name before the driver killed or stopped
    /// it: "w2.3" is the third process started as w2. The actor ledger records it, so a slot that moves from a killed
    /// worker to the worker started in its place is a move like any other
    /// </summary>
    public static string Incarnation => $"{Name}.{Environment.GetEnvironmentVariable("CHAOS_INCARNATION") ?? "1"}";

    /// <summary>
    /// GH-6937. CHAOS_TIMINGS=default leaves Wolverine's own cluster timings in place (a node is stale after a minute,
    /// health is checked every ten seconds), for measuring how long a slot really goes without an owner. Otherwise the
    /// rig's short timings apply, as they always have
    /// </summary>
    public static bool DefaultTimings => Environment.GetEnvironmentVariable("CHAOS_TIMINGS") == "default";

    private static readonly Lazy<DurabilitySettings> _defaults = new(() => new DurabilitySettings());

    /// <summary>What the nodes of this run use, for the driver and the report as much as for the nodes</summary>
    public static TimeSpan StaleNodeTimeout => DefaultTimings ? _defaults.Value.StaleNodeTimeout : 10.Seconds();

    public static TimeSpan HealthCheckPollingTime => DefaultTimings ? _defaults.Value.HealthCheckPollingTime : 2.Seconds();
    public static string Dir => Environment.GetEnvironmentVariable("CHAOS_DIR") ?? ".";
    public static string PoisonFixedFile => Path.Combine(Dir, "poison-fixed");

    /// <summary>
    /// CHAOS_SHORT_TIMEOUTS=1 gives every database command five seconds, so a database outage longer than that
    /// times out commits the server applies once it is back -- "the error may mean it succeeded"
    /// </summary>
    private static string shortTimeouts(string connectionString, string separator = ";") =>
        Environment.GetEnvironmentVariable("CHAOS_SHORT_TIMEOUTS") == "1"
            ? connectionString.TrimEnd(';') + separator + "Command Timeout=5"
            : connectionString;

    public static string PostgresConnectionString => shortTimeouts(Servers.PostgresConnectionString);
    public static string SqlServerConnectionString => shortTimeouts(Servers.SqlServerConnectionString);

    public static IHostBuilder Build(bool listens)
    {
        return Host.CreateDefaultBuilder()
            // GH-6436. The nodes run in the Production environment, where Wolverine 7 loads only pre-generated
            // handler code and refuses to compile it at runtime (GH-5523), so every node died at startup with
            // MissingPreBuiltTypesException. The rig never pre-generates code, so it asks for runtime compilation
            .ConfigureServices(services =>
                services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic))
            .ConfigureLogging(x =>
            {
                x.SetMinimumLevel(LogLevel.Information);
                // Wall-clock timestamps, so one envelope can be followed across the worker logs
                x.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ");
                x.AddFilter("Wolverine.Runtime.WolverineRuntime", LogLevel.Warning);
                x.AddFilter("Microsoft", LogLevel.Warning);
            })
            .UseWolverine(opts =>
            {
                opts.ServiceName = "chaos";
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(Store switch
                    {
                        "ef" or "efpg" => typeof(EfWorkHandler),
                        "mysql" or "oracle" or "sqlite" => typeof(AdoWorkHandler),
                        _ => typeof(MartenWorkHandler)
                    });

                // CHAOS_DURABILITY=solo for a store meant for one node, such as SQLite
                opts.Durability.Mode = Environment.GetEnvironmentVariable("CHAOS_DURABILITY") == "solo"
                    ? DurabilityMode.Solo
                    : DurabilityMode.Balanced;
                if (!DefaultTimings)
                {
                    opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                    opts.Durability.HealthCheckPollingTime = HealthCheckPollingTime;
                    opts.Durability.StaleNodeTimeout = StaleNodeTimeout;
                    opts.Durability.CheckAssignmentPeriod = 5.Seconds();
                    opts.Durability.NodeReassignmentPollingTime = 2.Seconds();
                }

                // GH-6937. CHAOS_DRAIN_SECONDS: how long a node that gives a slot up waits for running handlers
                if (int.TryParse(Environment.GetEnvironmentVariable("CHAOS_DRAIN_SECONDS"), out var drain))
                {
                    opts.Durability.DrainTimeout = drain.Seconds();
                }

                opts.Durability.ScheduledJobFirstExecution =
                    int.TryParse(Environment.GetEnvironmentVariable("CHAOS_SCHEDULED_FIRST_MS"), out var firstPoll)
                        ? firstPoll.Milliseconds()
                        : 1.Seconds();
                opts.Durability.ScheduledJobPollingTime = 1.Seconds();

                if (Store == "ef")
                {
                    opts.UseSqlServerPersistenceAndTransport(SqlServerConnectionString, Schema).AutoProvision();
                    opts.Services.AddDbContextWithWolverineIntegration<ChaosDbContext>(x =>
                        x.UseSqlServer(SqlServerConnectionString));
                    opts.UseEntityFrameworkCoreTransactions();
                    opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                }
                else if (Store == "efpg")
                {
                    opts.UsePostgresqlPersistenceAndTransport(Db.NodeConnectionString, Schema,
                        transportSchema: Schema + "_queues").AutoProvision();
                    opts.Services.AddDbContextWithWolverineIntegration<ChaosDbContext>(x =>
                        x.UseNpgsql(Db.NodeConnectionString));
                    opts.UseEntityFrameworkCoreTransactions();
                    opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                }
                else if (Store == "mysql")
                {
                    opts.UseMySqlPersistenceAndTransport(Db.NodeConnectionString, Schema, Schema + "_queues")
                        .AutoProvision();
                }
                else if (Store == "oracle")
                {
                    opts.PersistMessagesWithOracle(Db.NodeConnectionString, Db.Schema).EnableMessageTransport();
                }
                else if (Store == "sqlite")
                {
                    opts.UseSqlitePersistenceAndTransport(Db.NodeConnectionString).AutoProvision();
                }
                else
                {
                    opts.Services.AddMarten(m =>
                        {
                            if (Tenancy.Enabled)
                            {
                                // CHAOS_TENANTS=1: a database per tenant, the second one in its own container
                                // so a dbdown fault takes one tenant's inbox away while the other keeps working
                                m.MultiTenantedDatabases(x =>
                                {
                                    foreach (var (tenant, connectionString) in Tenancy.Databases)
                                    {
                                        x.AddSingleTenantDatabase(connectionString, tenant);
                                    }
                                });
                            }
                            else
                            {
                                m.Connection(Db.NodeConnectionString);
                            }

                            m.DatabaseSchemaName = Schema;
                            m.Schema.For<Processed>().Duplicate(x => x.MessageId).Duplicate(x => x.Stage);
                            m.Schema.For<Sent>().Duplicate(x => x.Flags);
                            if (ChaosActors.Enabled) m.Schema.For<ActorEntry>();
                        })
                        .UseLightweightSessions()
                        .IntegrateWithWolverine(x =>
                        {
                            x.TransportSchemaName = Schema + "_queues";
                            if (Tenancy.Enabled) x.MainDatabaseConnectionString = Db.NodeConnectionString;
                        });
                }

                opts.Policies.AutoApplyTransactions();
                opts.Services.AddResourceSetupOnStartup();

                // GH-6937. The actor workload: the producer's batches go to actors, not to the work queue
                if (ChaosActors.Enabled)
                {
                    if (Store != "marten")
                    {
                        throw new InvalidOperationException("CHAOS_ACTORS=1 runs with CHAOS_STORE=marten only");
                    }

                    ChaosActors.Configure(opts);
                }

                opts.OnException<FlakyException>().ScheduleRetry(RetryCooldown);

                // GH-6937. CHAOS_DB_RETRY=1: the rule an application would add for a database it cannot reach. Without
                // it a message whose commit fails on a dropped connection is dead-lettered, which is what the first
                // net smoke run of the actor workload showed
                if (Environment.GetEnvironmentVariable("CHAOS_DB_RETRY") == "1")
                {
                    opts.OnException<Npgsql.NpgsqlException>()
                        .Or<Marten.Exceptions.MartenCommandException>()
                        .Or<TimeoutException>()
                        .Or<IOException>()
                        .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 10.Seconds());
                }

                switch (Transport)
                {
                    case "rabbit":
                        // Its own user, so the refuse fault can take away its right to publish without touching
                        // anything else using the broker. The driver creates it
                        opts.UseRabbitMq(f =>
                        {
                            f.UserName = RabbitUser;
                            f.Password = RabbitUser;
                        }).AutoProvision();
                        // The producer commits its Work messages through the outbox, so its route to the queue is a
                        // durable one. Without it a send that failed after the commit (the refuse fault) was dropped once
                        // the sending agent's retries ran out, which is not what the rig is measuring. A worker leaves
                        // the endpoint's mode to its listener (CHAOS_LISTENER): one Mode covers both directions
                        if (ChaosActors.Enabled) break;
                        var route = opts.PublishMessage<Work>().ToRabbitQueue("chaos-work");
                        if (listens) listenWith(opts.ListenToRabbitQueue("chaos-work"));
                        else route.UseDurableOutbox();
                        break;

                    case "pgshard":
                        // Global partitioning over four sharded PostgreSQL queues. The leader hands the slots out to
                        // the nodes and moves them when a node dies, which is what this mode is for
                        opts.MessagePartitioning.ByMessage<Work>(x => x.Id.ToString());
                        opts.MessagePartitioning.GlobalPartitioned(topology =>
                        {
                            topology.UseShardedPostgresqlQueues("chaos_shard", 4);
                            topology.Message<Work>();
                        });
                        break;

                    case "mysqlqueue":
                        opts.PublishMessage<Work>().ToMySqlQueue("chaos_work");
                        if (listens) listenWith(opts.ListenToMySqlQueue("chaos_work"));
                        break;

                    case "oraclequeue":
                        opts.PublishMessage<Work>().ToOracleQueue("chaos_work");
                        if (listens) listenWith(opts.ListenToOracleQueue("chaos_work"));
                        break;

                    case "sqlitequeue":
                        opts.PublishMessage<Work>().ToSqliteQueue("chaos_work");
                        if (listens) listenWith(opts.ListenToSqliteQueue("chaos_work"));
                        break;

                    case "sqlqueue":
                        opts.PublishMessage<Work>().ToSqlServerQueue("chaos_work");
                        if (listens) listenWith(opts.ListenToSqlServerQueue("chaos_work"));
                        break;

                    default:
                        if (ChaosActors.Enabled) break;
                        opts.PublishMessage<Work>().ToPostgresqlQueue("chaos_work");
                        if (listens) listenWith(opts.ListenToPostgresqlQueue("chaos_work"));
                        break;
                }

                opts.PublishMessage<LocalStep>().ToLocalQueue("chaos-local");
                opts.LocalQueue("chaos-local").UseDurableInbox().MaximumParallelMessages(4);

                opts.PublishMessage<DelayedStep>().ToLocalQueue("chaos-delayed");
                opts.LocalQueue("chaos-delayed").UseDurableInbox();
            });
    }

    public static async Task RunWorkerAsync()
    {
        using var host = Build(listens: true).Build();
        await host.StartAsync();

        // Which node number this incarnation got, so "ejected stale node N" in another log can be matched to it
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {Name} started as node {runtime.Options.Durability.AssignedNodeNumber} ({runtime.Options.UniqueNodeId})");

        await host.WaitForShutdownAsync();
    }

    /// <summary>
    /// Commits batches of <see cref="Sent"/> rows and their <see cref="Work"/> messages through the outbox until it is
    /// stopped or killed. A batch is in the ledger exactly when its outbox rows are
    /// </summary>
    public static async Task RunProducerAsync()
    {
        using var host = Build(listens: false).Build();
        await host.StartAsync();

        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var stopFile = Path.Combine(Dir, "stop-producing");
        var poisonShare = double.TryParse(Environment.GetEnvironmentVariable("CHAOS_POISON"), out var p) ? p : 0;

        while (!stopping.IsCancellationRequested && !File.Exists(stopFile))
        {
            var batch = Enumerable.Range(0, 10).Select(_ =>
            {
                var flags = Random.Shared.Next(0, 8);
                if (Random.Shared.NextDouble() < poisonShare) flags |= Flags.Poison;
                return new Sent { Id = Guid.NewGuid(), Flags = flags, At = DateTimeOffset.UtcNow };
            }).ToArray();

            try
            {
                switch (Store)
                {
                    case "ef" or "efpg":
                        await commitWithEfAsync(host, batch, stopping);
                        break;
                    case "mysql" or "oracle" or "sqlite":
                        await commitWithAdoAsync(host, batch, stopping);
                        break;
                    default:
                        await commitWithMartenAsync(host, batch, stopping);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                // A database outage: the batch either committed whole or not at all, and the ledger says which
                Console.WriteLine($"producer batch failed: {e.GetType().Name}: {e.Message}");
                await Task.Delay(500);
            }

            await Task.Delay(50);
        }

        await host.StopAsync();
    }

    private static async Task commitWithMartenAsync(IHost host, Sent[] batch, CancellationToken token)
    {
        var factory = host.Services.GetRequiredService<OutboxedSessionFactory>();
        var context = new MessageContext(host.Services.GetRequiredService<IWolverineRuntime>());

        // With tenancy, each batch goes to one tenant's database, alternating, and its messages carry that tenant
        if (Tenancy.Enabled) context.TenantId = Tenancy.Next();
        await using var session = factory.OpenSession(context);
        // GH-6937. The actors that drive themselves are started with the first batch, and only once per run
        if (ChaosActors.Enabled && !_kicked)
        {
            if (await ChaosActors.KickAsync(session, context, token)) Console.WriteLine("started the self-driving actors");
        }

        foreach (var sent in batch)
        {
            if (ChaosActors.Enabled)
            {
                // GH-6937. An actor's message has no follow-up steps of the work queue's kind. A share of them make
                // their actor send a numbered message on to another actor, which the "hop" stage is expected of
                var hop = Random.Shared.NextDouble() < ChaosActors.HopShare;
                sent.Flags = hop ? Flags.Hop : 0;
                session.Store(sent);
                await context.SendAsync(ChaosActors.WorkFor(sent.Id, hop));
                continue;
            }

            session.Store(sent);
            await context.PublishAsync(new Work(sent.Id, sent.Flags));
        }

        await session.SaveChangesAsync(token);
        _kicked = true;
    }

    private static bool _kicked;

    /// <summary>The documented outbox pattern on a plain connection: enlist, write, publish, commit, then flush</summary>
    private static async Task commitWithAdoAsync(IHost host, Sent[] batch, CancellationToken token)
    {
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var database = (IMessageDatabase)runtime.Storage;
        var context = new MessageContext(runtime);

        await using var conn = Db.Open(Db.NodeConnectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(database, tx));

        foreach (var sent in batch)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                $"insert into {Db.SentTable} (id, flags, at) values ({AdoWorkHandler.p(0)}, {AdoWorkHandler.p(1)}, {AdoWorkHandler.p(2)})";
            AdoWorkHandler.add(cmd, 0, Db.Id(sent.Id));
            AdoWorkHandler.add(cmd, 1, sent.Flags);
            AdoWorkHandler.add(cmd, 2, Db.Timestamp(sent.At));
            await cmd.ExecuteNonQueryAsync(token);

            await context.PublishAsync(new Work(sent.Id, sent.Flags));
        }

        await tx.CommitAsync(token);
        await context.FlushOutgoingMessagesAsync();
    }

    private static async Task commitWithEfAsync(IHost host, Sent[] batch, CancellationToken token)
    {
        using var scope = host.Services.CreateScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<ChaosDbContext>>();
        foreach (var sent in batch)
        {
            outbox.DbContext.Sent.Add(sent);
            await outbox.PublishAsync(new Work(sent.Id, sent.Flags));
        }

        await outbox.SaveChangesAndFlushMessagesAsync(token);
    }
}

public static class Ledger
{
    public static Processed Record(Guid messageId, string stage, Envelope envelope) => new()
    {
        Id = Guid.NewGuid(),
        MessageId = messageId,
        Stage = stage,
        // GH-6937. The actor ledger tells one process under a name from the next
        Node = ChaosActors.Enabled ? Node.Incarnation : Node.Name,
        Attempts = envelope.Attempts,
        At = DateTimeOffset.UtcNow,
        EnvelopeId = envelope.Id.ToString("D")
    };
}
