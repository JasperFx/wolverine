using System.Collections.Concurrent;
using System.Data.Common;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7092. The documentation says which rule matches an unreachable database on each store an actor can be kept in.
// This takes the database away for real, in the middle of an actor's message, and keeps it away until the message has
// failed three times: first when it commits on a connection that broke under it, then when it tries to load the actor.
// The store's documented rule has to match every one of those failures, whatever type the store wrapped them in
public abstract class failures_of_an_unreachable_database_7092(ITestOutputHelper output) : IAsyncLifetime
{
    private IHost _host = null!;
    private DatabaseProxy _proxy = null!;

    protected abstract string Schema { get; }

    /// <summary>The proxy to this store's database</summary>
    private protected abstract DatabaseProxy StartProxy();

    /// <summary>The message store, the actor's storage and the transport of the actors' slots, all through the proxy</summary>
    protected abstract void UseDatabase(WolverineOptions opts, int proxyPort);

    protected abstract void UseSlots(ActorOptions actors);

    /// <summary>The rule the documentation gives for this store</summary>
    protected abstract PolicyExpression DocumentedRule(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        _proxy = StartProxy();
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Turnover>();
                UseDatabase(opts, _proxy.Port);
                opts.UseActors(UseSlots);
                opts.Services.AddResourceSetupOnStartup();

                // Three quick failures, then long enough to outlast SqlClient's pool, which goes on failing new connections
                // for a while after the server is back
                DocumentedRule(opts).RetryWithCooldown(
                    [250.Milliseconds(), 250.Milliseconds(), .. Enumerable.Repeat(4.Seconds(), 20)]);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        _proxy.Restore();
        await _host.StopAsync();
        _host.Dispose();
        await _proxy.DisposeAsync();
    }

    [Fact]
    public Task a_database_that_refuses_connections() => outlastsAsync(x => x.Refuse());

    [Fact]
    public Task a_network_that_passes_nothing_on() => outlastsAsync(x => x.Stall());

    private async Task outlastsAsync(Action<DatabaseProxy> takeAway)
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().Timeout(30.Seconds()).SendMessageAndWaitAsync(new OpenTurnover(id));

        // The actor's own handler takes the database away, so its transaction is open when the connection breaks
        Turnover.InTheMiddleOf[id] = () => takeAway(_proxy);
        await _host.MessageBus().SendAsync(new AddTurnover(id, 5));

        try
        {
            // A failure the rule does not match ends the message, and there is no second one
            await Poll.UntilAsync(() => failuresOf(id).Length >= 3, 90.Seconds());
        }
        finally
        {
            foreach (var failure in failuresOf(id)) output.WriteLine(Describe(failure));
        }

        _proxy.Restore();

        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        await onceTheDatabaseAnswersAsync(async () => (await registry.StateAsync<Turnover>(id))?.Total == 5);

        var deadLetters = -1;
        await onceTheDatabaseAnswersAsync(async () =>
        {
            var results = await _host.GetRuntime().Storage.DeadLetters
                .QueryAsync(new DeadLetterEnvelopeQuery(), CancellationToken.None);
            deadLetters = results.TotalCount;
            return true;
        });

        deadLetters.ShouldBe(0);
    }

    // The pool can still hand out a connection that broke in the outage, and SqlClient fails fast for a while
    private static Task onceTheDatabaseAnswersAsync(Func<Task<bool>> condition) => Poll.UntilAsync(async () =>
    {
        try
        {
            return await condition();
        }
        catch (DbException)
        {
            return false;
        }
    }, 90.Seconds());

    private static Exception[] failuresOf(Guid id) => RecordedFailures.Seen.Where(x => x.Id == id).Select(x => x.Failure).ToArray();

    internal static string Describe(Exception failure)
    {
        var parts = new List<string>();
        for (var e = failure; e != null; e = e.InnerException)
        {
            parts.Add(e switch
            {
                NpgsqlException npgsql => $"{e.GetType().Name}(IsTransient: {npgsql.IsTransient})",
                SqlException sql => $"{e.GetType().Name}(Number: {sql.Number}, Class: {sql.Class}, IsTransient: {sql.IsTransient})",
                _ => e.GetType().Name
            } + $" '{e.Message.ReplaceLineEndings(" ")}'");
        }

        return parts.Join(" <- ");
    }
}

public record OpenTurnover([property: SagaIdentity] Guid TurnoverId);

