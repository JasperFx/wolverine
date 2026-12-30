using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Fetching;

namespace Wolverine.Actors;

/// <summary>
///     GH-6258 / C4. Keeps an <c>EventSourcedActor</c> in memory between its messages through the event store's
///     own second-level cache for <c>FetchForWriting</c> (<see cref="IAggregateWriteCache" />, shared by Marten,
///     Polecat and Fisher). Inside one of the actor's own messages, the cache key of that actor is served from the
///     actor's activation in its slot: <see cref="TryTake" /> hands the store the instance held in memory and the stream
///     version it reflects, so the fetch reads only the stream version and no snapshot, and the store writes the
///     instance back after a successful commit, fast-forwarded to the committed version where the store's inline
///     projection produced newer state. A failed message never writes it back, so the next message loads the actor
///     from the store again.
/// </summary>
/// <remarks>
///     Every other key goes to the cache the store had before (its default, or the application's own), except keys of
///     event-sourced actor types outside their own message, which are never cached: an actor's state lives in its
///     slot, not in a node-wide cache.
/// </remarks>
public sealed class ActorAggregateWriteCache : IAggregateWriteCache
{
    private static readonly AsyncLocal<ActorCacheScope?> _scope = new();

    private readonly IAggregateWriteCache _inner;
    private readonly HashSet<Type> _actorTypes = new();
    private readonly object _locker = new();

    internal ActorAggregateWriteCache(IAggregateWriteCache inner)
    {
        _inner = inner;
    }

    /// <summary>
    ///     The cache the store had before Wolverine wrapped it, which serves every key that is not an actor's
    /// </summary>
    public IAggregateWriteCache Inner => _inner;

    /// <summary>
    ///     Enroll the event-sourced actor types among <paramref name="sagaTypes" /> with a store's write cache, wrapping
    ///     the cache the store already has. Called by the Marten, Polecat and Fisher integrations while their store is
    ///     configured
    /// </summary>
    public static void Enroll(AggregateWriteCacheOptions caching, IEnumerable<Type> sagaTypes)
    {
        ArgumentNullException.ThrowIfNull(caching);

        var actorTypes = sagaTypes.Where(x => ActorTypes.IsEventSourcedActorType(x)).ToArray();
        if (actorTypes.Length == 0) return;

        if (caching.Cache is not ActorAggregateWriteCache cache)
        {
            cache = new ActorAggregateWriteCache(caching.Cache ?? new RecentlyUsedAggregateWriteCache(caching.SizeLimit));
            caching.Cache = cache;
        }

        foreach (var actorType in actorTypes)
        {
            lock (cache._locker)
            {
                cache._actorTypes.Add(actorType);
            }

            caching.Enable(actorType);
        }
    }

    /// <summary>
    ///     Set by the generated code of an event-sourced actor's message just before it fetches the actor's stream. Only
    ///     the handler's own async flow sees it
    /// </summary>
    internal static void Enter(IActorActivation? activation, Type actorType, string id, RebuiltActor? rebuilt = null)
    {
        _scope.Value = new ActorCacheScope(activation, actorType, id) { Rebuilt = rebuilt };
    }

    internal static void Leave() => _scope.Value = null;

    private bool isActorType(Type documentType)
    {
        lock (_locker)
        {
            return _actorTypes.Contains(documentType);
        }
    }

    private static bool tryFindScope(AggregateCacheKey key, [NotNullWhen(true)] out ActorCacheScope? scope)
    {
        scope = _scope.Value;
        return scope != null && scope.ActorType == key.DocumentType && ActorIdentity.IdToString(key.Id) == scope.Id;
    }

    public bool TryTake(AggregateCacheKey key, [NotNullWhen(true)] out object? aggregate, out long version)
    {
        if (tryFindScope(key, out var scope))
        {
            // GH-7097. Handed out once, like any other copy
            if (scope.Rebuilt is { } rebuilt)
            {
                scope.Rebuilt = null;
                aggregate = rebuilt.Actor;
                version = rebuilt.Version;
                return true;
            }

            if (scope.Activation != null && scope.Activation.TryTakeEventSourced(out var saga, out version))
            {
                aggregate = saga;
                return true;
            }

            aggregate = null;
            version = 0;
            return false;
        }

        if (isActorType(key.DocumentType))
        {
            aggregate = null;
            version = 0;
            return false;
        }

        return _inner.TryTake(key, out aggregate, out version);
    }

    public void Store(AggregateCacheKey key, object aggregate, long version)
    {
        if (tryFindScope(key, out var scope))
        {
            if (aggregate is Saga saga) scope.Activation?.RetainEventSourced(saga, version);
            return;
        }

        if (isActorType(key.DocumentType)) return;

        _inner.Store(key, aggregate, version);
    }

    public bool StoreIfNewer(AggregateCacheKey key, object aggregate, long version)
    {
        if (tryFindScope(key, out var scope))
        {
            return aggregate is Saga saga && scope.Activation?.RetainEventSourced(saga, version) == true;
        }

        if (isActorType(key.DocumentType)) return false;

        return _inner.StoreIfNewer(key, aggregate, version);
    }

    public void Evict(AggregateCacheKey key)
    {
        if (tryFindScope(key, out var scope))
        {
            scope.Activation?.Evict();
            return;
        }

        if (isActorType(key.DocumentType)) return;

        _inner.Evict(key);
    }
}

/// <summary>
///     The event-sourced actor whose message is running in this async flow. No activation means the message runs outside
///     the actor's mailbox, and nothing is kept from it
/// </summary>
internal sealed record ActorCacheScope(IActorActivation? Activation, Type ActorType, string Id)
{
    /// <summary>GH-7097. The actor rebuilt from its events for this message, until the store's fetch takes it</summary>
    public RebuiltActor? Rebuilt { get; set; }
}

/// <summary>
///     GH-7097. An event-sourced actor rebuilt from its stream's events alone, and the stream version it reflects
/// </summary>
public sealed record RebuiltActor(Saga Actor, long Version);
