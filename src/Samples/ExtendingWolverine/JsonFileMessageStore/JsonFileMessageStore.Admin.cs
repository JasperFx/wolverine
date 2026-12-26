using Wolverine;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_admin

public partial class JsonFileMessageStore : IMessageStoreAdmin
{
    // Create or update the tables. There is nothing to migrate in a file that comes into being when it is first written
    public Task MigrateAsync() => Task.CompletedTask;

    public Task CheckConnectivityAsync(CancellationToken token) => _database.ReadAsync(_ => true, token);

    // Messages only! The nodes stay
    public Task ClearAllAsync()
    {
        return _database.TransactAsync(data =>
        {
            data.Incoming.Clear();
            data.Outgoing.Clear();
            data.DeadLetters.Clear();
        });
    }

    public Task RebuildAsync() => ClearAllAsync();

    public Task DeleteAllHandledAsync()
    {
        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Status == EnvelopeStatus.Handled);
        });
    }

    public Task<PersistedCounts> FetchCountsAsync()
    {
        return _database.ReadAsync(data => new PersistedCounts
        {
            Incoming = data.Incoming.Count(x => x.Status == EnvelopeStatus.Incoming),
            Scheduled = data.Incoming.Count(x => x.Status == EnvelopeStatus.Scheduled),
            Handled = data.Incoming.Count(x => x.Status == EnvelopeStatus.Handled),
            Outgoing = data.Outgoing.Count,
            DeadLetter = data.DeadLetters.Count
        });
    }

    public Task<IReadOnlyList<Envelope>> AllIncomingAsync()
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(
            data => data.Incoming.Select(x => x.ToEnvelope()).ToArray());
    }

    public Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(
            data => data.Outgoing.Select(x => x.ToEnvelope()).ToArray());
    }

    // Everybody lets go of everything. This is what a single node application starts with
    public Task ReleaseAllOwnershipAsync() => _database.TransactAsync(data => releaseOwnership(data, null));

    // One node does, when it shuts down
    public Task ReleaseAllOwnershipAsync(int ownerId)
    {
        return _database.TransactAsync(data => releaseOwnership(data, ownerId));
    }

    private static void releaseOwnership(StoredData data, int? ownerId)
    {
        foreach (var row in data.Incoming.Where(x => ownerId == null || x.OwnerId == ownerId))
        {
            row.OwnerId = TransportConstants.AnyNode;
        }

        foreach (var row in data.Outgoing.Where(x => ownerId == null || x.OwnerId == ownerId))
        {
            row.OwnerId = TransportConstants.AnyNode;
        }
    }
}

#endregion
