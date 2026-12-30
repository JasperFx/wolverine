using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Sqlite;

namespace SqliteTests.Sagas;

// GH-7095
[Collection("sqlite")]
public class saga_in_an_application_without_the_sqlite_package : SagaStorePackageReferenceCompliance, IAsyncDisposable
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(saga_in_an_application_without_the_sqlite_package));

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }
}
