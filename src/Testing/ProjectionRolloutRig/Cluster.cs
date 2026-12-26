using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ProjectionRolloutRig;

/// <summary>
///     Starts, stops and kills node processes the way an orchestrator does: a deployment replaces them one by one, and a
///     node that dies is replaced with one of the current release.
/// </summary>
public class Cluster(int size, Action<string> log)
{
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private const int SigTerm = 15;

    private readonly SemaphoreSlim _changing = new(1);
    private readonly List<Pod> _pods = [];
    private int _number;

    public Release Release { get; private set; } = null!;
    public int Size { get; private set; } = size;

    public record Pod(string Name, Process Process, Release Release, Task<bool> Ready);

    public IReadOnlyList<Pod> Pods
    {
        get { lock (_pods) return _pods.ToArray(); }
    }

    /// <summary>
    ///     Replace every node, one more than there should be first and then an old one away. The same release again is what
    ///     a release does that has nothing to do with the projection.
    /// </summary>
    public async Task DeployAsync(Release release)
    {
        log($"deploy {release}");
        Release = release;

        var old = Pods;
        if (old.Count == 0)
        {
            var first = Enumerable.Range(0, Size).Select(_ => Start(release)).ToArray();
            foreach (var pod in first) await mustStart(pod);
        }

        foreach (var pod in old)
        {
            await _changing.WaitAsync();
            try
            {
                // Killed in the meantime, and then its replacement has the new release already
                if (!Pods.Contains(pod)) continue;

                await mustStart(Start(release));
                await StopAsync(pod);
            }
            finally
            {
                _changing.Release();
            }
        }

        log($"deployed {release}: {string.Join(", ", Pods.Select(x => x.Name))}");

        static async Task mustStart(Pod pod)
        {
            if (!await pod.Ready) throw new Exception($"{pod.Name} with release {pod.Release} did not start");
        }
    }

    /// <summary>Try a release that should be refused. True when it refused to start</summary>
    public async Task<bool> IsRefusedAsync(Release release)
    {
        var pod = Start(release);
        var ready = await pod.Ready;
        if (ready) await StopAsync(pod);
        else Forget(pod);
        return !ready;
    }

    public async Task ScaleAsync(int size)
    {
        log($"scale to {size}");
        await _changing.WaitAsync();
        try
        {
            Size = size;
            var starting = Enumerable.Range(0, Math.Max(0, size - Pods.Count)).Select(_ => Start(Release)).ToArray();
            foreach (var pod in starting) await pod.Ready;
            while (Pods.Count > size) await StopAsync(Pods[^1]);
        }
        finally
        {
            _changing.Release();
        }
    }

    public int Killed { get; private set; }

    public async Task KillRandomAsync()
    {
        await _changing.WaitAsync();
        try
        {
            var pods = Pods;
            var pod = pods[Random.Shared.Next(pods.Count)];
            log($"kill -9 {pod.Name}");
            pod.Process.Kill();
            Killed++;
            await pod.Process.WaitForExitAsync();
            Forget(pod);

            var next = Start(Release);
            await next.Ready;
        }
        finally
        {
            _changing.Release();
        }
    }

    public Pod Start(Release release)
    {
        var name = $"n{Interlocked.Increment(ref _number)}-{release.Version}";
        var info = new ProcessStartInfo("dotnet", [typeof(Cluster).Assembly.Location, "node"])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        info.Environment["ROLLOUT_NODE"] = name;
        info.Environment["ROLLOUT_RELEASE"] = release.ToString();
        info.Environment["DOTNET_gcServer"] = "0";

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = TextWriter.Synchronized(new StreamWriter(Path.Combine(Topology.RunDirectory, $"node-{name}.log")) { AutoFlush = true });
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data == "READY") ready.TrySetResult(true);
            output.WriteLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) output.WriteLine(e.Data); };
        process.Exited += (_, _) => ready.TrySetResult(false);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var pod = new Pod(name, process, release, ready.Task);
        lock (_pods) _pods.Add(pod);
        log($"started {name} ({release})");
        return pod;
    }

    /// <summary>SIGTERM, and SIGKILL after the grace period</summary>
    public async Task StopAsync(Pod pod)
    {
        log($"stop {pod.Name}");
        kill(pod.Process.Id, SigTerm);
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await pod.Process.WaitForExitAsync(grace.Token);
        }
        catch (OperationCanceledException)
        {
            log($"{pod.Name} did not stop within the grace period: kill -9");
            pod.Process.Kill();
        }

        Forget(pod);
    }

    public async Task StopAllAsync()
    {
        await Task.WhenAll(Pods.Select(StopAsync));
    }

    private void Forget(Pod pod)
    {
        lock (_pods) _pods.Remove(pod);
    }
}
