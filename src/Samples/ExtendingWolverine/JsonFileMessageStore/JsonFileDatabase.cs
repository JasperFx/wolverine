using System.Text.Json;

namespace JsonFileMessageStore;

#region sample_json_file_database

/// <summary>
/// The "database": one JSON file, and a lock file beside it that serializes every transaction of every process.
/// Slow, and perfect for an example, because everything the message store does becomes plain LINQ over lists.
///
/// Nothing in this class knows about Wolverine. In a real message store it is the database's own client library
/// </summary>
public class JsonFileDatabase
{
    private readonly string _path;

    public JsonFileDatabase(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public string Name => Path.GetFileNameWithoutExtension(_path);

    /// <summary>
    /// Run a change against the data. Everything is saved, or nothing is when it throws
    /// </summary>
    public async Task<T> TransactAsync<T>(Func<StoredData, T> change, CancellationToken token = default)
    {
        await using var exclusive = await lockAsync(token);

        var data = await loadAsync(token);
        var result = change(data);

        // Written beside the real file first, so that a crash half way leaves the last good version in place
        var temporary = _path + ".tmp";
        await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(data), token);
        File.Move(temporary, _path, overwrite: true);

        return result;
    }

    public Task TransactAsync(Action<StoredData> change, CancellationToken token = default)
    {
        return TransactAsync(data =>
        {
            change(data);
            return true;
        }, token);
    }

    public async Task<T> ReadAsync<T>(Func<StoredData, T> query, CancellationToken token = default)
    {
        await using var exclusive = await lockAsync(token);
        return query(await loadAsync(token));
    }

    private async Task<StoredData> loadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return new StoredData();

        await using var stream = File.OpenRead(_path);
        return await JsonSerializer.DeserializeAsync<StoredData>(stream, cancellationToken: token) ?? new StoredData();
    }

    private async Task<FileStream> lockAsync(CancellationToken token)
    {
        while (true)
        {
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (e is not (DirectoryNotFoundException or PathTooLongException))
            {
                // Another node, or another thread of this one, is in its transaction
                await Task.Delay(Random.Shared.Next(1, 10), token);
            }
        }
    }
}

#endregion
