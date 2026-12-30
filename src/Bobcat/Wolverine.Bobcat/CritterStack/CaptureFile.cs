using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. One JSON file of a soak capture. Bobcat leaves out a file that is over its cap, whole, so this one drops
/// rows until it fits, the least useful first, and says in <c>leftOut</c> what is missing.
/// </summary>
internal sealed class CaptureFile
{
    private static readonly JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        // Nothing puts these files in a web page, and an escaped apostrophe is hard to read
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly JsonObject _header;
    private readonly List<Rows> _rows = [];
    private readonly List<string> _leftOut = [];

    private sealed record Rows(string What, string Kept, JsonArray Array, long Total);

    public CaptureFile(object header)
    {
        _header = Node(header);
        Root = Node(header);
    }

    public JsonObject Root { get; }

    public static JsonObject Node(object value) => (JsonObject)JsonSerializer.SerializeToNode(value, options)!;

    /// <summary>Say that something is not in the file.</summary>
    public void LeaveOut(string what) => _leftOut.Add(what);

    /// <summary>
    /// The first <paramref name="most" /> of <paramref name="rows" />, which the caller puts in order of use, as
    /// <paramref name="name" /> of <paramref name="parent" />.
    /// </summary>
    /// <param name="what">What the rows are, as <c>leftOut</c> names them.</param>
    /// <param name="kept">Which rows the first ones are: "the newest".</param>
    /// <param name="total">How many there are in all, when <paramref name="rows" /> is not every one.</param>
    public void Add(JsonObject parent, string name, string what, IEnumerable<object> rows, int most, string kept = "the newest", long? total = null)
    {
        var all = rows.ToList();
        var array = new JsonArray();
        foreach (var row in all.Take(most)) array.Add(row as JsonObject ?? Node(row));

        parent[name] = array;
        _rows.Add(new Rows(what, kept, array, Math.Max(total ?? 0, all.Count)));
    }

    /// <summary>The file, in no more than <paramref name="budget" /> bytes unless even an empty one is over it.</summary>
    public byte[] Render(long budget)
    {
        CaptureMasking.Apply(Root);

        while (true)
        {
            var bytes = compose(Root, notes());
            if (bytes.LongLength <= budget) return bytes;

            if (largest() is not { } rows)
            {
                var header = (JsonObject)_header.DeepClone();
                CaptureMasking.Apply(header);
                return compose(header, [$"everything: it does not fit in {budget:N0} bytes"]);
            }

            // As much as is over, from the end of the longest list, but never more than three quarters of it at a time
            var over = bytes.LongLength - budget;
            var keep = Math.Min(rows.Array.Count - 1, (int)(rows.Array.Count * Math.Max(0.25, 1 - 1.1 * over / Math.Max(1, rows.Size))));
            while (rows.Array.Count > keep) rows.Array.RemoveAt(rows.Array.Count - 1);
        }
    }

    // The list with the most in it, not counting the lists inside its rows: a stream with a thousand events loses events,
    // and is not itself the one row to drop from the list of streams
    private (JsonArray Array, long Size)? largest()
    {
        var sizes = _rows.Where(x => x.Array.Count > 0 && ReferenceEquals(x.Array.Root, Root))
            .ToDictionary(object (x) => x.Array, x => (long)Encoding.UTF8.GetByteCount(x.Array.ToJsonString(options)), ReferenceEqualityComparer.Instance);
        if (sizes.Count == 0) return null;

        var own = new Dictionary<object, long>(sizes, ReferenceEqualityComparer.Instance);
        foreach (var (array, size) in sizes)
        {
            for (var parent = ((JsonArray)array).Parent; parent is not null; parent = parent.Parent)
            {
                if (!own.ContainsKey(parent)) continue;

                own[parent] -= size;
                break;
            }
        }

        var most = own.MaxBy(x => x.Value);
        return ((JsonArray)most.Key, most.Value);
    }

    private IEnumerable<string> notes()
        => _leftOut.Concat(_rows
            .Where(x => x.Array.Count < x.Total && ReferenceEquals(x.Array.Root, Root))
            .Select(x => x.Array.Count == 0
                ? $"{x.What}: all {x.Total}"
                : $"{x.What}: {x.Total - x.Array.Count} of {x.Total}. The {x.Array.Count} here are {x.Kept}"));

    private static byte[] compose(JsonObject root, IEnumerable<string> leftOut)
    {
        var notes = leftOut.Select(CaptureMasking.Text).ToArray();
        root.Remove("leftOut");
        if (notes.Length > 0) root["leftOut"] = new JsonArray(notes.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

        return Encoding.UTF8.GetBytes(root.ToJsonString(options));
    }
}

/// <summary>
/// GH-7084. Reads from one store for a soak capture. A read that fails is a line in the file, never an exception; one
/// that does not answer in time, or three failures in a row, ends the reads from that store, so an unreachable database
/// costs the soak a few seconds once.
/// </summary>
internal sealed class CaptureReads(TimeSpan perRead, bool includeData, CancellationToken cancellation)
{
    private int _failures;

    /// <summary>What went wrong, to write in the file.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>The store did not answer, or refused three reads in a row: nothing more is read from it.</summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// Run <paramref name="read" />; false, with the reason in <see cref="Problems" />, when it failed. It runs on
    /// another thread, so a store that blocks before its first await holds nothing up either.
    /// </summary>
    public async Task<(bool Answered, T? Value)> TryAsync<T>(string what, Func<CancellationToken, Task<T>> read)
    {
        if (Stopped) return (false, default);

        // Not disposed: a read abandoned below may still be using its token
        var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var reading = Task.Run(() => read(giveUp.Token), CancellationToken.None);
        try
        {
            var value = await reading.WaitAsync(perRead, cancellation).ConfigureAwait(false);
            _failures = 0;
            return (true, value);
        }
        catch (Exception) when (!reading.IsCompleted)
        {
            stop(cancellation.IsCancellationRequested
                ? $"{what}: the capture ran out of time. Nothing more was read from this store"
                : $"{what}: no answer in {perRead.TotalSeconds:0.#}s. Nothing more was read from this store");

            _ = reading.ContinueWith(x => _ = x.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await giveUp.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Problems.Add($"{what}: {CaptureMasking.Describe(e, includeData)}");
            if (++_failures >= 3) stop("three reads in a row failed. Nothing more was read from this store");
        }

        return (false, default);
    }

    private void stop(string why)
    {
        Stopped = true;
        Problems.Add(why);
    }
}