public record AddTurnover([property: SagaIdentity] Guid TurnoverId, int Amount);

/// <summary>Sees every failure of a turnover's message before any rule is asked about it, and leaves it to the rules</summary>
public class RecordedFailures : IContinuationSource
{
    public static readonly ConcurrentQueue<(Guid Id, Exception Failure)> Seen = new();

    public string Description => "Record the failure";

    public IContinuation? Build(Exception ex, Envelope envelope)
    {
        if (envelope.Message is AddTurnover add) Seen.Enqueue((add.TurnoverId, ex));
        return null;
    }
}

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("turnover")]
public class Turnover : Actor, IRevisioned
{
    /// <summary>What happens once in the middle of an actor's next message</summary>
    public static readonly ConcurrentDictionary<Guid, Action> InTheMiddleOf = new();

    public static void Configure(HandlerChain chain) =>
        chain.Failures.InsertFirst(new FailureRule(new AlwaysMatches()) { InfiniteSource = new RecordedFailures() });

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static Turnover Start(OpenTurnover command) => new() { Id = command.TurnoverId };

    public void Handle(AddTurnover command)
    {
        Total += command.Amount;
        if (InTheMiddleOf.TryRemove(Id, out var action)) action();
    }
}

#region sample_unreachable_postgresql_through_any_wrapper

public static class UnreachablePostgresql
{
    // EF Core wraps what Npgsql throws, up to three deep, so look through every inner exception
    public static bool Is(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is NpgsqlException { IsTransient: true }) return true;

            // What the next command sees when the connection broke in the middle of a transaction
            if (e is ObjectDisposedException { ObjectName: nameof(NpgsqlTransaction) }) return true;
        }

        return false;
    }
}

#endregion

#region sample_unreachable_sql_server

public static class UnreachableSqlServer
{
    public static bool Is(Exception? exception)
    {
        // Timeouts, deadlocks, Azure SQL failing over and more, through every inner exception
        if (TransientSqlServerFailure.Is(exception)) return true;

        // A refused or broken connection, whatever error number the platform gives it. SqlClient reports an error that
        // ends the connection, or that kept it from being made, with a class of 20 or more
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is SqlException { Class: >= 20 }) return true;
        }

        return false;
    }
}

#endregion

// ---- the stores ----------------------------------------------------------------------------------

public abstract class failures_of_an_unreachable_postgresql_7092(ITestOutputHelper output)
    : failures_of_an_unreachable_database_7092(output)
{
    private protected override DatabaseProxy StartProxy()
    {
        var direct = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString);
        return new DatabaseProxy(direct.Host!, direct.Port);
    }

    // Five second timeouts, so a stalled network is a failure in seconds rather than half a minute
    protected static string Through(int proxyPort) =>
        new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Host = "127.0.0.1", Port = proxyPort, Timeout = 5, CommandTimeout = 5
        }.ConnectionString;

    protected void UsePostgresqlMessageStore(WolverineOptions opts, int proxyPort) =>
        opts.PersistMessagesWithPostgresql(Through(proxyPort), Schema).EnableMessageTransport(x =>
            x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

    protected override void UseSlots(ActorOptions actors) =>
        actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("outage", 2));
}

public class failures_of_an_unreachable_postgresql_7092_in_marten(ITestOutputHelper output)
    : failures_of_an_unreachable_postgresql_7092(output)
{
    protected override string Schema => "outage_marten";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort) =>
        opts.Services.AddMarten(m =>
        {
            m.Connection(Through(proxyPort));
            m.DatabaseSchemaName = Schema;
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);

    protected override PolicyExpression DocumentedRule(WolverineOptions opts) => opts.Policies.OnTransientPostgresFailure();
}

public class failures_of_an_unreachable_postgresql_7092_in_the_saga_tables(ITestOutputHelper output)
    : failures_of_an_unreachable_postgresql_7092(output)
{
    protected override string Schema => "outage_lightweight";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UsePostgresqlMessageStore(opts, proxyPort);
        opts.AddSagaType<Turnover>();
    }

    protected override PolicyExpression DocumentedRule(WolverineOptions opts) =>
        opts.Policies.OnException(UnreachablePostgresql.Is, "Unreachable PostgreSQL");
}

