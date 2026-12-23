using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace EfCoreTests;

/// <summary>
///     GH-6910. When the COMMIT of a [Transactional] EF Core handler fails, the server has already ended the transaction,
///     and the rollback in the generated catch block threw "This NpgsqlTransaction has completed" over the top of the
///     original PostgresException, so neither the caller nor an error policy saw the real failure. GH-4239 guarded the
///     multi-tenanted path; this is the path without Wolverine-managed multi-tenancy. A deferred unique constraint makes
///     the COMMIT itself fail every time, without a race.
/// </summary>
[Collection("postgresql")]
public class failed_commit_is_not_masked_by_the_rollback_6910 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddDbContext<DeferredItemsDbContext6910>(o => o.UseNpgsql(Servers.PostgresConnectionString));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6910");
                opts.UseEntityFrameworkCoreTransactions();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AddDeferredItemHandler6910));

                // The commit's own failure is what a policy has to be able to match
                opts.OnException<PostgresException>(e => e.SqlState == PostgresErrorCodes.UniqueViolation).Discard();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        using var scope = _host.Services.CreateScope();

        // A deferred constraint is only checked by COMMIT, so the commit itself fails
        await scope.ServiceProvider.GetRequiredService<DeferredItemsDbContext6910>().Database.ExecuteSqlRawAsync("""
            drop table if exists gh6910_items;
            create table gh6910_items (id uuid primary key, name text not null unique deferrable initially deferred);
            """, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_caller_sees_the_original_postgres_exception()
    {
        var name = "invoke-" + Guid.NewGuid().ToString("N");
        await _host.InvokeMessageAndWaitAsync(new AddDeferredItem6910(name));

        var ex = await Should.ThrowAsync<PostgresException>(() =>
            _host.MessageBus().InvokeAsync(new AddDeferredItem6910(name), TestContext.Current.CancellationToken));

        ex.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task an_error_policy_on_the_postgres_exception_matches()
    {
        var name = "send-" + Guid.NewGuid().ToString("N");
        await _host.InvokeMessageAndWaitAsync(new AddDeferredItem6910(name));

        var session = await _host.TrackActivity(30.Seconds())
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new AddDeferredItem6910(name));

        session.Discarded.SingleMessage<AddDeferredItem6910>().Name.ShouldBe(name);
        session.MovedToErrorQueue.MessagesOf<AddDeferredItem6910>().ShouldBeEmpty();
    }
}

public record AddDeferredItem6910(string Name);

public static class AddDeferredItemHandler6910
{
    [Transactional]
    public static void Handle(AddDeferredItem6910 command, DeferredItemsDbContext6910 db)
    {
        db.Items.Add(new DeferredItem6910 { Id = Guid.NewGuid(), Name = command.Name });
    }
}

public class DeferredItem6910
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class DeferredItemsDbContext6910(DbContextOptions<DeferredItemsDbContext6910> options) : DbContext(options)
{
    public DbSet<DeferredItem6910> Items => Set<DeferredItem6910>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var item = modelBuilder.Entity<DeferredItem6910>();
        item.ToTable("gh6910_items");
        item.Property(x => x.Id).HasColumnName("id");
        item.Property(x => x.Name).HasColumnName("name");
    }
}
