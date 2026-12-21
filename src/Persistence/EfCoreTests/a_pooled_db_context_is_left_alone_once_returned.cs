using IntegrationTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace EfCoreTests;

/// <summary>
/// A failed message is rolled back twice: by the generated handler, and again by <c>MessageContext.ClearAllAsync</c>
/// once the handler's scope is gone. A pooled DbContext is back in its pool by then, and the second rollback used to
/// end the transaction of whichever message had taken it out next. That message then lost its row, ran twice, or
/// failed with "The connection is already in state 'Executing'".
/// </summary>
public class a_pooled_db_context_is_left_alone_once_returned : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "ef_pooled_rollback");
                opts.UseEntityFrameworkCoreTransactions();

                // A pool of one, so the second message is certain to get the first one's DbContext
                opts.Services.AddPooledDbContextFactory<PooledRollbackDbContext>(
                    x => x.UseNpgsql(Servers.PostgresConnectionString), 1);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_late_rollback_does_not_touch_the_next_owners_transaction()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var factory = _host.Services.GetRequiredService<IDbContextFactory<PooledRollbackDbContext>>();

        var first = await factory.CreateDbContextAsync(cancellation);
        await first.Database.BeginTransactionAsync(cancellation);
        var firstTransaction = new EfCoreEnvelopeTransaction(first, new MessageContext(_host.GetRuntime()));
        await firstTransaction.RollbackAsync();
        await first.DisposeAsync();

        await using var second = await factory.CreateDbContextAsync(cancellation);
        second.ShouldBeSameAs(first);
        var current = await second.Database.BeginTransactionAsync(cancellation);

        await firstTransaction.RollbackAsync();

        second.Database.CurrentTransaction.ShouldBeSameAs(current);
        await current.CommitAsync(cancellation);
    }

    [Fact]
    public async Task its_owner_can_still_roll_it_back()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var factory = _host.Services.GetRequiredService<IDbContextFactory<PooledRollbackDbContext>>();

        // Taken out twice, so its id is no longer the one it was created with
        await (await factory.CreateDbContextAsync(cancellation)).DisposeAsync();
        await using var context = await factory.CreateDbContextAsync(cancellation);
        await context.Database.BeginTransactionAsync(cancellation);

        await new EfCoreEnvelopeTransaction(context, new MessageContext(_host.GetRuntime())).RollbackAsync();

        context.Database.CurrentTransaction.ShouldBeNull();
    }
}

public class PooledRollbackDbContext(DbContextOptions<PooledRollbackDbContext> options) : DbContext(options);
