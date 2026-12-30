using System.Collections.Concurrent;
using System.Data.Common;
using Alba;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Marten.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Weasel.Storage;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Http.Tests.CommitFailures.LostReplies;

public enum CommitOutcome
{
    Applied,

    /// <summary>The server committed, but the client got an error, as when the connection drops ahead of the reply</summary>
    AppliedThenFailed,

    RolledBack
}

public record LostReplyCommand(Guid Id, CommitOutcome Outcome);

public record LostReplyHop(Guid Id, string Name);

public record LostReplyLocalHop(Guid Id, string Name);

public class LostReplyException() : Exception("The commit may have applied, but its reply was lost");

public class LostReplyDocument
{
    public Guid Id { get; set; }
}

public static class LostReplyHandler
{
    public static readonly ConcurrentBag<(Guid Id, string Name)> Received = new();

    public static OutgoingMessages MessagesFor(LostReplyCommand command) =>
    [
        new LostReplyHop(command.Id, "hop 1"),
        new LostReplyHop(command.Id, "hop 2"),
        new LostReplyLocalHop(command.Id, "local")
    ];

    public static void Handle(LostReplyHop message) => Received.Add((message.Id, message.Name));

    public static void Handle(LostReplyLocalHop message) => Received.Add((message.Id, message.Name));
}

/// <summary>
/// Marten runs AfterCommitAsync straight after the COMMIT, ahead of the session listener with Wolverine's flush
/// </summary>
public class LosesTheReply(CommitOutcome outcome) : ITransactionParticipant
{
    public Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        return outcome == CommitOutcome.RolledBack ? throw new LostReplyException() : Task.CompletedTask;
    }

    public Task AfterCommitAsync(CancellationToken token)
    {
        return outcome == CommitOutcome.AppliedThenFailed ? throw new LostReplyException() : Task.CompletedTask;
    }
}

[WolverineIgnore]
public static class LostReplyMartenEndpoint
{
    [WolverinePost("/gh7098/marten")]
    [EmptyResponse]
    public static OutgoingMessages Post(LostReplyCommand command, IDocumentSession session)
    {
        Write(command, session);
        return LostReplyHandler.MessagesFor(command);
    }

    internal static void Write(LostReplyCommand command, IDocumentSession session)
    {
        session.Store(new LostReplyDocument { Id = command.Id });
        ((ITransactionParticipantRegistrar)session).AddTransactionParticipant(new LosesTheReply(command.Outcome));
    }
}

[WolverineIgnore]
public static class LostReplyAnsweredMartenEndpoint
{
    [WolverinePost("/gh7098/marten/answered")]
    [EmptyResponse]
    public static OutgoingMessages Post(LostReplyCommand command, IDocumentSession session)
    {
        LostReplyMartenEndpoint.Write(command, session);
        return LostReplyHandler.MessagesFor(command);
    }

    public static ProblemDetails OnCommitFailed(LostReplyException e)
        => new() { Status = 503, Title = "Ask again later" };
}

public class LostReplyDbContext(DbContextOptions<LostReplyDbContext> options) : DbContext(options)
{
    public const string Schema = "gh7098_http_ef";

    public DbSet<LostReplyDocument> Documents { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LostReplyDocument>(map =>
        {
            map.ToTable("documents", Schema);
            map.HasKey(x => x.Id);
            map.Property(x => x.Id).HasColumnName("id");
        });
    }
}

/// <summary>Fails the next commit of a <see cref="LostReplyDbContext" />, ahead of the COMMIT or after it</summary>
public class LosesTheReplyInterceptor : DbTransactionInterceptor
{
    public static volatile CommitOutcome Next;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Next != CommitOutcome.RolledBack) return ValueTask.FromResult(result);

        Next = CommitOutcome.Applied;
        throw new LostReplyException();
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (Next != CommitOutcome.AppliedThenFailed) return Task.CompletedTask;

        Next = CommitOutcome.Applied;
        throw new LostReplyException();
    }
}

