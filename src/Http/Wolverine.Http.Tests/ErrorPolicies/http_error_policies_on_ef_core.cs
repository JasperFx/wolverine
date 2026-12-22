using System.ComponentModel.DataAnnotations;
using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies.EfCore;

// GH-6575. An EF Core optimistic concurrency failure, DbUpdateConcurrencyException, retried on a fresh DbContext

public class ErrorPolicyCounter
{
    public Guid Id { get; set; }
    public int Value { get; set; }

    [ConcurrencyCheck] public int Version { get; set; }
}

public class ErrorPolicyCounterDbContext(DbContextOptions<ErrorPolicyCounterDbContext> options) : DbContext(options)
{
    public DbSet<ErrorPolicyCounter> Counters => Set<ErrorPolicyCounter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ErrorPolicyCounter>(x =>
        {
            x.ToTable("counters", http_error_policies_on_ef_core.SchemaName);
            x.HasKey(c => c.Id);
            x.Property(c => c.Id).HasColumnName("id");
            x.Property(c => c.Value).HasColumnName("value");
            x.Property(c => c.Version).HasColumnName("version");
        });
    }
}

public record IncrementErrorPolicyCounter(Guid Id);

public record ErrorPolicyCounterIncremented(Guid Id, int Value);

public static class ErrorPolicyCounterIncrementedHandler
{
    public static void Handle(ErrorPolicyCounterIncremented message)
    {
    }
}

/// <summary>
///     How many more times the endpoint lets someone else change the counter between its read and its write
/// </summary>
public static class ConcurrentCounterWriter
{
    public static int Remaining;
}

// [WolverineIgnore]: it needs its store at discovery, so only the host built for it maps it
[WolverineIgnore]
public static class IncrementErrorPolicyCounterEndpoint
{
    [RetryNow(typeof(DbUpdateConcurrencyException), 0, 0)]
    [WolverinePost("/error-policies/ef/counters/increment")]
    [EmptyResponse]
    public static ErrorPolicyCounterIncremented Post(IncrementErrorPolicyCounter command,
        ErrorPolicyCounterDbContext db)
    {
        var counter = db.Counters.Single(x => x.Id == command.Id);

        if (Interlocked.Decrement(ref ConcurrentCounterWriter.Remaining) >= 0)
        {
            // Someone else's write lands between this read and this write
            using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"update {http_error_policies_on_ef_core.SchemaName}.counters set value = value + 100, version = version + 1 where id = @id";
            cmd.Parameters.AddWithValue("id", command.Id);
            cmd.ExecuteNonQuery();
        }

        counter.Value++;
        counter.Version++;

        return new ErrorPolicyCounterIncremented(counter.Id, counter.Value);
    }
}

public class http_error_policies_on_ef_core : IAsyncLifetime
{
    public const string SchemaName = "http_error_policies_ef";

    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                               drop schema if exists {SchemaName} cascade;
                               create schema {SchemaName};
                               create table {SchemaName}.counters (id uuid primary key, value int not null, version int not null);
                               """;
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddDbContextWithWolverineIntegration<ErrorPolicyCounterDbContext>(x =>
            x.UseNpgsql(Servers.PostgresConnectionString));

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName + "_envelopes");
            opts.UseEntityFrameworkCoreTransactions();
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ErrorPolicyCounterIncrementedHandler));
            opts.Discovery.IncludeAssembly(typeof(http_error_policies_on_ef_core).Assembly);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            // GH-6879. These tests are about what a retry does, not about the retry budget. A request's first
            // attempt on a cold host builds the endpoint's code and the store's, which alone can take longer than
            // the default 2 seconds on a busy CI runner, and then nothing is retried
            opts.RetryBudget = TimeSpan.FromMinutes(1);

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The EF Core error policy endpoint",
                    type => type == typeof(IncrementErrorPolicyCounterEndpoint));
                q.Excludes.WithCondition("Not the EF Core error policy endpoint",
                    type => type != typeof(IncrementErrorPolicyCounterEndpoint));
            });
        }));

        await ((IHost)theHost).ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<Guid> newCounter()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"insert into {SchemaName}.counters (id, value, version) values (@id, 0, 0)";
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<int> valueOf(Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select value from {SchemaName}.counters where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<ITrackedSession> increment(Guid id, int concurrentWrites, int status)
    {
        Volatile.Write(ref ConcurrentCounterWriter.Remaining, concurrentWrites);

        return await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                try
                {
                    await theHost.Scenario(x =>
                    {
                        x.Post.Json(new IncrementErrorPolicyCounter(id)).ToUrl("/error-policies/ef/counters/increment");
                        x.StatusCodeShouldBe(status);
                    });
                }
                catch (Exception) when (status == 500)
                {
                    // The test server may throw the escaped exception rather than answer 500
                }
            }));
    }

    [Fact]
    public async Task a_lost_concurrency_check_is_retried_on_a_fresh_db_context()
    {
        var id = await newCounter();

        var tracked = await increment(id, 1, 204);

        // The concurrent write, and the retried increment read on top of it
        (await valueOf(id)).ShouldBe(101);

        // The failed attempt's cascaded message never left its outbox
        tracked.Sent.MessagesOf<ErrorPolicyCounterIncremented>().Where(x => x.Id == id)
            .ShouldHaveSingleItem().Value.ShouldBe(101);
    }

    [Fact]
    public async Task once_the_retries_are_used_up_the_exception_escapes_and_nothing_is_sent()
    {
        var id = await newCounter();

        var tracked = await increment(id, 3, 500);

        (await valueOf(id)).ShouldBe(300);
        tracked.Sent.MessagesOf<ErrorPolicyCounterIncremented>().ShouldNotContain(x => x.Id == id);
    }
}
