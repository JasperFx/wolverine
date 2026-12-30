using System.Collections.Concurrent;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. What one attempt of a specification touched: the streams it arranged, wrote or read, the documents it read
/// or stored, and the envelopes its acts sent. A step records it only inside a soak that a host opted in to with
/// <see cref="CritterStackHostExtensions.CaptureSoakFailures" />; anywhere else <see cref="Current" /> is null.
/// </summary>
internal sealed class SoakAttempt
{
    /// <summary>How many streams, and how many documents, of one attempt are kept.</summary>
    public const int Most = 50;

    private const int MostEnvelopes = 500;

    private static readonly ConcurrentDictionary<string, SoakAttempt> running = new();
    private static readonly Lock gate = new();
    private static volatile bool listening;

    private readonly Lock _lock = new();
    private readonly ScenarioRecorder.Recording _recording;
    private readonly Dictionary<(object Id, string? Tenant), TouchedStream> _streams = new();
    private readonly Dictionary<(Type Type, object Id, string? Tenant), TouchedDocument> _documents = new();
    private readonly HashSet<Guid> _envelopes = new();
    private readonly HashSet<IServiceProvider> _hosts = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(object, string?)> _streamsPastTheCap = new();
    private readonly HashSet<(Type, object, string?)> _documentsPastTheCap = new();

    private SoakAttempt(ScenarioRecorder.Recording recording) => _recording = recording;

    /// <summary>
    /// The attempt this step belongs to, or null outside a soak and outside a recorded specification. Outside a soak it
    /// costs the read of one field.
    /// </summary>
    public static SoakAttempt? Current
    {
        get
        {
            if (!listening || ScenarioRecorder.Current is not { } recording) return null;

            // The next attempt of the same specification is another recording under the same id
            return running.AddOrUpdate(recording.Uid, _ => new SoakAttempt(recording),
                (_, known) => ReferenceEquals(known._recording, recording) ? known : new SoakAttempt(recording));
        }
    }

    /// <summary>The attempt of the specification with this id, which is over by the time a capture asks for it.</summary>
    public static SoakAttempt? For(string? identity)
        => identity is not null && running.TryGetValue(identity, out var attempt) ? attempt : null;

    /// <summary>
    /// Start recording what each specification touches. Called once <see cref="SoakCaptures.Register(ISoakCapture)" />
    /// has subscribed to the end of a specification, so that a capture runs before the attempt is forgotten here.
    /// </summary>
    public static void Listen()
    {
        lock (gate)
        {
            if (listening) return;

            ScenarioRecorder.ScenarioCompleted += forget;
            listening = true;
        }
    }

    private static void forget(ScenarioRecorder.Recording recording)
    {
        if (running.TryGetValue(recording.Uid, out var attempt) && ReferenceEquals(attempt._recording, recording))
        {
            running.TryRemove(recording.Uid, out _);
        }
    }

    public IReadOnlyList<TouchedStream> Streams
    {
        get
        {
            lock (_lock) return _streams.Values.ToList();
        }
    }

    public IReadOnlyList<TouchedDocument> Documents
    {
        get
        {
            lock (_lock) return _documents.Values.ToList();
        }
    }

    public IReadOnlySet<Guid> Envelopes
    {
        get
        {
            lock (_lock) return _envelopes.ToHashSet();
        }
    }

    public int StreamsLeftOut
    {
        get
        {
            lock (_lock) return _streamsPastTheCap.Count;
        }
    }

    public int DocumentsLeftOut
    {
        get
        {
            lock (_lock) return _documentsPastTheCap.Count;
        }
    }

    /// <summary>Whether a step of the attempt used the host with these services.</summary>
    public bool Used(IServiceProvider services)
    {
        lock (_lock) return _hosts.Contains(services);
    }

    public void TouchStream(IServiceProvider services, object id, string? tenant)
    {
        var key = (id, EventStoreCapture.TenantOf(tenant));
        lock (_lock)
        {
            _hosts.Add(services);
            if (_streams.ContainsKey(key)) return;

            if (_streams.Count >= Most) _streamsPastTheCap.Add(key);
            else _streams[key] = new TouchedStream(key.id, key.Item2);
        }
    }

    /// <param name="load">Reads the document again, as the step did, when the attempt has failed.</param>
    public void TouchDocument(IServiceProvider services, Type type, object id, string? tenant,
        Func<CancellationToken, Task<object?>> load)
    {
        var key = (type, id, EventStoreCapture.TenantOf(tenant));
        lock (_lock)
        {
            _hosts.Add(services);
            if (_documents.ContainsKey(key)) return;

            if (_documents.Count >= Most) _documentsPastTheCap.Add(key);
            else _documents[key] = new TouchedDocument(services, type, id, key.Item3, load);
        }
    }

    public void TouchEnvelopes(IServiceProvider services, IEnumerable<Guid> ids)
    {
        lock (_lock)
        {
            _hosts.Add(services);
            foreach (var id in ids)
            {
                if (_envelopes.Count >= MostEnvelopes) return;
                _envelopes.Add(id);
            }
        }
    }
}

internal sealed record TouchedStream(object Id, string? Tenant);

internal sealed record TouchedDocument(IServiceProvider Services, Type Type, object Id, string? Tenant,
    Func<CancellationToken, Task<object?>> Load);
