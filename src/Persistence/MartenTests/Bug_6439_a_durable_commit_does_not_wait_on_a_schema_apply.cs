using System.Reflection;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core.Migrations;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace MartenTests;

/// <summary>
/// GH-6439. The durability chaos rig dead-lettered messages on "Timed out after 5s waiting for another thread in this
/// process to finish applying the schema for StorageFeatures" during a database pause. Wolverine marked each durable
/// inbox message handled with <c>QueueSqlCommand</c>, which reports Marten's <c>StorageFeatures</c> as its document
/// type. Applying the schema at startup does not mark that feature as checked, so the first commit in each process
/// ran a schema check behind Weasel's in-process migration lock, and a handler that found the lock held for more than
/// five seconds failed. Wolverine's statements now report <see cref="Envelope" />, which the startup apply covers, so
/// with the schema applied eagerly a commit never needs that lock.
/// </summary>
public class Bug_6439_a_durable_commit_does_not_wait_on_a_schema_apply
{
    [Fact]
    public async Task the_durable_inbox_mark_does_not_wait_on_the_migration_lock()
    {
        // Durable local queue: the commit carries the statements that mark the inbox row handled
        await handledWhileTheMigrationLockIsHeld(opts =>
        {
            opts.Discovery.IncludeType(typeof(Bug6439Handler));
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        }, id => new Bug6439Message(id), stores: true);
    }

    [Fact]
    public async Task the_eager_idempotency_commit_of_a_handler_that_saves_nothing_does_not_wait_on_the_migration_lock()
    {
        // Eager idempotency on a buffered queue: a handler that saves nothing still commits its Handled row, through a
        // no-op statement queued into its session
        await handledWhileTheMigrationLockIsHeld(opts =>
        {
            opts.Discovery.IncludeType(typeof(Bug6439SavesNothingHandler));
            opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
        }, id => new Bug6439SavesNothing(id), stores: false);
    }

    private static async Task handledWhileTheMigrationLockIsHeld(Action<WolverineOptions> configure,
        Func<Guid, object> message, bool stores)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
                configure(opts);

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "bug_6439";

                    // Runtime storage checks on, as in Development, with the schema applied eagerly at startup below
                    m.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
                    m.Schema.For<Bug6439Doc>();
                }).IntegrateWithWolverine();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.ResetResourceState();

        var store = host.Services.GetRequiredService<IDocumentStore>();

        // Another thread in this process applying a schema, stalled on a paused database: it holds Weasel's
        // in-process migration lock for longer than the five seconds anyone else will wait for it
        var migrationLock = inProcessMigrationLock(store.Storage.Database);
        (await migrationLock.WaitAsync(0, TestContext.Current.CancellationToken)).ShouldBeTrue();

        try
        {
            var id = Guid.NewGuid();
            var tracked = await host.TrackActivity()
                .Timeout(30.Seconds())
                .DoNotAssertOnExceptionsDetected()
                .SendMessageAndWaitAsync(message(id));

            tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
            tracked.Executed.Envelopes().Single().Message.ShouldBe(message(id));

            // Held throughout, so nothing above waited on it and then got it
            migrationLock.CurrentCount.ShouldBe(0);

            if (stores)
            {
                await using var session = store.QuerySession();
                (await session.LoadAsync<Bug6439Doc>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
            }
        }
        finally
        {
            migrationLock.Release();
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    // Weasel's DatabaseBase<TConnection>._migrateLocker, a TimedLock over a SemaphoreSlim. Both are internal, so this
    // fails loudly rather than passing vacuously if Weasel renames either
    private static SemaphoreSlim inProcessMigrationLock(object database)
    {
        var type = database.GetType();
        while (type != null && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DatabaseBase<>)))
        {
            type = type.BaseType;
        }

        type.ShouldNotBeNull();

        var timedLock = type.GetField("_migrateLocker", BindingFlags.NonPublic | BindingFlags.Instance)
            .ShouldNotBeNull().GetValue(database).ShouldNotBeNull();

        return timedLock.GetType().GetField("_toLock", BindingFlags.NonPublic | BindingFlags.Instance)
            .ShouldNotBeNull().GetValue(timedLock).ShouldBeOfType<SemaphoreSlim>();
    }
}

public record Bug6439Message(Guid Id);

public record Bug6439SavesNothing(Guid Id);

public class Bug6439Doc
{
    public Guid Id { get; set; }
}

public static class Bug6439Handler
{
    public static void Handle(Bug6439Message message, IDocumentSession session) =>
        session.Store(new Bug6439Doc { Id = message.Id });
}

public static class Bug6439SavesNothingHandler
{
    public static void Handle(Bug6439SavesNothing message, IDocumentSession session)
    {
        // Nothing to save; the session is what makes the handler transactional
    }
}
