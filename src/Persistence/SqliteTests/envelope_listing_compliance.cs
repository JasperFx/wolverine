using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Sqlite;

namespace SqliteTests;

[Collection("sqlite")]
public class envelope_listing_on_sqlite : EnvelopeListingCompliance, IAsyncDisposable
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(envelope_listing_on_sqlite));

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
