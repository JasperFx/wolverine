using ImTools;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-7159. The addresses a database queue's inbox rows can carry in each database, for a queue with a database per
/// tenant (SQL Server, MySQL, Oracle and SQLite). One listener sits at the queue's address, and the listener of each
/// database underneath it stamps that database's own address on what it receives, so a single node listener's own inbox
/// recovery has to look for both. Built once per database and read without a lock after that, because a recovery loop
/// asks on every pass.
/// </summary>
internal sealed class PerDatabaseInboxAddresses
{
    private readonly Uri _queueAddress;
    private readonly Func<string, Uri> _databaseAddress;
    private ImHashMap<string, Uri[]> _addresses = ImHashMap<string, Uri[]>.Empty;

    /// <param name="queueAddress">The queue's own address</param>
    /// <param name="databaseAddress">The address the queue's listener of the named database stamps on its rows</param>
    public PerDatabaseInboxAddresses(Uri queueAddress, Func<string, Uri> databaseAddress)
    {
        _queueAddress = queueAddress;
        _databaseAddress = databaseAddress;
    }

    public IReadOnlyList<Uri> For(IMessageStore store)
    {
        if (_addresses.TryFind(store.Name, out var addresses)) return addresses;

        var databaseAddress = _databaseAddress(store.Name);
        addresses = databaseAddress == _queueAddress ? [_queueAddress] : [_queueAddress, databaseAddress];

        // Unlocked: an entry lost to a concurrent write is only built again on a later pass
        _addresses = _addresses.AddOrUpdate(store.Name, addresses);

        return addresses;
    }
}
