namespace Wolverine.Actors;

/// <summary>
///     GH-7061. The node-wide budget of actor messages running at once (<see cref="ActorOptions.MaxConcurrentActorMessagesPerNode" />),
///     across every slot of every actor topology on this node. A mailbox takes a place before it runs a message or a
///     reminder and gives it back when the message is done; a message over the budget waits in its actor's mailbox, and
///     is never refused or dead-lettered for it. A handler waiting on an ask gives its place back for the wait, as it does
///     its slot's
/// </summary>
internal sealed class ActorMessageBudget
{
    private readonly SemaphoreSlim? _places;

    private ActorMessageBudget(int? limit)
    {
        Limit = limit;
        if (limit is > 0) _places = new SemaphoreSlim(limit.Value, limit.Value);
    }

    /// <summary>The most actor messages this node runs at once, or null for no limit</summary>
    public int? Limit { get; }

    public static readonly ActorMessageBudget Unlimited = new(null);

    /// <summary>
    ///     The budget for a node: <paramref name="configured" /> when the application set one (0 or less turns it off),
    ///     and otherwise the connection pool less a fifth of it, at least four connections, for Wolverine's own work (its
    ///     listeners, the inbox and outbox, the durability agent)
    /// </summary>
    public static ActorMessageBudget For(int? configured, int? connectionPool)
    {
        if (configured.HasValue) return configured.Value > 0 ? new ActorMessageBudget(configured.Value) : Unlimited;
        if (connectionPool is not { } pool || pool <= 0) return Unlimited;

        var headroom = Math.Max(4, pool / 5);
        return new ActorMessageBudget(Math.Max(1, pool - headroom));
    }

    public Task TakeAsync() => _places is null ? Task.CompletedTask : _places.WaitAsync();

    public void Give()
    {
        _places?.Release();
    }
}
