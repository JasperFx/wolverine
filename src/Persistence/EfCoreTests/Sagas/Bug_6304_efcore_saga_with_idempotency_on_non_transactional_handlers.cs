using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace EfCoreTests.Sagas;

/// <summary>
/// GH-6304. An EF Core saga under <c>AutoApplyIdempotencyOnNonTransactionalHandlers()</c>: the saga chain is not
/// marked transactional, but its generated code runs in the DbContext's transaction, so it got the idempotency
/// frames meant for a handler without one as well. The eager check put the Handled inbox row into the saga's
/// transaction, and <c>PersistHandledAsync</c> then inserted the same row again on a connection of its own, before
/// that transaction committed. The second insert waited on the first one's lock until the command timed out
/// (30 seconds by default), and the commit waited on the second insert. A static <c>Start</c> method, whose
/// <c>PersistHandledAsync</c> comes after the commit, did not wait but logged a duplicate inbox row error.
/// </summary>
public class Bug_6304_efcore_saga_with_idempotency_on_non_transactional_handlers
{
    public enum Database
    {
        Postgresql,
        SqlServer
    }

    internal const string SchemaName = "gh6304";

    private static async Task<(IHost host, ErrorLog errors)> startHostAsync(Database database, bool autoApplyTransactions)
    {
        var errors = new ErrorLog();
        var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(errors))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                if (database == Database.Postgresql)
                {
                    opts.Services.AddDbContextWithWolverineIntegration<Gh6304DbContext>(x =>
                        x.UseNpgsql(Servers.PostgresConnectionString));
                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                }
                else
                {
                    opts.Services.AddDbContextWithWolverineIntegration<Gh6304DbContext>(x =>
                        x.UseSqlServer(Servers.SqlServerConnectionString));
                    opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
                }

                // The combination from docs/tutorials/idempotency.md
                if (autoApplyTransactions)
                {
                    opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
                }

                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Policies.AutoApplyIdempotencyOnNonTransactionalHandlers();

                opts.Policies.UseDurableLocalQueues();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<Gh6304OrderSaga>();
            }).StartAsync();

        return (host, errors);
    }

    [Theory]
    [InlineData(Database.Postgresql, true, true)]
    [InlineData(Database.Postgresql, false, true)]
    [InlineData(Database.Postgresql, true, false)]
    [InlineData(Database.Postgresql, false, false)]
    // InvokeAsync() is left out on SQL Server: an inline envelope has no destination for the NOT NULL received_at
    // column there, which fails the eager check on its own (GH-6306)
    [InlineData(Database.SqlServer, true, false)]
    [InlineData(Database.SqlServer, false, false)]
    public async Task an_existing_saga_handles_its_message_without_waiting_on_its_own_transaction(Database database,
        bool autoApplyTransactions, bool invoke)
    {
        var (host, errors) = await startHostAsync(database, autoApplyTransactions);
        using var _ = host;

        var id = Guid.NewGuid();
        await executeAsync(host, new Gh6304StartOrder(id), invoke);

        var stopwatch = Stopwatch.StartNew();
        var tracked = await executeAsync(host, new Gh6304ShipOrder(id), invoke);
        stopwatch.Stop();

        // Blocked, it took the whole command timeout
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        errors.Messages.ShouldBeEmpty();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Gh6304DbContext>();
            (await db.Orders.SingleAsync(x => x.Id == id, TestContext.Current.CancellationToken)).Shipped.ShouldBeTrue();
        }

        var envelope = tracked.Executed.SingleEnvelope<Gh6304ShipOrder>();
        (await handledRowsAsync(database, envelope.Id)).ShouldBe(1);
    }

    [Theory]
    [InlineData(Database.Postgresql, true, true)]
    [InlineData(Database.Postgresql, false, true)]
    [InlineData(Database.Postgresql, true, false)]
    [InlineData(Database.Postgresql, false, false)]
    // InvokeAsync() is left out on SQL Server: an inline envelope has no destination for the NOT NULL received_at
    // column there, which fails the eager check on its own (GH-6306)
    [InlineData(Database.SqlServer, true, false)]
    [InlineData(Database.SqlServer, false, false)]
    public async Task a_static_start_method_records_its_message_once(Database database, bool autoApplyTransactions,
        bool invoke)
    {
        var (host, errors) = await startHostAsync(database, autoApplyTransactions);
        using var _ = host;

        var id = Guid.NewGuid();
        var tracked = await executeAsync(host, new Gh6304StartOrder(id), invoke);

        // It used to log "Error trying to mark message ... as handled" with a DuplicateIncomingEnvelopeException
        errors.Messages.ShouldBeEmpty();

        var envelope = tracked.Executed.SingleEnvelope<Gh6304StartOrder>();
        (await handledRowsAsync(database, envelope.Id)).ShouldBe(1);
    }

    // Inline, as in the issue, or through a durable local queue
    private static Task<ITrackedSession> executeAsync(IHost host, object message, bool invoke)
    {
        var session = host.TrackActivity().Timeout(TimeSpan.FromMinutes(1));
        return invoke ? session.InvokeMessageAndWaitAsync(message) : session.SendMessageAndWaitAsync(message);
    }

    private static async Task<long> handledRowsAsync(Database database, Guid envelopeId)
    {
        var sql = $"select count(*) from {SchemaName}.wolverine_incoming_envelopes where id = @id";
        if (database == Database.Postgresql)
        {
            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("id", envelopeId);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        else
        {
            await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("id", envelopeId);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Messages.Enqueue(formatter(state, exception) + " " + exception?.GetType().Name);
            }
        }

        public void Dispose()
        {
        }
    }
}

public record Gh6304StartOrder(Guid Id);

public record Gh6304ShipOrder(Guid Id);

public class Gh6304OrderSaga : Saga
{
    public Guid Id { get; set; }
    public bool Shipped { get; set; }

    public static Gh6304OrderSaga Start(Gh6304StartOrder command) => new() { Id = command.Id };

    public void Handle(Gh6304ShipOrder command) => Shipped = true;
}

public class Gh6304DbContext(DbContextOptions<Gh6304DbContext> options) : DbContext(options)
{
    public DbSet<Gh6304OrderSaga> Orders => Set<Gh6304OrderSaga>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Gh6304OrderSaga>(map =>
        {
            map.ToTable("gh6304_orders", Bug_6304_efcore_saga_with_idempotency_on_non_transactional_handlers.SchemaName);
            map.HasKey(x => x.Id);
        });
    }
}
