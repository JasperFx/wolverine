using System.Diagnostics;
using Xunit;

namespace IntegrationTests;

/// <summary>
///     Where a <see cref="RunLock" /> is taken, and so which runs it keeps apart.
/// </summary>
public enum RunLockScope
{
    /// <summary>
    ///     One run of the suite per server. For a suite that creates sibling databases (or schemas, or users) under
    ///     fixed, server-wide names, so two runs collide even when each is pointed at a database of its own.
    /// </summary>
    Server,

    /// <summary>
    ///     One run of the suite per database its connection string names. For a suite whose every name lives inside
    ///     that database, or is derived from it, so runs on different databases of one server never meet. SqlServerTests
    ///     is the one: its lanes run side by side on <c>wolverine_w0..N</c> of one SQL Server.
    /// </summary>
    Database
}

/// <summary>
///     GH-6363 / GH-6375: one run of a database-backed test suite at a time, so a second run started from another
///     worktree or session waits for the first instead of failing both at random. The suites own their database: schema
///     names are hard-coded and fixtures drop and recreate them, so two runs against one database clear each other's
///     tables, share each other's async daemons and assert on each other's rows.
///     <para>
///         Derive one per suite and register it with <c>[assembly: AssemblyFixture(typeof(...))]</c>. xUnit creates it
///         before the first test and disposes of it after the last, so the run holds its locks for its whole length.
///         Each lock is held by a session of its own on an unpooled connection, so the database releases it when the
///         process goes, however it goes: a killed run never leaves a lock behind.
///     </para>
///     <para>
///         The lock is keyed on the suite and the server (or the database, see <see cref="RunLockScope" />), so
///         different suites never wait for each other, and the Bobcat lanes and LocalGate units that give a suite a
///         server or database of its own find their lock free. CI runs each suite in a job of its own, on containers of
///         its own, where the lock is always free.
///     </para>
/// </summary>
public abstract class TestRunGuard : IAsyncLifetime
{
    /// <summary>
    ///     How long a run waits for another run of the suite before it gives up. Long enough for a whole local run of
    ///     the slowest guarded suite on one worker; past it, the other run is more likely stuck than busy.
    /// </summary>
    public static readonly TimeSpan DefaultMaximumWait = TimeSpan.FromMinutes(60);

    private readonly RunLock[] _locks;
    private readonly List<RunLock> _held = new();

    /// <param name="suite">The test project's name, which keys every lock.</param>
    /// <param name="locks">
    ///     One per server the suite works. Taken in this order and released in reverse, so two runs of one suite
    ///     can never each hold one of its locks while waiting for the other.
    /// </param>
    protected TestRunGuard(string suite, params RunLock[] locks)
    {
        Suite = suite;
        _locks = locks;
    }

    public string Suite { get; }

    public TimeSpan MaximumWait { get; init; } = DefaultMaximumWait;

    /// <summary>
    ///     Where a run says it is waiting. Standard error, so it shows under a test host's own output, and also the file
    ///     <see cref="GateLogVariable" /> names when a gate sets it (GH-6983), because a supervised gate shows none of a
    ///     worker's own output.
    /// </summary>
    public TextWriter Log { get; init; } = DefaultLog();

    /// <summary>
    ///     GH-6983. The environment variable LocalGate and ActorGate (build/LocalGate.cs) set on every worker: the file a
    ///     guard appends its waiting and finished lines to, which the gate prints as they arrive.
    /// </summary>
    public const string GateLogVariable = "WOLVERINE_RUN_GUARD_LOG";

    private static TextWriter DefaultLog()
    {
        var path = Environment.GetEnvironmentVariable(GateLogVariable);
        return string.IsNullOrWhiteSpace(path) ? Console.Error : new GateLogWriter(Console.Error, path.Trim());
    }

    /// <summary>Standard error, and every whole line appended to the gate's file as well</summary>
    private sealed class GateLogWriter(TextWriter inner, string path) : TextWriter
    {
        public override System.Text.Encoding Encoding => inner.Encoding;

        public override void Write(char value) => inner.Write(value);

