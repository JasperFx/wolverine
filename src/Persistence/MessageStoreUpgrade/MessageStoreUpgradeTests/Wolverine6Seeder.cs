using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MessageStoreUpgrade;

/// <summary>
/// What the 6.x seeder wrote, by envelope id
/// </summary>
public class SeedResult
{
    public Guid[] ScheduledGrouped { get; set; } = [];
    public Guid[] ScheduledUngrouped { get; set; } = [];
    public Guid[] ScheduledNotices { get; set; } = [];
    public Guid[] ScheduledDue { get; set; } = [];
    public Guid[] ScheduledWrapped { get; set; } = [];
    public Guid[] Incoming { get; set; } = [];
    public Guid[] Outgoing { get; set; } = [];
    public Guid[] DeadLetters { get; set; } = [];
    public Guid NodeId { get; set; }
    public int NodeNumber { get; set; }
    public string Version { get; set; } = "";

    /// <summary>The far future scheduled messages, none of which runs during a test</summary>
    public Guid[] FarScheduled => [..ScheduledGrouped, ..ScheduledUngrouped, ..ScheduledNotices, ..ScheduledWrapped];
}

/// <summary>
/// GH-6209. Builds the Wolverine6StoreSeeder console (the published Wolverine 6.x packages, see its project file) once
/// per 6.x version per test process, and runs it out of process against a store
/// </summary>
public static class Wolverine6Seeder
{
    /// <summary>
    /// GH-6211. The first 6.x release whose message store migrations are add-only (GH-6137), so a node on it leaves what
    /// 7.0 added to the store alone
    /// </summary>
    public const string AddOnlyRelease = "6.67.1";

    private static readonly SemaphoreSlim _buildLock = new(1, 1);
    private static readonly Dictionary<string, string> _assemblies = new();

    /// <summary>
    /// The 6.x release the seeder is built on: WOLVERINE6_VERSION, else the project's default
    /// </summary>
    public static string? RequestedVersion => Environment.GetEnvironmentVariable("WOLVERINE6_VERSION") is { Length: > 0 } v
        ? v.Trim()
        : null;

    public static async Task<SeedResult> SeedAsync(string store, string connectionString, string schema,
        int outboundPort, params string[] extra)
    {
        return await runAsync(["seed", store, connectionString, schema, "--outbound-port", outboundPort.ToString(), ..extra]);
    }

    public static async Task<SeedResult> RestartAsync(string store, string connectionString, string schema,
        int outboundPort, params string[] extra)
    {
        return await runAsync(["restart", store, connectionString, schema, "--outbound-port", outboundPort.ToString(), ..extra]);
    }

    /// <summary>
    /// A node on the 6.x release <paramref name=version /> starting against the store, whatever release seeded it
    /// </summary>
    public static async Task<SeedResult> RestartOnAsync(string version, string store, string connectionString,
        string schema, int outboundPort, params string[] extra)
    {
        return await runAsync(["restart", store, connectionString, schema, "--outbound-port", outboundPort.ToString(), ..extra],
            version);
    }

    private static async Task<SeedResult> runAsync(string[] arguments, string? version = null)
    {
        var assembly = await builtAssemblyAsync(version ?? RequestedVersion);
        var (exitCode, output) = await runProcessAsync("dotnet", [assembly, ..arguments], TimeSpan.FromMinutes(3));

        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"The Wolverine 6.x seeder failed with exit code {exitCode}:{Environment.NewLine}{output}");
        }

        var line = output.Split('\n').LastOrDefault(x => x.StartsWith("SEEDER-RESULT "))
                   ?? throw new InvalidOperationException($"The Wolverine 6.x seeder wrote no result:{Environment.NewLine}{output}");

        return JsonSerializer.Deserialize<SeedResult>(line["SEEDER-RESULT ".Length..].Trim(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private static string seederDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Persistence", "MessageStoreUpgrade", "Wolverine6StoreSeeder");
            if (File.Exists(Path.Combine(candidate, "Wolverine6StoreSeeder.csproj"))) return candidate;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not find src/Persistence/MessageStoreUpgrade/Wolverine6StoreSeeder above " +
                                            AppContext.BaseDirectory);
    }

    /// <summary>Build the seeder on a 6.x version the first time any test needs it in this process</summary>
    private static async Task<string> builtAssemblyAsync(string? version)
    {
        await _buildLock.WaitAsync();
        try
        {
            var key = version ?? "default";
            if (!_assemblies.TryGetValue(key, out var assembly))
            {
                assembly = await buildAsync(version);
                _assemblies[key] = assembly;
            }

            return assembly;
        }
        finally
        {
            _buildLock.Release();
        }
    }

    private static async Task<string> buildAsync(string? version)
    {
        var directory = seederDirectory();
        var project = Path.Combine(directory, "Wolverine6StoreSeeder.csproj");
        var key = version ?? "default";
        var output = Path.Combine(directory, "bin", "upgrade-tests", key);

        // Each 6.x version restores and compiles in its own intermediate folder, so building one never leaves the
        // other's restore behind
        var intermediate = Path.Combine(directory, "obj", "upgrade-tests", key) + Path.DirectorySeparatorChar;

        // Another test process may be building it at the same time (a supervised retry, a second suite)
        Directory.CreateDirectory(Path.Combine(directory, "obj"));
        await using var buildLock = await takeLockAsync(Path.Combine(directory, "obj", "upgrade-tests.lock"));

        string[] arguments =
            ["build", project, "-c", "Release", "-o", output, "-nodeReuse:false", $"-p:BaseIntermediateOutputPath={intermediate}"];
        if (version != null) arguments = [..arguments, $"-p:Wolverine6Version={version}"];

        var (exitCode, log) = await runProcessAsync("dotnet", arguments, TimeSpan.FromMinutes(8));
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Building the Wolverine 6.x seeder failed:{Environment.NewLine}{log}");
        }

        return Path.Combine(output, "Wolverine6StoreSeeder.dll");
    }

    private static async Task<FileStream> takeLockAsync(string path)
    {
        var deadline = DateTime.UtcNow.AddMinutes(10);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> runProcessAsync(string fileName, string[] arguments,
        TimeSpan timeout)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        // A nested build reusing MSBuild server nodes can hang, and must not inherit the test host's environment
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_ENVIRONMENT"] = "Production";

        using var process = Process.Start(info)!;
        var output = new StringBuilder();
        var stdout = pumpAsync(process.StandardOutput, output);
        var stderr = pumpAsync(process.StandardError, output);

        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} did not finish within {timeout}:{Environment.NewLine}{output}");
        }

        await Task.WhenAll(stdout, stderr);
        return (process.ExitCode, output.ToString());
    }

    private static async Task pumpAsync(StreamReader reader, StringBuilder output)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (output) output.AppendLine(line);
        }
    }
}
