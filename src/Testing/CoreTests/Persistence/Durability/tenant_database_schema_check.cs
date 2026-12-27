using CoreTests.Runtime;
using JasperFx;
using JasperFx.MultiTenancy;
using NSubstitute;
using Shouldly;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// The schema check of a tenant database takes many queries and a lock on that database. It is about the
/// database, so it runs once in a process, however many callers and tenants ask for the database at once.
/// </summary>
public class tenant_database_schema_check
{
    private readonly IMessageStore theDatabase = Substitute.For<IMessageStore>();
    private readonly ITenantedMessageSource theSource = Substitute.For<ITenantedMessageSource>();
    private readonly MultiTenantedMessageStore theStore;

    public tenant_database_schema_check()
    {
        var runtime = new MockWolverineRuntime();
        runtime.Options.AutoBuildMessageStorageOnStartup = AutoCreate.CreateOrUpdate;

        theSource.FindAsync("red").Returns(theDatabase);
        theSource.FindAsync("blue").Returns(theDatabase);

        theStore = new MultiTenantedMessageStore(Substitute.For<IMessageStore>(), runtime, theSource);
    }

    private int theNumberOfChecks => theDatabase.Admin.ReceivedCalls()
        .Count(x => x.GetMethodInfo().Name == nameof(IMessageStoreAdmin.MigrateAsync));

    [Fact]
    public async Task callers_at_the_same_time_share_one_check()
    {
        var check = new TaskCompletionSource();
        theDatabase.Admin.MigrateAsync().Returns(check.Task);

        // What a node does that stops with a queue full of messages for a tenant it has only just met
        var callers = Enumerable.Range(0, 50).Select(_ => theStore.GetDatabaseAsync("red").AsTask()).ToArray();

        callers.ShouldAllBe(x => !x.IsCompleted);

        check.SetResult();
        (await Task.WhenAll(callers)).ShouldAllBe(x => ReferenceEquals(x, theDatabase));
        theNumberOfChecks.ShouldBe(1);
    }

    [Fact]
    public async Task tenants_that_share_a_database_share_its_check()
    {
        (await theStore.GetDatabaseAsync("red")).ShouldBe(theDatabase);
        (await theStore.GetDatabaseAsync("blue")).ShouldBe(theDatabase);

        theNumberOfChecks.ShouldBe(1);
    }

    [Fact]
    public async Task a_check_that_fails_fails_for_everyone_who_waited_and_is_made_again_by_the_next()
    {
        var check = new TaskCompletionSource();
        theDatabase.Admin.MigrateAsync().Returns(check.Task, Task.CompletedTask);

        var callers = Enumerable.Range(0, 5).Select(_ => theStore.GetDatabaseAsync("red").AsTask()).ToArray();
        check.SetException(new InvalidOperationException("The database is down"));

        foreach (var caller in callers)
        {
            (await Should.ThrowAsync<InvalidOperationException>(caller)).Message.ShouldBe("The database is down");
        }

        (await theStore.GetDatabaseAsync("red")).ShouldBe(theDatabase);
        theNumberOfChecks.ShouldBe(2);
    }

    [Fact]
    public async Task a_database_left_behind_by_a_deregistered_tenant_is_checked_again_if_it_comes_back()
    {
        (await theStore.GetDatabaseAsync("red")).ShouldBe(theDatabase);
        theNumberOfChecks.ShouldBe(1);

        // "red" is deregistered and no live tenant uses its database. If the source hands the same store out again,
        // its database may have been dropped and created again since, so its tables are checked again
        theStore.EvictTenant("red", [theDatabase]);

        (await theStore.GetDatabaseAsync("blue")).ShouldBe(theDatabase);
        theNumberOfChecks.ShouldBe(2);
    }

    [Fact]
    public async Task migrating_everything_visits_a_shared_database_once()
    {
        theSource.AllActiveByTenant().Returns([
            new Assignment<IMessageStore>("red", theDatabase), new Assignment<IMessageStore>("blue", theDatabase)
        ]);

        await ((IMessageStoreAdmin)theStore).MigrateAsync(AutoCreate.CreateOrUpdate);
        theNumberOfChecks.ShouldBe(1);

        // And both tenants are known from then on
        await theStore.GetDatabaseAsync("red");
        await theStore.GetDatabaseAsync("blue");
        await theSource.DidNotReceive().FindAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task migrating_everything_on_request_always_checks()
    {
        theSource.AllActiveByTenant().Returns([new Assignment<IMessageStore>("red", theDatabase)]);

        await ((IMessageStoreAdmin)theStore).MigrateAsync();
        await ((IMessageStoreAdmin)theStore).MigrateAsync();

        theNumberOfChecks.ShouldBe(2);
    }
}
