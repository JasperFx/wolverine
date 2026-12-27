using JasperFx.Core;
using ImTools;

namespace Wolverine.Runtime.Handlers;

/// <summary>
/// Every message a receiver executes gets its own timeout source linked to the receiver's cancellation token, and
/// linking registers a callback on that one shared token: with many threads executing messages, the shared
/// token's registration lock becomes the contention point. Each thread links instead to one of a few
/// intermediate sources, each linked to the shared token once, so cancelling the shared token still cancels every
/// in-flight message, through its intermediate.
/// </summary>
/// <remarks>
/// GH-6183. The shards first shipped in 74acfad9a and were taken back out in GH-6177: with the consumers no longer
/// held up on the registration lock they parked between messages, and every publish from a single caller then had
/// to wake every parked reader of the local queue's channel. They came back once JasperFx's Block woke one reader
/// per item instead of all of them.
/// </remarks>
internal static class CancellationShards
{
    internal static readonly int ShardCount = Math.Max(4, Math.Min(64, Environment.ProcessorCount * 2));

    private static ImHashMap<CancellationToken, Shards> _shards = ImHashMap<CancellationToken, Shards>.Empty;

    // Nearly every message links to the runtime's one token, so the last shards looked up answer almost every call
    // without hashing the token
    private static Shards? _last;

    /// <summary>
    /// The intermediate token for the current thread, which cancels when <paramref name="parent"/> does
    /// </summary>
    public static CancellationToken For(CancellationToken parent)
    {
        // Nothing to spread out for a token that can't be cancelled, and nothing to link to for one that already is
        if (!parent.CanBeCanceled || parent.IsCancellationRequested) return parent;

        var last = Volatile.Read(ref _last);
        if (last != null && last.Parent == parent) return last.For(Environment.CurrentManagedThreadId);

        var shards = findOrAdd(parent);
        Volatile.Write(ref _last, shards);
        return shards.For(Environment.CurrentManagedThreadId);
    }

    internal static bool IsTracking(CancellationToken parent) => _shards.TryFind(parent, out _);

    private static Shards findOrAdd(CancellationToken parent)
    {
        if (_shards.TryFind(parent, out var existing)) return existing;

        lock (typeof(CancellationShards))
        {
            if (_shards.TryFind(parent, out existing)) return existing;

            var shards = new Shards(parent);
            _shards = _shards.AddOrUpdate(parent, shards);

            // Registered after the shards are in the map, so a parent cancelled in between still removes them
            shards.ForgetWhenCancelled();
            return shards;
        }
    }

    private static void forget(Shards shards)
    {
        lock (typeof(CancellationShards))
        {
            if (_shards.TryFind(shards.Parent, out var current) && ReferenceEquals(current, shards))
            {
                _shards = _shards.Without(shards.Parent);
            }

            if (ReferenceEquals(Volatile.Read(ref _last), shards))
            {
                Volatile.Write(ref _last, null);
            }
        }
    }

    private sealed class Shards
    {
        private readonly CancellationTokenSource[] _sources;

        public Shards(CancellationToken parent)
        {
            Parent = parent;
            _sources = new CancellationTokenSource[ShardCount];
            for (var i = 0; i < _sources.Length; i++)
            {
                _sources[i] = CancellationTokenSource.CreateLinkedTokenSource(parent);
            }
        }

        public CancellationToken Parent { get; }

        // Forget the shards once the parent is cancelled, so a cancelled receiver token (a stopped listener, a
        // disposed host) doesn't keep its intermediates in the map. They are not disposed: a message still linked
        // to one may be finishing, and a cancelled linked source holds nothing worth releasing early
        public void ForgetWhenCancelled()
        {
            Parent.Register(static state => forget((Shards)state!), this);
        }

        public CancellationToken For(int threadId) => _sources[(uint)threadId % (uint)_sources.Length].Token;
    }
}
