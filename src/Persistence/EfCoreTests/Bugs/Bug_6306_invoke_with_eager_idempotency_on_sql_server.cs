using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using SharedPersistenceModels.Items;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace EfCoreTests.Bugs;

/// <summary>
/// GH-6306. A message handled inline by <c>InvokeAsync()</c> has no destination, so its Handled inbox row had no
/// <c>received_at</c>. SQL Server declares that column NOT NULL (so do MySQL and Oracle); PostgreSQL took the row.
/// The EF Core eager idempotency check caught the SqlException and returned false, which <c>MessageContext</c>
/// reports as a <see cref="DuplicateIncomingEnvelopeException"/> for a message that was never handled before, and
/// <c>PersistHandledAsync</c> logged "Error trying to mark message ... as handled" for a non-transactional handler.
/// </summary>
public class Bug_6306_invoke_with_eager_idempotency_on_sql_server
{
    public enum Database
    {
        Postgresql,
        SqlServer
    }

    internal const string SchemaName = "gh6306";

    private static async Task<(IHost host, Gh6306ErrorLog errors)> startHostAsync(Database database, bool wolverineMapped)
    {
        var errors = new Gh6306ErrorLog();
        var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(errors))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                if (database == Database.Postgresql)
                {
                    if (wolverineMapped)
                    {
                        opts.Services.AddDbContextWithWolverineIntegration<Gh6306DbContext>(x =>
                            x.UseNpgsql(Servers.PostgresConnectionString));
                    }
                    else
                    {
                        opts.Services.AddDbContext<Gh6306DbContext>(x => x.UseNpgsql(Servers.PostgresConnectionString));
                    }

                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                }
                else
                {
                    if (wolverineMapped)
                    {
                        opts.Services.AddDbContextWithWolverineIntegration<Gh6306DbContext>(x =>
                            x.UseSqlServer(Servers.SqlServerConnectionString));
                    }
                    else
                    {
                        opts.Services.AddDbContext<Gh6306DbContext>(x => x.UseSqlServer(Servers.SqlServerConnectionString));
                    }

                    opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
                }

                // The two ways to ask for eager idempotency in the issue: a transactional handler gets it from
                // AutoApplyTransactions(Eager), a handler with no transaction from the second policy
                opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
                opts.Policies.AutoApplyIdempotencyOnNonTransactionalHandlers();

                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();

                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(Gh6306PlaceOrderHandler))
                    .IncludeType(typeof(Gh6306PingHandler));
            }).StartAsync();

        return (host, errors);
    }

    [Theory]
    [InlineData(Database.SqlServer, true)]
    [InlineData(Database.SqlServer, false)]
    // The control: PostgreSQL took the row with a NULL received_at
    [InlineData(Database.Postgresql, true)]
    [InlineData(Database.Postgresql, false)]
    public async Task invoke_an_ef_core_handler_with_eager_idempotency(Database database, bool wolverineMapped)
    {
        var (host, errors) = await startHostAsync(database, wolverineMapped);
        using var _ = host;

        var id = Guid.NewGuid();

        // Used to throw DuplicateIncomingEnvelopeException on SQL Server
        var tracked = await host.TrackActivity().Timeout(TimeSpan.FromMinutes(1))
            .InvokeMessageAndWaitAsync(new Gh6306PlaceOrder(id));

        errors.Messages.ShouldBeEmpty();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Gh6306DbContext>();
            (await db.Orders.SingleOrDefaultAsync(x => x.Id == id, TestContext.Current.CancellationToken))
                .ShouldNotBeNull();
        }

        var envelope = tracked.Executed.SingleEnvelope<Gh6306PlaceOrder>();
        (await handledRowReceivedAtAsync(database, envelope.Id)).ShouldBe(new[] { TransportConstants.UnknownDestination.ToString() });
    }

    [Theory]
    [InlineData(Database.SqlServer)]
    [InlineData(Database.Postgresql)]
    public async Task invoke_a_non_transactional_handler_with_idempotency(Database database)
    {
        var (host, errors) = await startHostAsync(database, true);
        using var _ = host;

        var tracked = await host.TrackActivity().Timeout(TimeSpan.FromMinutes(1))
            .InvokeMessageAndWaitAsync(new Gh6306Ping(Guid.NewGuid()));

        // PersistHandledAsync used to log "Error trying to mark message ... as handled" on SQL Server
        errors.Messages.ShouldBeEmpty();

        var envelope = tracked.Executed.SingleEnvelope<Gh6306Ping>();
        (await handledRowReceivedAtAsync(database, envelope.Id)).ShouldBe(new[] { TransportConstants.UnknownDestination.ToString() });
    }

    private static async Task<string[]> handledRowReceivedAtAsync(Database database, Guid envelopeId)
    {
        var sql =
            $"select {DatabaseConstants.ReceivedAt} from {SchemaName}.{DatabaseConstants.IncomingTable} where id = @id and status = '{EnvelopeStatus.Handled}'";
        var values = new List<string>();
        if (database == Database.Postgresql)
        {
            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("id", envelopeId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) values.Add(await reader.IsDBNullAsync(0) ? "NULL" : reader.GetString(0));
        }
        else
        {
            await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("id", envelopeId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) values.Add(await reader.IsDBNullAsync(0) ? "NULL" : reader.GetString(0));
        }

        return values.ToArray();
    }
}

