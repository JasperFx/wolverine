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

    /// <param name="store">One of the message stores a recovery pass sweeps</param>
    /// <param name="listenedStores">
    ///     Every message store the queue listens through. A tenant's store can share the main database under another name
    ///     than the main store's: the queue then has a listener for each of the two names on the same table, and the rows
    ///     there carry either address, while a recovery pass sweeps that database only once
    /// </param>
    public IReadOnlyList<Uri> For(IMessageStore store, Func<IEnumerable<IMessageStore>> listenedStores)
    {
        if (_addresses.TryFind(store.Name, out var addresses)) return addresses;

        var all = new List<Uri> { _queueAddress };
        add(all, store.Name);
        foreach (var other in listenedStores())
        {
            if (other.Name != store.Name && other.Uri == store.Uri) add(all, other.Name);
        }

        addresses = all.ToArray();

        // Unlocked: an entry lost to a concurrent write is only built again on a later pass
        _addresses = _addresses.AddOrUpdate(store.Name, addresses);

        return addresses;
    }

    private void add(List<Uri> addresses, string databaseName)
    {
        var address = _databaseAddress(databaseName);
        if (!addresses.Contains(address)) addresses.Add(address);
    }
}
