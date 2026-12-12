using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace SqliteTests.Sagas;

// GH-6446: SQLite's lightweight saga storage refuses a saga without an id with the same LightweightSagaStorageException
// as PostgreSQL, SQL Server, MySQL and Oracle (GH-6203), not a bare InvalidOperationException
public class lightweight_saga_storage_without_an_id_6446
{
    [Fact]
    public async Task a_saga_started_without_an_id_is_refused_with_the_specific_exception()
    {
        using var database = Servers.CreateDatabase(nameof(lightweight_saga_storage_without_an_id_6446));

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<IdlessSaga6446>();
                opts.PersistMessagesWithSqlite(database.ConnectionString);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<LightweightSagaStorageException>(
            () => host.InvokeMessageAndWaitAsync(new StartIdlessSaga6446()));

        ex.ShouldBeAssignableTo<ArgumentOutOfRangeException>();
        ex.ParamName.ShouldBe("saga");
        ex.HelpLink.ShouldBe(WolverineErrorReference.For("lightweight-saga-storage-exception"));
        ex.Message.ShouldContain(LightweightSagaStorageException.MissingIdMessage);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record StartIdlessSaga6446;

public class IdlessSaga6446 : Saga
{
    public Guid Id { get; set; }

    // Never given an id
    public static IdlessSaga6446 Start(StartIdlessSaga6446 command) => new();
}