/// <summary>
/// GH-6306. The eager idempotency check caught every exception and returned false, so any storage failure -- a NOT
/// NULL column, a lost connection, a timeout -- was reported as a duplicate message. Only the provider's unique key
/// violation means the inbox already holds the message; anything else has to fail the message with the real error.
/// </summary>
public class Bug_6306_storage_failure_in_the_eager_check_is_not_a_duplicate : IClassFixture<EFCorePersistenceContext>
{
    public Bug_6306_storage_failure_in_the_eager_check_is_not_a_duplicate(EFCorePersistenceContext context)
    {
        Host = context.theHost;
    }

    public IHost Host { get; }

    // SQL Server's message_type is varchar(250), so this envelope cannot be stored: a storage failure that is not
    // a duplicate
    private static Envelope unstorableEnvelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.MessageType = new string('x', 300);
        return envelope;
    }

    private async Task<(MessageContext context, DbContext dbContext, AsyncServiceScope scope)> enlistAsync(
        Envelope envelope, bool wolverineMapped)
    {
        var context = new MessageContext(Host.GetRuntime());
        context.ReadEnvelope(envelope, Substitute.For<IChannelCallback>());

        var scope = Host.Services.CreateAsyncScope();
        DbContext dbContext = wolverineMapped
            ? scope.ServiceProvider.GetRequiredService<SampleMappedDbContext>()
            : scope.ServiceProvider.GetRequiredService<ItemsDbContext>();

        // The EF Core transactional middleware has begun the transaction by the time the check runs
        await dbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await context.EnlistInOutboxAsync(new EfCoreEnvelopeTransaction(dbContext, context));

        return (context, dbContext, scope);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_storage_failure_surfaces_as_the_real_error(bool wolverineMapped)
    {
        var (context, _, scope) = await enlistAsync(unstorableEnvelope(), wolverineMapped);
        await using var _ = scope;

        var ex = await Should.ThrowAsync<Exception>(() =>
            context.AssertEagerIdempotencyAsync(TestContext.Current.CancellationToken));

        ex.ShouldNotBeOfType<DuplicateIncomingEnvelopeException>();

        // EF Core's SaveChangesAsync wraps it in a DbUpdateException; the raw ADO.Net branch throws it as is
        var sqlException = ex as SqlException ?? ex.InnerException as SqlException;
        sqlException.ShouldNotBeNull();
        sqlException.Number.ShouldNotBeOneOf(2627, 2601);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_real_duplicate_is_still_a_duplicate(bool wolverineMapped)
    {
        var envelope = ObjectMother.Envelope();

        var (first, firstContext, firstScope) = await enlistAsync(envelope, wolverineMapped);
        await using (firstScope)
        {
            await first.AssertEagerIdempotencyAsync(TestContext.Current.CancellationToken);
            await firstContext.Database.CurrentTransaction!.CommitAsync(TestContext.Current.CancellationToken);
        }

        envelope.WasPersistedInInbox = false;

        var (second, _, secondScope) = await enlistAsync(envelope, wolverineMapped);
        await using var _ = secondScope;

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(() =>
            second.AssertEagerIdempotencyAsync(TestContext.Current.CancellationToken));
    }
}

public record Gh6306PlaceOrder(Guid Id);

public record Gh6306Ping(Guid Id);

public class Gh6306Order
{
    public Guid Id { get; set; }
}

public static class Gh6306PlaceOrderHandler
{
    // Transactional through AutoApplyTransactions(IdempotencyStyle.Eager)
    public static void Handle(Gh6306PlaceOrder command, Gh6306DbContext db)
    {
        db.Orders.Add(new Gh6306Order { Id = command.Id });
    }
}

public static class Gh6306PingHandler
{
    // No DbContext, so no transaction: AutoApplyIdempotencyOnNonTransactionalHandlers() covers it
    public static void Handle(Gh6306Ping ping)
    {
    }
}

public class Gh6306DbContext(DbContextOptions<Gh6306DbContext> options) : DbContext(options)
{
    public DbSet<Gh6306Order> Orders => Set<Gh6306Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Gh6306Order>(map =>
        {
            map.ToTable("gh6306_orders", Bug_6306_invoke_with_eager_idempotency_on_sql_server.SchemaName);
            map.HasKey(x => x.Id);
        });
    }
}

internal sealed class Gh6306ErrorLog : ILoggerProvider, ILogger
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
            Messages.Enqueue(formatter(state, exception) + " " + exception);
        }
    }

    public void Dispose()
    {
    }
}
