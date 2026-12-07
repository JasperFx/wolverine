using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. What Wolverine knows about one <see cref="Actor" /> type: its stable alias, where its actors are placed,
///     and how to read the actor id off each message type it handles.
/// </summary>
public sealed partial class ActorType
{
    // The actor id getter of each message type, built once at startup, so routing a message to its actor does not
    // reflect over the message on every send
    private ImHashMap<Type, Func<object, object?>?> _messageIds = ImHashMap<Type, Func<object, object?>?>.Empty;

    internal ActorType(Type type, ActorTopology topology)
    {
        Type = type;
        Topology = topology;

        var attribute = type.GetCustomAttribute<ActorAttribute>();
        Alias = (attribute?.Alias ?? type.Name).ToLowerInvariant();
        TenantPlacement = attribute?.TenantPlacement ?? false;

        if (!validAlias().IsMatch(Alias))
        {
            throw new InvalidActorException(
                $"Actor type {type.FullNameInCode()} has the alias '{Alias}', but an actor alias may only use letters, digits, '-' and '.', and must start with a letter. Name it with [{nameof(ActorAttribute).Replace("Attribute", "")}(\"...\")]");
        }

        IdMember = SagaChain.DetermineSagaIdMember(type, type)
                   ?? throw new InvalidActorException(
                       $"Wolverine is unable to determine the identity member of actor type {type.FullNameInCode()}");
        IdType = IdMember.GetRawMemberType()!;

        // actor://{alias}/{tenant}/{id} must fit where its group id goes
        if ($"{ActorIdentity.Scheme}://{Alias}//".Length + 64 > ActorIdentity.MaximumLength)
        {
            throw new InvalidActorException(
                $"Actor type {type.FullNameInCode()} has an alias of {Alias.Length} characters, which leaves too little room for a tenant id and an actor id within the {ActorIdentity.MaximumLength} character limit of an actor identity");
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9\\-\\.]*$")]
    private static partial Regex validAlias();

    /// <summary>The actor class</summary>
    public Type Type { get; }

    /// <summary>The stable name of the actor type, the <c>{name}</c> in <c>actor://{name}/{id}</c></summary>
    public string Alias { get; }

    /// <summary>
    ///     Whether every actor of this type in one tenant is placed in the same slot
    /// </summary>
    public bool TenantPlacement { get; }

    /// <summary>The actor's identity member</summary>
    public MemberInfo IdMember { get; }

    /// <summary>The type of the actor's identity</summary>
    public Type IdType { get; }

    internal ActorTopology Topology { get; }

    /// <summary>
    ///     GH-6256. The idle timeout after which an actor of this type is passivated, or null to keep it in memory
    /// </summary>
    public TimeSpan? IdleTimeout { get; internal set; }

    /// <summary>
    ///     The saga storage that keeps this actor type
    /// </summary>
    internal IActorPersistenceSupport? Persistence { get; set; }

    /// <summary>
    ///     The actor id in its own type, from the string in the actor's identity, or null when it cannot be parsed
    /// </summary>
    internal object? ParseId(string id)
    {
        if (IdType == typeof(string)) return id;
        if (IdType == typeof(Guid)) return Guid.TryParse(id, out var g) ? g : null;
        if (IdType == typeof(int)) return int.TryParse(id, out var i) ? i : null;
        if (IdType == typeof(long)) return long.TryParse(id, out var l) ? l : null;

        // A strong-typed identifier is not rebuilt from a string here; such an actor loads on its next message
        return null;
    }

    /// <summary>
    ///     A registry row for one actor of this type
    /// </summary>
    internal ActorRecord RecordFor(string identity, string id, string? tenantId, DateTimeOffset now)
    {
        var tenant = ActorIdentity.NormalizeTenant(tenantId);
        return new ActorRecord
        {
            Uri = identity,
            Alias = Alias,
            Id = id,
            TenantId = tenant,
            Status = ActorStatus.Active,
            PlacementHash = ActorIdentity.PlacementHash(PlacementKeyFor(identity, tenant)),
            Created = now,
            LastActivity = now
        };
    }

    /// <summary>
    ///     The message types this actor type handles
    /// </summary>
    public IReadOnlyList<Type> MessageTypes => _messageIds.Enumerate().Select(x => x.Key).ToArray();

    internal void RegisterMessage(Type messageType, MemberInfo? idMember)
    {
        _messageIds = _messageIds.AddOrUpdate(messageType, idMember == null ? null : buildGetter(messageType, idMember));
    }

    internal bool Handles(Type messageType) => _messageIds.TryFind(messageType, out _);

    /// <summary>
    ///     The actor id a message is for: the message's saga identity member, or else the saga id it is sent with
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Message types are rooted by handler discovery")]
    internal string? IdFor(object message, string? sagaId)
    {
        if (_messageIds.TryFind(message.GetType(), out var getter) && getter != null)
        {
            var raw = getter(message);

            if (raw != null)
            {
                var id = ActorIdentity.IdToString(raw);
                if (id.IsNotEmpty() && !isDefault(raw)) return id;
            }
        }

        return sagaId.IsEmpty() ? null : sagaId;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Falls back to reflection when dynamic code is not supported")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Message types are rooted by handler discovery")]
    private static Func<object, object?> buildGetter(Type messageType, MemberInfo member)
    {
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            return member switch
            {
                PropertyInfo p => p.GetValue,
                FieldInfo f => f.GetValue,
                _ => _ => null
            };
        }

        var input = System.Linq.Expressions.Expression.Parameter(typeof(object), "message");
        var typed = System.Linq.Expressions.Expression.Convert(input, messageType);
        System.Linq.Expressions.Expression access = member switch
        {
            PropertyInfo p => System.Linq.Expressions.Expression.Property(typed, p),
            FieldInfo f => System.Linq.Expressions.Expression.Field(typed, f),
            _ => throw new ArgumentOutOfRangeException(nameof(member))
        };

        var body = System.Linq.Expressions.Expression.Convert(access, typeof(object));
        return System.Linq.Expressions.Expression.Lambda<Func<object, object?>>(body, input).Compile();
    }

    private static bool isDefault(object raw)
    {
        return raw switch
        {
            Guid g => g == Guid.Empty,
            int i => i == 0,
            long l => l == 0,
            string s => s.IsEmpty(),
            _ => false
        };
    }

    /// <summary>
    ///     The id of an actor instance, as the string in its identity
    /// </summary>
    internal string? IdOf(Saga actor)
    {
        var raw = IdMember switch
        {
            PropertyInfo p => p.GetValue(actor),
            FieldInfo f => f.GetValue(actor),
            _ => null
        };

        return raw == null || isDefault(raw) ? null : ActorIdentity.IdToString(raw);
    }

    /// <summary>
    ///     The identity of one actor of this type
    /// </summary>
    public string IdentityFor(string id, string? tenantId) => ActorIdentity.StringFor(Alias, id, tenantId);

    /// <summary>
    ///     What places an actor in a slot: its full identity, or its tenant under tenant placement
    /// </summary>
    public string PlacementKeyFor(string identity, string? tenantId)
    {
        var tenant = ActorIdentity.NormalizeTenant(tenantId);
        return TenantPlacement && tenant != null ? tenant : identity;
    }
}

/// <summary>
///     GH-6255. An actor type or an actor message that Wolverine cannot run as an actor
/// </summary>
public class InvalidActorException : Exception
{
    public InvalidActorException(string message) : base(message)
    {
    }
}
