namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Names an <see cref="Actor" /> type with a stable alias. The alias is the <c>{name}</c> of the actor's
///     identity, <c>actor://{name}/{id}</c>, so renaming the class later does not orphan the actors (and their
///     scheduled messages and reminders) already stored under the old name. Defaults to the type name in lower case.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ActorAttribute : Attribute
{
    public ActorAttribute()
    {
    }

    public ActorAttribute(string alias)
    {
        Alias = alias;
    }

    /// <summary>
    ///     The stable name of this actor type. Lower case letters, digits, '-' and '.' only
    /// </summary>
    public string? Alias { get; }

    /// <summary>
    ///     Opt in to tenant placement: every actor of this type in one tenant lives in the same slot, and so on the same
    ///     node, each in its own mailbox. By default the slot comes from the full actor identity, which spreads a
    ///     tenant's actors across the cluster.
    /// </summary>
    public bool TenantPlacement { get; set; }

    /// <summary>
    ///     GH-6339. Whether <c>IActorRegistry.PauseAsync()</c> may pause actors of this type. True by default; set it to
    ///     false for an actor type whose messages must never be held
    /// </summary>
    public bool Pausable { get; set; } = true;
}
