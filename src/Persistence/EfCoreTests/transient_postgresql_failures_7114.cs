using System.Collections.Concurrent;
using System.Data.Common;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace EfCoreTests;

/// <summary>
///     GH-7114. OnTransientPostgresqlFailure() in an application with EF Core on PostgreSQL and no Marten
/// </summary>
public class transient_postgresql_failures_7114
{
    private const string Schema = "gh7114_ef";

    [Fact]
    public void the_exceptions_ef_core_puts_around_a_failure()
    {
        var broken = new NpgsqlException("Exception while reading from stream", new IOException("reset"));
        var duplicate = new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);

        TransientPostgresqlFailure.Is(new DbUpdateException("saving", broken)).ShouldBeTrue();
        TransientPostgresqlFailure.Is(new RetryLimitExceededException("6 retries", new DbUpdateException("saving", broken)))
            .ShouldBeTrue();

        TransientPostgresqlFailure.Is(new DbUpdateException("saving", duplicate)).ShouldBeFalse();
        TransientPostgresqlFailure.Is(new DbUpdateConcurrencyException("someone else changed it")).ShouldBeFalse();
    }

    [Fact]
    public async Task a_message_whose_connection_was_ended_is_tried_again_and_handled_once()
    {
        var token = TestContext.Current.CancellationToken;
        await executeAsync(
            $"create schema if not exists {Schema}; drop table if exists {Schema}.parcels; create table {Schema}.parcels (id uuid primary key);");

        var connection = new EndsTheFirstConnection();
        var failures = new ConcurrentQueue<Exception>();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Services.AddDbContextWithWolverineIntegration<ParcelDbContext>(x =>
                    x.UseNpgsql(Servers.PostgresConnectionString).AddInterceptors(connection));
                opts.UseEntityFrameworkCoreTransactions();
                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();

                // Matches nothing, and only keeps what the next rule is about to be asked about
                opts.Policies.OnException(e =>
                {
                    failures.Enqueue(e);
                    return false;
                }).Discard();

                opts.Policies.OnTransientPostgresqlFailure()
                    .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds());

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ParcelHandler));
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(token);

        var id = Guid.NewGuid();
        var tracked = await host.TrackActivity().Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SendParcel(id));

        // EF Core met the failure while it was writing, and wrapped it. Without that, this would pass with a rule that
        // looks at the outermost exception only
        connection.Ended.ShouldBeTrue();
        failures.ShouldNotBeEmpty();
        failures.ShouldAllBe(x => !(x is NpgsqlException) && x.InnerException != null);
        ParcelHandler.Attempts[id].ShouldBe(2);

        // Handled once: one row, one cascaded message, and nothing in the dead letter queue
        (await executeAsync($"select count(*) from {Schema}.parcels where id = '{id}'")).ShouldBe(1L);
        tracked.Executed.MessagesOf<ParcelSent>().ShouldHaveSingleItem().Id.ShouldBe(id);
        ParcelHandler.Told.Count(x => x == id).ShouldBe(1);
        (await host.GetRuntime().Storage.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(), token)).TotalCount.ShouldBe(0);

        await host.StopAsync(token);
    }

    private static async Task<object?> executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Ends the connection of the first insert into the parcels table, and only that one, right before the insert is
    ///     sent. It does so from another connection, as an administrator or a failover would
    /// </summary>
    private class EndsTheFirstConnection : DbCommandInterceptor
    {
        private int _ended;

        public bool Ended => _ended == 1;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await endAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await endAsync(command);
            return result;
        }

        private async Task endAsync(DbCommand command)
        {
            if (!command.CommandText.Contains($"INSERT INTO {Schema}.parcels")) return;
            if (Interlocked.Exchange(ref _ended, 1) == 1) return;

            var pid = ((NpgsqlConnection)command.Connection!).ProcessID;
            (await executeAsync($"select pg_terminate_backend({pid}, 5000)")).ShouldBe(true);
        }
    }

    public class Parcel
    {
        public Guid Id { get; set; }
    }

    public class ParcelDbContext(DbContextOptions<ParcelDbContext> options) : DbContext(options)
    {
        public DbSet<Parcel> Parcels => Set<Parcel>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Parcel>(map =>
        {
            map.ToTable("parcels", Schema);
            map.HasKey(x => x.Id);
            map.Property(x => x.Id).HasColumnName("id");
        });
    }

    public record SendParcel(Guid Id);

    public record ParcelSent(Guid Id);

    [WolverineIgnore]
    public static class ParcelHandler
    {
        public static readonly ConcurrentDictionary<Guid, int> Attempts = new();
        public static readonly ConcurrentQueue<Guid> Told = new();

        public static ParcelSent Handle(SendParcel command, ParcelDbContext db)
        {
            Attempts.AddOrUpdate(command.Id, 1, (_, count) => count + 1);
            db.Parcels.Add(new Parcel { Id = command.Id });
            return new ParcelSent(command.Id);
        }

        public static void Handle(ParcelSent sent) => Told.Enqueue(sent.Id);
    }
}
