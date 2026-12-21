using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace CoreTests;

/// <summary>
///     GH-6821. Every "what time is it now" read in the shipping Wolverine packages goes through the application's
///     <see cref="TimeProvider" /> (<c>DurabilitySettings.Clock</c>, or the registered provider in generated code), so a
///     test's <c>FakeTimeProvider</c> or Bobcat's shared clock moves all of Wolverine's time at once. A read of the
///     real clock that has a reason to stay carries a <c>// wall clock: why</c> comment on its line or in the comment
///     block directly above it. Deadlines on real I/O use the monotonic <c>TimeProvider.System.GetTimestamp()</c>,
///     which this scan does not flag.
/// </summary>
public class every_clock_read_goes_through_the_time_provider_6821
{
    private static readonly Regex WallClockRead = new(
        @"\bDateTime(Offset)?\s*\.\s*(UtcNow|Now|Today)\b|\bTimeProvider\s*\.\s*System\s*\.\s*Get(Utc|Local)Now\b",
        RegexOptions.Compiled);

    private const string Justification = "wall clock:";

    [Fact]
    public void no_unjustified_wall_clock_read_in_shipping_source()
    {
        var root = repositoryRoot();
        var offenders = new List<string>();

        foreach (var file in shippingSourceFiles(root))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//") || trimmed.StartsWith("*") || trimmed.StartsWith("/*")) continue;
                if (!WallClockRead.IsMatch(withoutTrailingComment(lines[i]))) continue;
                if (isJustified(lines, i)) continue;

                offenders.Add($"{Path.GetRelativePath(root, file)}:{i + 1}: {trimmed}");
            }
        }

        offenders.ShouldBeEmpty(
            "Read the application's clock (DurabilitySettings.Clock / the registered TimeProvider) instead, or say why " +
            $"not with a '// {Justification} <reason>' comment:{Environment.NewLine}" +
            string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void the_scan_sees_the_shipping_packages()
    {
        // Guards the guard: if the project discovery below ever stops matching, the scan above passes vacuously
        var files = shippingSourceFiles(repositoryRoot()).Select(x => x.Replace('\\', '/')).ToArray();
        files.ShouldContain(x => x.EndsWith("src/Wolverine/Envelope.cs"));
        files.ShouldContain(x => x.EndsWith("src/Persistence/Wolverine.RDBMS/DurabilityAgent.cs"));
        files.ShouldContain(x => x.EndsWith("src/Transports/RabbitMQ/Wolverine.RabbitMQ/Internal/RabbitMqTransport.cs"));
        files.ShouldNotContain(x => x.Contains("/src/Testing/"));
    }

    private static bool isJustified(string[] lines, int index)
    {
        if (lines[index].Contains(Justification, StringComparison.Ordinal)) return true;

        for (var j = index - 1; j >= 0 && lines[j].TrimStart().StartsWith("//"); j--)
        {
            if (lines[j].Contains(Justification, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    // Drops a trailing // comment, skipping the // of a "scheme://" inside a string
    private static string withoutTrailingComment(string line)
    {
        var index = line.IndexOf("//", StringComparison.Ordinal);
        while (index > 0 && line[index - 1] == ':')
        {
            index = line.IndexOf("//", index + 2, StringComparison.Ordinal);
        }

        return index < 0 ? line : line[..index];
    }

    private static IEnumerable<string> shippingSourceFiles(string root)
    {
        var src = Path.Combine(root, "src");
        var projects = Directory.EnumerateFiles(src, "*.*proj", SearchOption.AllDirectories)
            .Where(x => x.EndsWith(".csproj") || x.EndsWith(".fsproj"))
            .Where(isShippingProject)
            .Select(Path.GetDirectoryName)
            .ToArray();

        foreach (var directory in projects)
        {
            foreach (var file in Directory.EnumerateFiles(directory!, "*.*", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".cs") && !file.EndsWith(".fs")) continue;

                var relative = Path.GetRelativePath(directory!, file).Replace('\\', '/');
                if (relative.StartsWith("bin/") || relative.StartsWith("obj/") || relative.Contains("/Generated/") ||
                    relative.StartsWith("Internal/Generated/")) continue;

                // A file inside a nested project belongs to that project, which is judged on its own
                if (owningProjectDirectory(file) != directory) continue;

                yield return file;
            }
        }
    }

    private static readonly Dictionary<string, bool> HoldsProject = new();

    private static string? owningProjectDirectory(string file)
    {
        var directory = Path.GetDirectoryName(file);
        while (directory != null)
        {
            if (!HoldsProject.TryGetValue(directory, out var holds))
            {
                holds = Directory.EnumerateFiles(directory, "*.csproj").Any() ||
                        Directory.EnumerateFiles(directory, "*.fsproj").Any();
                HoldsProject[directory] = holds;
            }

            if (holds) return directory;
            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    // The packages Wolverine ships: Wolverine and Wolverine.*, outside the test and sample trees, minus test projects
    private static bool isShippingProject(string projectFile)
    {
        var name = Path.GetFileNameWithoutExtension(projectFile);
        if (name != "Wolverine" && !name.StartsWith("Wolverine.")) return false;
        if (name.Contains("Tests") || name.Contains("Fixture") || name.Contains("Contracts") ||
            name.Contains("Testing")) return false;

        var normalized = projectFile.Replace('\\', '/');
        if (normalized.Contains("/src/Testing/") || normalized.Contains("/src/Samples/")) return false;

        return !File.ReadAllText(projectFile).Contains("<IsPackable>false</IsPackable>");
    }

    private static string repositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "wolverine.slnx")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("Could not find the repository root (the directory holding wolverine.slnx)");
        return directory.FullName;
    }
}
