namespace FolderTransport;

#region sample_folder_queue_client

/// <summary>
/// One message a consumer has claimed. The receipt is what settles it later
/// </summary>
public record FolderDelivery(string Receipt, byte[] Body);

/// <summary>
/// The "message broker". A queue is a directory with a sub directory per state, and a message is one file:
///
///   ready/{due time in ticks}-{message id}.msg      waiting for a consumer, not visible before its due time
///   claimed/{claim id}.{original file name}         held by one consumer, under a lease
///   errors/{...}.msg                                the dead letter queue
///   writing/{...}                                   half written files nobody else looks at
///
/// Nothing in this class knows about Wolverine. In a real transport it is the broker's own client library
/// </summary>
public class FolderQueue
{
    private const string Extension = ".msg";

    private readonly string _ready;
    private readonly string _claimed;
    private readonly string _errors;
    private readonly string _writing;

    public FolderQueue(string directory)
    {
        Directory = directory;
        _ready = Path.Combine(directory, "ready");
        _claimed = Path.Combine(directory, "claimed");
        _errors = Path.Combine(directory, "errors");
        _writing = Path.Combine(directory, "writing");
    }

    public string Directory { get; }

    private string[] stateDirectories => [_ready, _claimed, _errors, _writing];

    public bool Exists() => stateDirectories.All(System.IO.Directory.Exists);

    public void Create()
    {
        foreach (var directory in stateDirectories) System.IO.Directory.CreateDirectory(directory);
    }

    public void Delete()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
    }

    public void Purge()
    {
        foreach (var file in stateDirectories.Where(System.IO.Directory.Exists)
                     .SelectMany(System.IO.Directory.EnumerateFiles))
        {
            File.Delete(file);
        }
    }

    public int CountReady() => count(_ready);
    public int CountErrors() => count(_errors);

    private static int count(string directory) =>
        System.IO.Directory.Exists(directory) ? System.IO.Directory.EnumerateFiles(directory).Count() : 0;

    /// <summary>
    /// Publish a message. It becomes visible in one atomic step, so a consumer can never read half of one
    /// </summary>
    public Task PublishAsync(Guid id, byte[] body, DateTimeOffset due) => writeAsync(_ready, id, body, due);

    public Task PublishErrorAsync(Guid id, byte[] body, DateTimeOffset failedAt) =>
        writeAsync(_errors, id, body, failedAt);

    private async Task writeAsync(string directory, Guid id, byte[] body, DateTimeOffset time)
    {
        var temporary = Path.Combine(_writing, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(temporary, body);

        // A fixed width time makes "sorted by name" mean "sorted by due time"
        File.Move(temporary, Path.Combine(directory, $"{time.UtcTicks:D19}-{id:N}{Extension}"), overwrite: true);
    }

    /// <summary>
    /// Claim up to <paramref name="maximum" /> messages that are due. Any number of consumers can call this at once
    /// </summary>
    public async Task<IReadOnlyList<FolderDelivery>> ReceiveAsync(int maximum, DateTimeOffset now,
        CancellationToken token)
    {
        var deliveries = new List<FolderDelivery>();

        foreach (var file in System.IO.Directory.GetFiles(_ready, "*" + Extension).Order(StringComparer.Ordinal))
        {
            if (deliveries.Count == maximum || token.IsCancellationRequested) break;

            var name = Path.GetFileName(file);
            if (long.Parse(name.AsSpan(0, 19)) > now.UtcTicks) break;

            var receipt = Path.Combine(_claimed, $"{Guid.NewGuid():N}.{name}");
            try
            {
                // Start the lease, then claim. The rename is atomic: exactly one consumer wins it
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                File.Move(file, receipt);
            }
            catch (FileNotFoundException)
            {
                continue; // Another consumer was faster
            }

            deliveries.Add(new FolderDelivery(receipt, await File.ReadAllBytesAsync(receipt, CancellationToken.None)));
        }

        return deliveries;
    }

    /// <summary>Settle a delivery for good. Harmless when its lease has been lost or it is already settled</summary>
    public void Acknowledge(string receipt) => File.Delete(receipt);

    /// <summary>Extend the lease. False when it was already lost</summary>
    public bool TryRenewLease(string receipt)
    {
        try
        {
            File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Move a delivery nobody can read to the dead letters, byte for byte</summary>
    public void Reject(string receipt) => File.Move(receipt, Path.Combine(_errors, originalName(receipt)), true);

    /// <summary>
    /// Put back whatever a crashed consumer was holding. Any consumer may do this on behalf of the others
    /// </summary>
    public void ReleaseExpiredLeases(TimeSpan leaseDuration)
    {
        foreach (var receipt in System.IO.Directory.GetFiles(_claimed))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(receipt) + leaseDuration > DateTime.UtcNow) continue;

                File.Move(receipt, Path.Combine(_ready, originalName(receipt)), true);
            }
            catch (FileNotFoundException)
            {
                // Settled, or released by somebody else, in the meantime
            }
        }
    }

    // {claim id}.{original file name}
    private static string originalName(string receipt) => Path.GetFileName(receipt)[33..];
}

#endregion
