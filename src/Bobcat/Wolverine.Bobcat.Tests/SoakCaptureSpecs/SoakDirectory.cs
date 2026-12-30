using System.Text.Json.Nodes;
using Bobcat;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

/// <summary>
/// GH-7084. Puts this process inside a soak, as `bobcat soak` does for a worker: a directory in
/// <see cref="SoakCaptures.DirectoryVariable" />. The variable, the caps and the timeout belong to the process, so the
/// classes that use it are in one collection that runs beside nothing else.
/// </summary>
public sealed class SoakDirectory : IDisposable
{
    private readonly string? _before = Environment.GetEnvironmentVariable(SoakCaptures.DirectoryVariable);

    public SoakDirectory() => Environment.SetEnvironmentVariable(SoakCaptures.DirectoryVariable, Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"wolverine-soak-captures-{Guid.NewGuid():N}");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SoakCaptures.DirectoryVariable, _before);
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }

    /// <summary>
    /// Run <paramref name="steps" /> as one recorded attempt that has to fail, and read what was captured as it ended.
    /// </summary>
    public async Task<CapturedAttempt> FailAsync(Func<Task> steps)
    {
        var recording = await Recordings.RecordAsync(steps);
        (recording.Failure is not null || recording.FailureDescription is not null || recording.GatheredFailures() is not null)
            .ShouldBeTrue("the attempt passed, so nothing was captured");

        foreach (var directory in Directory.Exists(Path) ? Directory.GetDirectories(Path) : [])
        {
            if (SoakCaptures.Read(directory) is { } record && record.Identity == recording.Uid) return new CapturedAttempt(directory, record);
        }

        throw new ShouldAssertException($"Nothing was captured for {recording.Uid} in {Path}");
    }

    /// <summary>Run something outside a soak.</summary>
    public async Task OutsideASoakAsync(Func<Task> work)
    {
        Environment.SetEnvironmentVariable(SoakCaptures.DirectoryVariable, null);
        try
        {
            await work();
        }
        finally
        {
            Environment.SetEnvironmentVariable(SoakCaptures.DirectoryVariable, Path);
        }
    }

    /// <summary>Run something under caps or a timeout of its own.</summary>
    public static async Task WithAsync(SoakCaptureLimits? limits, TimeSpan? timeout, Func<Task> work)
    {
        var (limitsBefore, timeoutBefore) = (SoakCaptures.Limits, SoakCaptures.Timeout);
        SoakCaptures.Limits = limits ?? limitsBefore;
        SoakCaptures.Timeout = timeout ?? timeoutBefore;
        try
        {
            await work();
        }
        finally
        {
            SoakCaptures.Limits = limitsBefore;
            SoakCaptures.Timeout = timeoutBefore;
        }
    }
}

public sealed class CapturedAttempt(string directory, SoakCaptureRecord record)
{
    public SoakCaptureRecord Record { get; } = record;

    /// <summary>The files the capture wrote, without the capture.json that Bobcat writes itself.</summary>
    public IReadOnlyList<string> Files { get; } = Directory.GetFiles(directory).Select(x => System.IO.Path.GetFileName(x)!)
        .Where(x => x != SoakCaptures.RecordFile).Order().ToList();

    public JsonNode Read(string ending)
        => JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(directory, Files.Single(x => x.EndsWith(ending)))))!;

    public long Size(string file) => new FileInfo(System.IO.Path.Combine(directory, file)).Length;

    /// <summary>Everything the capture wrote, for "this is nowhere in it".</summary>
    public string AllText() => string.Join(Environment.NewLine, Files.Select(x => File.ReadAllText(System.IO.Path.Combine(directory, x))));
}

public static class CapturedJson
{
    public static string? Text(this JsonNode? node, string name) => node?[name]?.ToString();

    public static IReadOnlyList<JsonNode> Rows(this JsonNode? node, string name) => node?[name]?.AsArray().Select(x => x!).ToList() ?? [];

    public static IReadOnlyList<string> Lines(this JsonNode? node, string name) => node.Rows(name).Select(x => x.ToString()).ToList();
}

[CollectionDefinition(nameof(SoakCaptureCollection), DisableParallelization = true)]
public class SoakCaptureCollection : ICollectionFixture<SoakDirectory>;