        public override void WriteLine(string? value)
        {
            inner.WriteLine(value);
            appendToGate(value);
        }

        public override async Task WriteLineAsync(string? value)
        {
            await inner.WriteLineAsync(value);
            appendToGate(value);
        }

        private void appendToGate(string? value)
        {
            try
            {
                File.AppendAllText(path, $"[pid {Environment.ProcessId}] {value}{Environment.NewLine}");
            }
            catch (IOException)
            {
                // The gate's copy is a convenience: standard error still has the line
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The application lock or advisory lock name a lock takes for this suite.</summary>
    public string ResourceFor(RunLock runLock) => runLock.ResourceFor(Suite);

    public async ValueTask InitializeAsync()
    {
        foreach (var runLock in _locks)
        {
            await runLock.AcquireAsync(Suite, MaximumWait, Log);
            _held.Add(runLock);
        }
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _held.Count - 1; i >= 0; i--)
        {
            await _held[i].DisposeAsync();
        }

        _held.Clear();
    }
}

/// <summary>
///     One suite-wide lock on one database server, held by a session of its own for the length of a run. See
///     <see cref="TestRunGuard" />.
/// </summary>
public abstract class RunLock : IAsyncDisposable
{
    /// <summary>How long a single attempt waits on the server before the run checks how long it has been waiting.</summary>
    protected const int AttemptSeconds = 5;

    protected RunLock(RunLockScope scope)
    {
        Scope = scope;
    }

    public RunLockScope Scope { get; }

    /// <summary>The server, and the database when the lock is per database, for messages.</summary>
    public abstract string Describe();

    /// <summary>
    ///     The name the lock is taken under: the suite, and the database too when <see cref="Scope" /> is
    ///     <see cref="RunLockScope.Database" />. PolecatTests (GH-6363) takes <c>wolverine-tests:PolecatTests</c> the same
    ///     way.
    /// </summary>
    public string ResourceFor(string suite)
    {
        return Scope == RunLockScope.Server ? $"wolverine-tests:{suite}" : $"wolverine-tests:{suite}:{database()}";
    }

    /// <summary>The database the suite's connection string names, which keys a per-database lock.</summary>
    protected abstract string database();

    /// <summary>
    ///     Opens the lock's own session, unpooled, on a database every server of the kind has. The resource names the
    ///     session where the server can show it, so whoever waits can see which run holds the lock.
    /// </summary>
    protected abstract Task openAsync(string resource, CancellationToken token);

    /// <summary>
    ///     Asks for the lock, waiting up to <see cref="AttemptSeconds" /> on the server. True when this session holds it,
    ///     false when another session still does.
    /// </summary>
    protected abstract Task<bool> tryAcquireAsync(string resource, CancellationToken token);

    protected abstract ValueTask closeAsync();

    internal async Task AcquireAsync(string suite, TimeSpan maximumWait, TextWriter log)
    {
        var resource = ResourceFor(suite);
        var waiting = Stopwatch.StartNew();
        var reported = false;

        try
        {
            await openAsync(resource, CancellationToken.None);
            while (!await tryAcquireAsync(resource, CancellationToken.None))
            {
                if (waiting.Elapsed > maximumWait)
                {
                    throw new TimeoutException(
                        $"Another {suite} run has held {Describe()} for more than {maximumWait.TotalMinutes} minutes. " +
                        $"Two runs of {suite} on one server work the same schemas and fail each other (GH-6375); find the other run, " +
                        $"or give this one a server or database of its own.");
                }

                if (!reported)
                {
                    await log.WriteLineAsync(
                        $"{suite}: another {suite} run is using {Describe()}. Waiting for it to finish (GH-6375).");
                    reported = true;
                }
            }
        }
        catch
        {
            await closeAsync();
            throw;
        }

        if (reported)
        {
            await log.WriteLineAsync($"{suite}: the other run finished after {waiting.Elapsed:g}; starting.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Closing the unpooled connection ends the session and releases the lock with it
        await closeAsync();
        GC.SuppressFinalize(this);
    }
}