[WolverineIgnore]
public static class LostReplyEfCoreEndpoint
{
    [WolverinePost("/gh7098/ef")]
    [EmptyResponse]
    public static OutgoingMessages Post(LostReplyCommand command, LostReplyDbContext dbContext)
    {
        dbContext.Documents.Add(new LostReplyDocument { Id = command.Id });
        LosesTheReplyInterceptor.Next = command.Outcome;
        return LostReplyHandler.MessagesFor(command);
    }
}

/// <summary>
/// GH-7098. The commit of an HTTP endpoint can apply on the server and still fail on the client. Its outgoing messages were
/// stored by that commit under this live node's ownership, and went with the failed request: nothing sent them before
/// the stale outbox sweep, an hour later by default. GH-7091 is the same for a message handler.
/// </summary>
public class outgoing_messages_of_a_commit_that_reported_an_error_7098 : IAsyncLifetime
{
    private const string MartenSchema = "gh7098_http";

    private static readonly Type[] theEndpoints =
    [
        typeof(LostReplyMartenEndpoint), typeof(LostReplyAnsweredMartenEndpoint), typeof(LostReplyEfCoreEndpoint)
    ];

    private IAlbaHost theHost = null!;

    public ValueTask InitializeAsync()
    {
        LosesTheReplyInterceptor.Next = CommitOutcome.Applied;
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        LosesTheReplyInterceptor.Next = CommitOutcome.Applied;
        if (theHost != null) await theHost.DisposeAsync();
    }

