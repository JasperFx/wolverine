using System.Diagnostics;

namespace RavenDbTests;

/// <summary>
/// Where the embedded RavenDB test server keeps its data and temp files: a folder of its own per test process,
/// deleted when that process exits.
///
/// The test driver runs every database in memory (--RunInMemory=true), but an in-memory Voron database still
/// backs itself with scratch files, and the server writes them under its data directory and temp path. Left at
/// their defaults, those were bin/.../RavenDB/Databases and RavenDBServer/Temp, shared by every run, and nothing
/// removed them: the server is killed at process exit (GracefulShutdownTimeout is zero, see
/// <see cref="DatabaseFixture"/>), and Bobcat's supervisor kills workers that linger. A worktree that had run the
/// gate a few dozen times held ~122 GB there and filled the disk.
/// </summary>
internal static class RavenTestServerDirectory
{
    // Under the test output, so a worktree's runs stay in its own bin/ and go with it. RavenDbTests and
    // RavenDbTests.LeaderElection each have their own.
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "RavenDB", "runs");

    /// <summary>
    /// Creates this process's folder, deletes it again at process exit, and first deletes any folder left by a
    /// test process that is no longer running (one that was killed before its exit handler ran).
    /// </summary>
    public static string CreateForThisProcess()
    {
        sweepAbandonedRuns();

        var directory = Path.Combine(Root, Environment.ProcessId.ToString());

        // Anything already here belongs to an earlier process with the same id, which has exited
        deleteQuietly(directory);
        Directory.CreateDirectory(directory);

        // The embedded server is shut down from AssemblyLoadContext.Unloading, which .NET raises before
        // AppDomain.ProcessExit, so by the time this runs the server process has been told to die
        AppDomain.CurrentDomain.ProcessExit += (_, _) => deleteQuietly(directory);

        return directory;
    }

    private static void sweepAbandonedRuns()
    {
        if (!Directory.Exists(Root)) return;

        foreach (var directory in Directory.GetDirectories(Root))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var processId)) continue;
            if (processId == Environment.ProcessId) continue;
            if (isRunning(processId)) continue;

            deleteQuietly(directory);
        }
    }

    private static bool isRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // No process with that id
            return false;
        }
        catch (Exception)
        {
            // Can't tell, so leave its folder alone
            return true;
        }
    }

    private static void deleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception)
        {
            // Best effort: whatever is left is swept by the next run once this process is gone
        }
    }
}
