using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. What <see cref="CritterStackHostExtensions.CaptureSoakFailures" /> registers with Bobcat, once for every host
/// that opted in: when an attempt fails in a soak, up to three JSON files for each host still running.
/// </summary>
internal sealed partial class SoakFailureCapture : ISoakCapture
{
    internal const string NotesFile = "left-out.json";

    internal static readonly SoakFailureCapture Instance = new();

    private readonly Lock _lock = new();
    private readonly List<CapturedHost> _hosts = [];

    private sealed record CapturedHost(IServiceProvider Services, bool IncludeData);

    private sealed record Section(string Name, bool IncludeData, Func<CaptureFile, Task<bool>> WriteAsync);

    public static bool InSoak => Environment.GetEnvironmentVariable(SoakCaptures.DirectoryVariable) is { Length: > 0 };

    public bool IsCapturing(IServiceProvider services)
    {
        lock (_lock) return _hosts.Any(x => ReferenceEquals(x.Services, services));
    }

    public void Add(IHost host, bool includeData)
    {
        var services = host.Services;
        lock (_lock)
        {
            var known = _hosts.RemoveAll(x => ReferenceEquals(x.Services, services)) > 0;
            _hosts.Add(new CapturedHost(services, includeData));
            if (known) return;
        }

        services.GetService<IHostApplicationLifetime>()?.ApplicationStopped.Register(() =>
        {
            lock (_lock) _hosts.RemoveAll(x => ReferenceEquals(x.Services, services));
        });

        // In this order: see SoakAttempt.Listen
        SoakCaptures.Register(this);
        SoakAttempt.Listen();
    }

    public async Task Capture(SoakCaptureContext context, CancellationToken cancellation)
    {
        // Finished well before Bobcat gives up on it, which would lose the note of what is missing and skip the
        // suite's other captures
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(SoakCaptures.Timeout * 0.8);
        var perRead = TimeSpan.FromSeconds(Math.Min(5, SoakCaptures.Timeout.TotalSeconds / 6));

        var attempt = SoakAttempt.For(context.Identity);
        CapturedHost[] hosts;
        lock (_lock) hosts = _hosts.OrderBy(x => attempt?.Used(x.Services) == true ? 0 : 1).ToArray();

        var notes = new List<string>();
        if (hosts.Length == 0) notes.Add("everything: no host that called CaptureSoakFailures() was still running when the attempt failed");

        var elsewhere = attempt?.Documents.Count(x => !hosts.Any(h => ReferenceEquals(h.Services, x.Services))) ?? 0;
        if (elsewhere > 0) notes.Add($"{elsewhere} documents the attempt touched through a host that is not one of those captured");

        var sections = sectionsOf(hosts, attempt, perRead, notes, deadline.Token);
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            if (deadline.IsCancellationRequested)
            {
                notes.Add($"{section.Name}: the capture ran out of time");
                continue;
            }

            var written = context.Files.Where(x => x.Omitted is null).ToList();
            // One place kept for the notes
            if (written.Count >= SoakCaptures.Limits.MaxFiles - 1)
            {
                notes.Add($"{section.Name}: over the {SoakCaptures.Limits.MaxFiles}-file cap");
                continue;
            }

            try
            {
                var file = new CaptureFile(new
                {
                    specification = context.Identity ?? context.Test,
                    // wall clock: read beside the logs of the test run, which carry real times whatever the hosts' clocks say
                    capturedAt = DateTimeOffset.UtcNow,
                    includesData = section.IncludeData
                });
                if (!await section.WriteAsync(file).ConfigureAwait(false)) continue;

                // An equal share of what is left to each file still to come, so the first cannot starve the last
                var share = (SoakCaptures.Limits.MaxBytes - written.Sum(x => x.Bytes)) / (sections.Count - i);
                context.AddBytes(section.Name, file.Render(Math.Min(share, SoakCaptures.Limits.MaxBytesPerFile)));
            }
            catch (Exception e)
            {
                notes.Add($"{section.Name}: {CaptureMasking.Describe(e, includeData: false)}");
            }
        }

        if (notes.Count == 0) return;

        var left = new CaptureFile(new { specification = context.Identity ?? context.Test });
        foreach (var note in notes) left.LeaveOut(note);
        context.AddBytes(NotesFile, left.Render(SoakCaptures.Limits.MaxBytesPerFile));
    }

    private static List<Section> sectionsOf(IEnumerable<CapturedHost> hosts, SoakAttempt? attempt, TimeSpan perRead,
        List<string> notes, CancellationToken token)
    {
        var sections = new List<Section>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (services, includeData) in hosts)
        {
            CaptureReads reads() => new(perRead, includeData, token);
            try
            {
                var runtime = services.GetService<IWolverineRuntime>();
                var service = notInAFileName().Replace(
                    runtime?.Options.ServiceName ?? services.GetService<IHostEnvironment>()?.ApplicationName ?? "host", "-");
                var name = service;
                for (var i = 2; !names.Add(name); i++) name = $"{service}-{i}";

                var events = new EventStoreCapture(services, attempt, includeData, reads);
                sections.Add(new Section($"{name}.event-stores.json", includeData, events.WriteAsync));
                if (runtime is null) continue;

                var messages = new MessageStoreCapture(runtime, attempt, includeData, reads);
                sections.Add(new Section($"{name}.messages.json", includeData, messages.WriteMessagesAsync));
                sections.Add(new Section($"{name}.nodes.json", includeData, messages.WriteNodesAsync));
            }
            catch (Exception e)
            {
                notes.Add($"a host: {CaptureMasking.Describe(e, includeData: false)}");
            }
        }

        return sections;
    }

    [GeneratedRegex(@"[^\w.-]+")]
    private static partial Regex notInAFileName();
}
