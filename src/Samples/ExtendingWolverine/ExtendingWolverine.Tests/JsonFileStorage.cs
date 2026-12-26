namespace ExtendingWolverine.Tests;

/// <summary>A new, empty JSON file that is deleted when the test is over</summary>
public sealed class JsonFileStorage : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"wolverine-json-{Guid.NewGuid():N}");

    public JsonFileStorage()
    {
        Directory.CreateDirectory(_directory);
    }

    public string FilePath => Path.Combine(_directory, "wolverine.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
