using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common.IO;
using Serilog;

// GH-6983. A suite's run guard (src/TestRunGuards/TestRunGuard.cs) says on standard error when it waits for another run
// of the suite on the same database, and when that run finishes. Bobcat's supervisor shows none of a worker's output, so
// in a gate a waiting suite only looked like "0 in flight". Every worker of a gate is now told a file to append those
// lines to as well (WOLVERINE_RUN_GUARD_LOG), and the gate prints each line as it arrives.
sealed class RunGuardLog : IAsyncDisposable
{
    /// <summary>The same name as TestRunGuard.GateLogVariable, which the build cannot reference</summary>
    public const string Variable = "WOLVERINE_RUN_GUARD_LOG";

    private readonly string _path;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _tail;
    private long _offset;
    private string _partial = "";

    private RunGuardLog(string path)
    {
        _path = path;
        _tail = Task.Run(tailAsync);
    }

    public string Path => _path;

    /// <summary>A fresh file under artifacts/local-gate for one run of a gate, and the task that prints it</summary>
    public static RunGuardLog Start(AbsolutePath directory, string gateName)
    {
        directory.CreateDirectory();
        var path = directory / $"{gateName}.run-guards.log";
        File.WriteAllText(path, "");
        return new RunGuardLog(path);
    }

    /// <summary>A suite's worker environment with the variable added</summary>
    public IReadOnlyDictionary<string, string> EnvironmentFor(Dictionary<string, string> suiteEnvironment)
        => new Dictionary<string, string>(suiteEnvironment) { [Variable] = _path };

    private async Task tailAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            readNewLines();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        readNewLines();
    }

    private void readNewLines()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= _offset) return;

            stream.Seek(_offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var text = _partial + reader.ReadToEnd();
            _offset = stream.Length;

            var lines = text.Split('\n');
            _partial = lines[^1];
            for (var i = 0; i < lines.Length - 1; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length > 0) Log.Information("  [run guard] {Line}", line);
            }
        }
        catch (IOException)
        {
            // Read again on the next pass
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _tail;
        _stop.Dispose();
    }
}
