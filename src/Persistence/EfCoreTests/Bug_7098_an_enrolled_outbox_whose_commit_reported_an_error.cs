using System.Collections.Concurrent;
using System.Data.Common;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace EfCoreTests;

/// <summary>
/// GH-7098. An application that uses <see cref="IDbContextOutbox" /> outside a message handler can lose the reply to a commit
/// that went through, too. The messages were stored by that commit under this live node's ownership and went with the
/// request, so nothing sent them before the stale outbox sweep, an hour later by default.
/// </summary>
public class Bug_7098_an_enrolled_outbox_whose_commit_reported_an_error : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        LosesTheReplyInterceptor.Next = LostReply.None;

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"create schema if not exists {EnrolledItem.Schema}; create table if not exists {EnrolledItem.Schema}.items (id uuid primary key);";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

                // The envelopes are written by the DbContext's own SaveChangesAsync()
                opts.Services.AddDbContextWithWolverineIntegration<MappedEnrolledDbContext>(x =>
                    x.UseNpgsql(Servers.PostgresConnectionString).AddInterceptors(new LosesTheReplyInterceptor()));

                // The outbox opens a transaction itself, and writes the envelopes with plain ADO.NET
                opts.Services.AddDbContext<UnmappedEnrolledDbContext>(x =>
                    x.UseNpgsql(Servers.PostgresConnectionString).AddInterceptors(new LosesTheReplyInterceptor()));

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, EnrolledItem.Schema);
                opts.UseEntityFrameworkCoreTransactions();
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.Policies.UseDurableInboxOnAllListeners();

                opts.PublishMessage<EnrolledHop>().ToPostgresqlQueue(EnrolledItem.Schema);
                opts.ListenToPostgresqlQueue(EnrolledItem.Schema);

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(EnrolledHopHandler));
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        LosesTheReplyInterceptor.Next = LostReply.None;
        await theHost.StopAsync(TestContext.Current.CancellationToken);
        theHost.Dispose();
    }

    public enum OutboxKind
    {
        // IDbContextOutbox<T>, with a mapped and with an unmapped DbContext
        TypedMapped,
        TypedUnmapped,

        // IDbContextOutbox and Enroll()
        EnrolledMapped,
        EnrolledUnmapped
    }

    // The outbox, the DbContext in it, and how it commits
    private static (IMessageBus Bus, DbContext Db, Func<Task> SaveAsync) outboxFor(OutboxKind kind,
        IServiceProvider services)
    {
        var token = TestContext.Current.CancellationToken;
        switch (kind)
        {
            case OutboxKind.TypedMapped:
            {
                var outbox = services.GetRequiredService<IDbContextOutbox<MappedEnrolledDbContext>>();
                return (outbox, outbox.DbContext, () => outbox.SaveChangesAndFlushMessagesAsync(token));
            }
            case OutboxKind.TypedUnmapped:
            {
                var outbox = services.GetRequiredService<IDbContextOutbox<UnmappedEnrolledDbContext>>();
                return (outbox, outbox.DbContext, () => outbox.SaveChangesAndFlushMessagesAsync(token));
            }
            default:
            {
                DbContext dbContext = kind == OutboxKind.EnrolledMapped
                    ? services.GetRequiredService<MappedEnrolledDbContext>()
                    : services.GetRequiredService<UnmappedEnrolledDbContext>();
                var outbox = services.GetRequiredService<IDbContextOutbox>();
                outbox.Enroll(dbContext);
                return (outbox, dbContext, () => outbox.SaveChangesAndFlushMessagesAsync(token));
            }
        }
    }

    private static async Task publishAsync(IMessageBus bus, Guid id)
    {
        await bus.PublishAsync(new EnrolledHop(id, "hop 1"));
        await bus.PublishAsync(new EnrolledHop(id, "hop 2"));
        await bus.PublishAsync(new EnrolledLocalHop(id, "local"));
    }

    [Theory]
    [InlineData(OutboxKind.TypedMapped)]
    [InlineData(OutboxKind.TypedUnmapped)]
    [InlineData(OutboxKind.EnrolledMapped)]
    [InlineData(OutboxKind.EnrolledUnmapped)]
    public async Task the_messages_it_stored_are_delivered_once(OutboxKind kind)
    {
        var id = Guid.NewGuid();

        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var (bus, db, saveAsync) = outboxFor(kind, scope.ServiceProvider);
            db.Add(new EnrolledItem { Id = id });
            await publishAsync(bus, id);

            LosesTheReplyInterceptor.Next = LostReply.AfterTheCommit;
            await Should.ThrowAsync<LostReplyException>(saveAsync);
        }

        (await itemExistsAsync(id)).ShouldBeTrue();
        await assertDeliveredOnceAsync(id);
    }

    [Theory]
    [InlineData(OutboxKind.TypedMapped)]
    [InlineData(OutboxKind.EnrolledUnmapped)]
    public async Task nothing_is_sent_for_a_commit_that_really_failed(OutboxKind kind)
    {
        var id = Guid.NewGuid();

        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var (bus, db, saveAsync) = outboxFor(kind, scope.ServiceProvider);
            db.Add(new EnrolledItem { Id = id });
            await publishAsync(bus, id);

            LosesTheReplyInterceptor.Next = LostReply.InsteadOfTheCommit;
            await Should.ThrowAsync<LostReplyException>(saveAsync);
        }

        (await SpecAssert.ContinuallyAsync(() => receivedFor(id).Length == 0, 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await itemExistsAsync(id)).ShouldBeFalse();
        (await theHost.GetRuntime().Storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
    }

    // The same outbox has its messages checked after the first failure, and sends them itself after the second save
    [Theory]
    [InlineData(OutboxKind.TypedMapped)]
    [InlineData(OutboxKind.EnrolledUnmapped)]
    public async Task an_outbox_that_is_saved_again_after_a_failure_sends_its_messages_once(OutboxKind kind)
    {
        var id = Guid.NewGuid();
        var taken = new EnrolledItem { Id = Guid.NewGuid() };

        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var other = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<MappedEnrolledDbContext>>();
            other.DbContext.Add(new EnrolledItem { Id = taken.Id });
            await other.SaveChangesAndFlushMessagesAsync(TestContext.Current.CancellationToken);
        }

        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var (bus, db, saveAsync) = outboxFor(kind, scope.ServiceProvider);
            db.Add(new EnrolledItem { Id = id });
            db.Add(taken);
            await publishAsync(bus, id);

            await Should.ThrowAsync<DbUpdateException>(saveAsync);

            db.Entry(taken).State = EntityState.Detached;
            await saveAsync();
        }

        (await itemExistsAsync(id)).ShouldBeTrue();
        await assertDeliveredOnceAsync(id);
    }

    // The recovery sent them, and the application still has them in its outbox
    [Fact]
    public async Task an_outbox_that_is_flushed_after_its_messages_were_recovered_does_not_send_them_again()
    {
        var id = Guid.NewGuid();

        await using var scope = theHost.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<MappedEnrolledDbContext>>();
        outbox.DbContext.Add(new EnrolledItem { Id = id });
        await publishAsync(outbox, id);

        LosesTheReplyInterceptor.Next = LostReply.AfterTheCommit;
        await Should.ThrowAsync<LostReplyException>(() =>
            outbox.SaveChangesAndFlushMessagesAsync(TestContext.Current.CancellationToken));
        await assertDeliveredOnceAsync(id);

        var tracked = await theHost.TrackActivity().ExecuteAndWaitAsync(_ => outbox.FlushOutgoingMessagesAsync());

        tracked.Sent.AllMessages().ShouldBeEmpty();
        await assertDeliveredOnceAsync(id);
    }

    private static string[] receivedFor(Guid id)
    {
        return EnrolledHopHandler.Received.Where(x => x.Id == id).Select(x => x.Name).Order().ToArray();
    }

    private async Task<bool> itemExistsAsync(Guid id)
    {
        await using var scope = theHost.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UnmappedEnrolledDbContext>().Items
            .AnyAsync(x => x.Id == id, TestContext.Current.CancellationToken);
    }

    private async Task assertDeliveredOnceAsync(Guid id)
    {
        string[] expected = ["hop 1", "hop 2", "local"];
        var storage = theHost.GetRuntime().Storage;

        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (receivedFor(id).Length >= expected.Length &&
                (await storage.Admin.FetchCountsAsync()).Outgoing == 0) break;

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        receivedFor(id).ShouldBe(expected);
        (await storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);

        // And not a second time, by a later check or recovery
        (await SpecAssert.ContinuallyAsync(() => receivedFor(id).Length == expected.Length, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    public class EnrolledItem
    {
        public const string Schema = "gh7098_ef";

        public Guid Id { get; set; }
    }

    public abstract class EnrolledDbContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<EnrolledItem> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EnrolledItem>(map =>
            {
                map.ToTable("items", EnrolledItem.Schema);
                map.HasKey(x => x.Id);
                map.Property(x => x.Id).HasColumnName("id");
            });
        }
    }

    public class MappedEnrolledDbContext(DbContextOptions<MappedEnrolledDbContext> options)
        : EnrolledDbContext(options);

    public class UnmappedEnrolledDbContext(DbContextOptions<UnmappedEnrolledDbContext> options)
        : EnrolledDbContext(options);

    public enum LostReply
    {
        None,
        AfterTheCommit,
        InsteadOfTheCommit
    }

    public class LostReplyException() : Exception("The commit may have applied, but its reply was lost");

    /// <summary>Fails the next commit, ahead of the COMMIT or after it</summary>
    public class LosesTheReplyInterceptor : DbTransactionInterceptor
    {
        public static volatile LostReply Next;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Next != LostReply.InsteadOfTheCommit) return ValueTask.FromResult(result);

            Next = LostReply.None;
            throw new LostReplyException();
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Next != LostReply.AfterTheCommit) return Task.CompletedTask;

            Next = LostReply.None;
            throw new LostReplyException();
        }
    }

    public record EnrolledHop(Guid Id, string Name);

    public record EnrolledLocalHop(Guid Id, string Name);

    public static class EnrolledHopHandler
    {
        public static readonly ConcurrentBag<(Guid Id, string Name)> Received = new();

        public static void Handle(EnrolledHop message) => Received.Add((message.Id, message.Name));

        public static void Handle(EnrolledLocalHop message) => Received.Add((message.Id, message.Name));
    }
}
