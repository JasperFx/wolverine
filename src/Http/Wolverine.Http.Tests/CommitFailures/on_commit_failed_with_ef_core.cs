using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Http.Tests.ErrorPolicies.EfCore;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Http.Tests.CommitFailures.EfCore;

// GH-6551. OnCommitFailed around an EF Core commit, for an endpoint and a message handler: a concurrent write makes
// SaveChangesAsync throw DbUpdateConcurrencyException

public record CountCarefully(Guid Id, string Who);

public record CountedCarefully(Guid Id, int Value);

public record CountingRefused(Guid Id, string Who);

public static class CountingMessagesHandler
{
    public static void Handle(CountedCarefully message)
    {
    }

    public static void Handle(CountingRefused message)
    {
    }
}

/// <summary>Lands a concurrent write between the read and the write when asked to</summary>
public static class ConcurrentCount
{
    public static int Remaining;

    public static void MaybeWriteUnderneath(Guid id)
    {
        if (Interlocked.Decrement(ref Remaining) < 0) return;

        using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"update {http_error_policies_on_ef_core.SchemaName}.counters set value = value + 100, version = version + 1 where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        cmd.ExecuteNonQuery();
    }
}

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class CountCarefullyEndpoint
{
    [WolverinePost("/commit-failures/ef/count")]
    [EmptyResponse]
    public static CountedCarefully Post(CountCarefully command, ErrorPolicyCounterDbContext db)
    {
        var counter = db.Counters.Single(x => x.Id == command.Id);
        ConcurrentCount.MaybeWriteUnderneath(command.Id);
        counter.Value++;
        counter.Version++;
        return new CountedCarefully(counter.Id, counter.Value);
    }

    public static (ProblemDetails, CountingRefused) OnCommitFailed(DbUpdateConcurrencyException e, CountCarefully command)
        => (new ProblemDetails { Status = 409, Title = "Counted by somebody else" },
            new CountingRefused(command.Id, command.Who));
}

public record CountCarefullyByMessage(Guid Id, string Who);

public static class CountCarefullyByMessageHandler
{
    public static CountedCarefully Handle(CountCarefullyByMessage command, ErrorPolicyCounterDbContext db)
    {
        var counter = db.Counters.Single(x => x.Id == command.Id);
        ConcurrentCount.MaybeWriteUnderneath(command.Id);
        counter.Value++;
        counter.Version++;
        return new CountedCarefully(counter.Id, counter.Value);
    }

    public static CountingRefused OnCommitFailed(DbUpdateConcurrencyException e, CountCarefullyByMessage command)
        => new(command.Id, command.Who);
}

public class on_commit_failed_with_ef_core : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                               create schema if not exists {http_error_policies_on_ef_core.SchemaName};
                               create table if not exists {http_error_policies_on_ef_core.SchemaName}.counters (id uuid primary key, value int not null, version int not null);
                               """;
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddDbContextWithWolverineIntegration<ErrorPolicyCounterDbContext>(x =>
            x.UseNpgsql(Servers.PostgresConnectionString));

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "on_commit_failed_ef_envelopes");
            opts.UseEntityFrameworkCoreTransactions();
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();

            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(CountingMessagesHandler))
                .IncludeType(typeof(CountCarefullyByMessageHandler));
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_with_ef_core).Assembly);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The EF Core OnCommitFailed endpoint", type => type == typeof(CountCarefullyEndpoint));
                q.Excludes.WithCondition("Not the EF Core OnCommitFailed endpoint",
                    type => type != typeof(CountCarefullyEndpoint));
            })));

        await ((IHost)theHost).ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private static async Task<Guid> newCounter()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"insert into {http_error_policies_on_ef_core.SchemaName}.counters (id, value, version) values (@id, 0, 0)";
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    public async Task an_endpoint_answers_a_failed_ef_core_commit_and_its_outbox_sends_nothing()
    {
        var id = await newCounter();
        Volatile.Write(ref ConcurrentCount.Remaining, 1);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                var result = await theHost.Scenario(x =>
                {
                    x.Post.Json(new CountCarefully(id, "http")).ToUrl("/commit-failures/ef/count");
                    x.StatusCodeShouldBe(409);
                });

                (await result.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("Counted by somebody else");
            }));

        tracked.Sent.MessagesOf<CountedCarefully>().ShouldNotContain(x => x.Id == id);
        tracked.Sent.MessagesOf<CountingRefused>().ShouldHaveSingleItem().Id.ShouldBe(id);
    }

    [Fact]
    public async Task a_message_handler_compensates_a_failed_ef_core_commit()
    {
        var id = await newCounter();
        Volatile.Write(ref ConcurrentCount.Remaining, 1);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new CountCarefullyByMessage(id, "message"));

        tracked.Sent.MessagesOf<CountedCarefully>().ShouldNotContain(x => x.Id == id);
        tracked.Sent.MessagesOf<CountingRefused>().ShouldHaveSingleItem().Who.ShouldBe("message");
    }
}