public class failures_of_an_unreachable_postgresql_7092_in_ef_core(ITestOutputHelper output)
    : failures_of_an_unreachable_postgresql_7092(output)
{
    protected override string Schema => "outage_ef_core";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UsePostgresqlMessageStore(opts, proxyPort);
        opts.Services.AddDbContextWithWolverineIntegration<TurnoverDbContext>(x => x.UseNpgsql(Through(proxyPort)), Schema);
        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
    }

    protected override PolicyExpression DocumentedRule(WolverineOptions opts) =>
        opts.Policies.OnException(UnreachablePostgresql.Is, "Unreachable PostgreSQL");
}

public class failures_of_an_unreachable_postgresql_7092_in_ef_core_that_retries(ITestOutputHelper output)
    : failures_of_an_unreachable_postgresql_7092(output)
{
    protected override string Schema => "outage_ef_core_retries";

    // EF Core's own retries only work with the lightweight middleware
    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UsePostgresqlMessageStore(opts, proxyPort);
        opts.Services.AddDbContextWithWolverineIntegration<TurnoverDbContext>(
            x => x.UseNpgsql(Through(proxyPort), o => o.EnableRetryOnFailure(1, 100.Milliseconds(), null)), Schema);
        opts.UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Lightweight);
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
    }

    protected override PolicyExpression DocumentedRule(WolverineOptions opts) =>
        opts.Policies.OnException(UnreachablePostgresql.Is, "Unreachable PostgreSQL");
}

public abstract class failures_of_an_unreachable_sql_server_7092(ITestOutputHelper output)
    : failures_of_an_unreachable_database_7092(output)
{
    private protected override DatabaseProxy StartProxy()
    {
        var address = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString).DataSource.Split(',');
        return new DatabaseProxy(address[0], address.Length > 1 ? int.Parse(address[1]) : 1433);
    }

    protected static string Through(int proxyPort) =>
        new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            DataSource = $"127.0.0.1,{proxyPort}", ConnectTimeout = 5, CommandTimeout = 5
        }.ConnectionString;

    protected void UseSqlServerMessageStore(WolverineOptions opts, int proxyPort) =>
        opts.UseSqlServerPersistenceAndTransport(Through(proxyPort), Schema, transportSchema: $"{Schema}_queues")
            .AutoProvision().AutoPurgeOnStartup();

    protected override void UseSlots(ActorOptions actors) =>
        actors.GlobalPartitioned(t => t.UseShardedSqlServerQueues("outage", 2));

    protected override PolicyExpression DocumentedRule(WolverineOptions opts) => 
        opts.Policies.OnException(UnreachableSqlServer.Is, "Unreachable SQL Server");
}

public class failures_of_an_unreachable_sql_server_7092_in_the_saga_tables(ITestOutputHelper output)
    : failures_of_an_unreachable_sql_server_7092(output)
{
    protected override string Schema => "outage_lightweight";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UseSqlServerMessageStore(opts, proxyPort);
        opts.AddSagaType<Turnover>();
    }
}

public class failures_of_an_unreachable_sql_server_7092_in_ef_core(ITestOutputHelper output)
    : failures_of_an_unreachable_sql_server_7092(output)
{
    protected override string Schema => "outage_ef_core";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UseSqlServerMessageStore(opts, proxyPort);
        opts.Services.AddDbContextWithWolverineIntegration<TurnoverDbContext>(x => x.UseSqlServer(Through(proxyPort)), Schema);
        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
    }
}

public class failures_of_an_unreachable_sql_server_7092_in_ef_core_that_retries(ITestOutputHelper output)
    : failures_of_an_unreachable_sql_server_7092(output)
{
    protected override string Schema => "outage_ef_core_retries";

    protected override void UseDatabase(WolverineOptions opts, int proxyPort)
    {
        UseSqlServerMessageStore(opts, proxyPort);
        opts.Services.AddDbContextWithWolverineIntegration<TurnoverDbContext>(
            x => x.UseSqlServer(Through(proxyPort), o => o.EnableRetryOnFailure(1, 100.Milliseconds(), null)), Schema);
        opts.UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Lightweight);
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
    }
}

public class TurnoverDbContext(DbContextOptions<TurnoverDbContext> options) : DbContext(options)
{
    public DbSet<Turnover> Turnovers => Set<Turnover>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("outage_ef_core_actors");
        modelBuilder.Entity<Turnover>(map =>
        {
            map.ToTable("turnovers");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}
