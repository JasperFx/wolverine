using Fisher;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Fisher;

namespace FisherTests;

// GH-5671. Fisher's message store is the SQLite one, reached through IntegrateWithWolverine()
public class unknown_stored_message_types_on_fisher : UnknownStoredMessageTypesCompliance, IAsyncDisposable
{
    private readonly FisherTestDatabase _database = Servers.CreateDatabase("unknown_types_5671");

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddFisher(m => m.Connection(_database.ConnectionString)).IntegrateWithWolverine();
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }
}