    private Task startMartenHostAsync()
    {
        return startHostAsync(MartenSchema, typeof(IDocumentSession), (builder, _) =>
        {
            builder.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = MartenSchema;
                    m.DisableNpgsqlLogging = true;
                })
                .UseLightweightSessions()
                .IntegrateWithWolverine(x => x.MessageStorageSchemaName = MartenSchema);
        });
    }

    private async Task startEfCoreHostAsync(TransactionMiddlewareMode mode)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"create schema if not exists {LostReplyDbContext.Schema}; create table if not exists {LostReplyDbContext.Schema}.documents (id uuid primary key);";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await startHostAsync(LostReplyDbContext.Schema, typeof(LostReplyDbContext), (builder, opts) =>
        {
            builder.Services.AddDbContextWithWolverineIntegration<LostReplyDbContext>(x =>
                x.UseNpgsql(Servers.PostgresConnectionString).AddInterceptors(new LosesTheReplyInterceptor()));

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, LostReplyDbContext.Schema);
            opts.UseEntityFrameworkCoreTransactions(mode);
        });
    }

    private async Task startHostAsync(string queue, Type unitOfWork,
        Action<WebApplicationBuilder, WolverineOptions> configure)
    {
        // Only the endpoints of the persistence this host has
        var endpoints = theEndpoints
            .Where(x => x.GetMethod("Post")!.GetParameters().Any(p => p.ParameterType == unitOfWork))
            .ToArray();

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

            configure(builder, opts);

            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            opts.Policies.UseDurableInboxOnAllListeners();

            opts.PublishMessage<LostReplyHop>().ToPostgresqlQueue(queue);
            opts.ListenToPostgresqlQueue(queue);

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LostReplyHandler));
            opts.Discovery.IncludeAssembly(typeof(LostReplyHandler).Assembly);

            opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app =>
        {
            // The same answer whatever environment the tests run in
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                try
                {
                    await next(context);
                }
                catch (LostReplyException)
                {
                    context.Response.StatusCode = 500;
                }
            });

            app.MapWolverineEndpoints(opts => opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("A GH-7098 endpoint", type => endpoints.Contains(type));
                q.Excludes.WithCondition("Not a GH-7098 endpoint", type => !endpoints.Contains(type));
            }));
        });
    }

    private Task postAsync(string url, LostReplyCommand command, int statusCode)
    {
        return theHost.Scenario(x =>
        {
            x.Post.Json(command).ToUrl(url);
            x.StatusCodeShouldBe(statusCode);
        });
    }

    private static string[] receivedFor(LostReplyCommand command)
    {
        return LostReplyHandler.Received.Where(x => x.Id == command.Id).Select(x => x.Name).Order().ToArray();
    }

    private async Task assertDeliveredOnceAsync(LostReplyCommand command)
    {
        string[] expected = ["hop 1", "hop 2", "local"];
        var storage = theHost.GetRuntime().Storage;

        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (receivedFor(command).Length >= expected.Length &&
                (await storage.Admin.FetchCountsAsync()).Outgoing == 0) break;

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        receivedFor(command).ShouldBe(expected);
        (await storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);

        // And not a second time, by a later check or recovery
        (await SpecAssert.ContinuallyAsync(() => receivedFor(command).Length == expected.Length, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    private async Task assertNothingIsSentAsync(LostReplyCommand command)
    {
        (await SpecAssert.ContinuallyAsync(() => receivedFor(command).Length == 0, 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await theHost.GetRuntime().Storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
    }

    private async Task<bool> storedByMartenAsync(LostReplyCommand command)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return await session.LoadAsync<LostReplyDocument>(command.Id, TestContext.Current.CancellationToken) != null;
    }

    private async Task<bool> storedByEfCoreAsync(LostReplyCommand command)
    {
        await using var scope = theHost.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<LostReplyDbContext>();
        return await dbContext.Documents.AnyAsync(x => x.Id == command.Id, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("/gh7098/marten", CommitOutcome.Applied, 204)]
    [InlineData("/gh7098/marten", CommitOutcome.AppliedThenFailed, 500)]
    // OnCommitFailed answers, after it discarded the failed unit of work's messages
    [InlineData("/gh7098/marten/answered", CommitOutcome.AppliedThenFailed, 503)]
    public async Task the_messages_a_marten_endpoint_committed_are_delivered_once(string url, CommitOutcome outcome,
        int statusCode)
    {
        await startMartenHostAsync();

        var command = new LostReplyCommand(Guid.NewGuid(), outcome);
        await postAsync(url, command, statusCode);

        (await storedByMartenAsync(command)).ShouldBeTrue();
        await assertDeliveredOnceAsync(command);
    }

    [Theory]
    [InlineData("/gh7098/marten", 500)]
    [InlineData("/gh7098/marten/answered", 503)]
    public async Task nothing_is_sent_when_the_commit_of_a_marten_endpoint_really_failed(string url, int statusCode)
    {
        await startMartenHostAsync();

        var command = new LostReplyCommand(Guid.NewGuid(), CommitOutcome.RolledBack);
        await postAsync(url, command, statusCode);

        (await storedByMartenAsync(command)).ShouldBeFalse();
        await assertNothingIsSentAsync(command);
    }

    [Theory]
    [InlineData(TransactionMiddlewareMode.Eager, CommitOutcome.Applied, 204)]
    [InlineData(TransactionMiddlewareMode.Eager, CommitOutcome.AppliedThenFailed, 500)]
    [InlineData(TransactionMiddlewareMode.Lightweight, CommitOutcome.Applied, 204)]
    [InlineData(TransactionMiddlewareMode.Lightweight, CommitOutcome.AppliedThenFailed, 500)]
    public async Task the_messages_an_ef_core_endpoint_committed_are_delivered_once(TransactionMiddlewareMode mode,
        CommitOutcome outcome, int statusCode)
    {
        await startEfCoreHostAsync(mode);

        var command = new LostReplyCommand(Guid.NewGuid(), outcome);
        await postAsync("/gh7098/ef", command, statusCode);

        (await storedByEfCoreAsync(command)).ShouldBeTrue();
        await assertDeliveredOnceAsync(command);
    }

    [Theory]
    [InlineData(TransactionMiddlewareMode.Eager)]
    [InlineData(TransactionMiddlewareMode.Lightweight)]
    public async Task nothing_is_sent_when_the_commit_of_an_ef_core_endpoint_really_failed(
        TransactionMiddlewareMode mode)
    {
        await startEfCoreHostAsync(mode);

        var command = new LostReplyCommand(Guid.NewGuid(), CommitOutcome.RolledBack);
        await postAsync("/gh7098/ef", command, 500);

        (await storedByEfCoreAsync(command)).ShouldBeFalse();
        await assertNothingIsSentAsync(command);
    }
}
