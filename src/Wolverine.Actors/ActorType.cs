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
    private ImHashMap<Type, MemberInfo?> _messageIdMembers = ImHashMap<Type, MemberInfo?>.Empty;

    internal ActorType(Type type, ActorTopology topology)
    {
        Type = type;
        Topology = topology;

        var attribute = type.GetCustomAttribute<ActorAttribute>();
        Alias = (attribute?.Alias ?? type.Name).ToLowerInvariant();
        TenantPlacement = attribute?.TenantPlacement ?? false;
        Pausable = attribute?.Pausable ?? true;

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

    /// <summary>GH-7106. Writes and reads the messages of this type's reminders</summary>
    internal ActorReminderBodies ReminderBodies { get; init; } = ActorReminderBodies.Default;

    /// <summary>The stable name of the actor type, the <c>{name}</c> in <c>actor://{name}/{id}</c></summary>
    public string Alias { get; }

    /// <summary>
    ///     Whether every actor of this type in one tenant is placed in the same slot
    /// </summary>
    public bool TenantPlacement { get; }

    /// <summary>
    ///     GH-6946. How actors of this type are placed, for the topology's layout: <c>identity</c>, <c>tenant</c>,
    ///     <c>key:{name}</c> or <c>with:{alias}</c> (GH-6947)
    /// </summary>
    public string PlacementDescription => _placedWith != null
        ? $"with:{_placedWith.Alias}"
        : _placementRule?.Description ?? (TenantPlacement ? "tenant" : "identity");

    private ActorPlacementRule? _placementRule;
    private ActorType? _placedWith;

    /// <summary>GH-6947. Whether this type is placed by a key or with another type, not by its identity or tenant</summary>
    public bool HasCustomPlacement => _placementRule != null;

    /// <summary>
    ///     GH-6947. Place each actor type by the rule configured for it with <c>PlaceBy()</c> or
    ///     <c>PlaceWith&lt;T&gt;()</c>, once every actor type is known
    /// </summary>
    internal static void UsePlacements(IReadOnlyDictionary<Type, ActorType> types,
        Func<Type, ActorPlacementRule?> placementOf)
    {
        foreach (var type in types.Values)
        {
            if (placementOf(type.Type) is { } placement) type.usePlacement(placement, types);
        }

        // GH-7096. Only once every type has its placement: the types come in no particular order, so the type this one
        // is placed with may not have had its turn yet
        assertNoPlacementChains(types.Values);
    }

    // GH-7096. An actor type may not be placed with one that is itself placed with another. The refusal starts at the
    // beginning of the chain, so it reads the same whatever order the types came in
    private static void assertNoPlacementChains(IEnumerable<ActorType> types)
    {
        var placed = types.Where(x => x._placedWith != null).OrderBy(x => x.Type.FullName, StringComparer.Ordinal)
            .ToArray();

        var chained = placed.Where(x => x._placedWith!._placedWith != null).ToArray();
        if (chained.Length == 0) return;

        // In a circle every type has another placed with it, so any of them will do
        var first = chained.FirstOrDefault(x => placed.All(other => !ReferenceEquals(other._placedWith, x))) ?? chained[0];

        var chain = new List<ActorType>();
        var last = first;
        while (last._placedWith != null && !chain.Contains(last))
        {
            chain.Add(last);
            last = last._placedWith;
        }

        var description = chain.Select(x => $"{x.Type.FullNameInCode()} with {x._placedWith!.Type.FullNameInCode()}")
            .Join(", ");
        var advice = last._placedWith == null
            ? "Place it with the type at the end of that chain"
            : "That chain goes round in a circle, so place one of its types by its identity or by a key";

        throw new InvalidActorException(
            $"Actor type {first.Type.FullNameInCode()} is placed with {first._placedWith!.Type.FullNameInCode()}, which is itself placed with another actor type ({description}). {advice}");
    }

    private void usePlacement(ActorPlacementRule rule, IReadOnlyDictionary<Type, ActorType> types)
    {
        if (TenantPlacement)
        {
            throw new InvalidActorException(
                $"Actor type {Type.FullNameInCode()} is placed by its tenant with [Actor(TenantPlacement = true)], and also by PlaceBy() or PlaceWith(). Choose one");
        }

        if (rule.WithType != null)
        {
            if (!types.TryGetValue(rule.WithType, out var other))
            {
                throw new InvalidActorException(
                    $"Actor type {Type.FullNameInCode()} is placed with {rule.WithType.FullNameInCode()}, which is not an actor type of this application");
            }

            if (!ReferenceEquals(other.Topology, Topology))
            {
                throw new InvalidActorException(
                    $"Actor type {Type.FullNameInCode()} is placed with {rule.WithType.FullNameInCode()}, which is on another topology ({other.Topology.Name}). Actors share a slot only on the same topology");
            }

            _placedWith = other;
        }

        _placementRule = rule;
    }

    /// <summary>
    ///     GH-6339. Whether actors of this type may be paused with <c>IActorRegistry.PauseAsync()</c>
    /// </summary>
    public bool Pausable { get; }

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
    ///     GH-5632. How long the registry row of a completed actor of this type is kept, or null to delete it right away
    /// </summary>
    public TimeSpan? KeepCompletedFor { get; internal set; }

    /// <summary>GH-6942. The most messages an actor of this type's mailbox holds, or null for no limit</summary>
    public int? MailboxLimit { get; internal set; }

    /// <summary>GH-6942. What happens to a message that arrives at a full mailbox</summary>
    public ActorMailboxOverflow MailboxOverflow { get; internal set; }

    /// <summary>GH-6943. How many final failures within how long park an actor of this type, or null to never park one</summary>
    public ActorFailureBudget? FailureBudget { get; internal set; }

    /// <summary>
    ///     GH-6338. How long a long-running step of this actor type may go without reporting progress, unless the step
    ///     declares its own, or null
    /// </summary>
    public TimeSpan? ExpectProgressWithin { get; internal set; }

    /// <summary>
    ///     The saga storage that keeps this actor type
    /// </summary>
    internal IActorPersistenceSupport? Persistence { get; set; }

    /// <summary>
    ///     GH-6957. The actor type's <c>OnActivated</c> and <c>OnPassivating</c> methods, or null when it declares neither
    /// </summary>
    internal ActorLifecycle? Lifecycle { get; set; }

    /// <summary>GH-6957. Whether this actor type declares an <c>OnPassivating</c> method</summary>
    internal bool HasOnPassivating => Lifecycle?.HasOnPassivating ?? false;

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
    ///     GH-6257. The recurring reminders declared on the actor type with <see cref="ActorReminderAttribute" />
    /// </summary>
    internal ActorReminderAttribute[] DeclaredReminderAttributes => Type.GetCustomAttributes<ActorReminderAttribute>().ToArray();

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Reminder message types are rooted by the actor type's attributes")]
    internal void AssertDeclaredRemindersAreValid()
    {
        foreach (var attribute in DeclaredReminderAttributes)
        {
            if (!Handles(attribute.MessageType))
            {
                throw new InvalidActorException(
                    $"Actor type {Type.FullNameInCode()} declares reminder '{attribute.Name}' with message {attribute.MessageType.FullNameInCode()}, which it does not handle");
            }

            if (attribute.IntervalSeconds <= 0 && attribute.Cron.IsEmpty())
            {
                throw new InvalidActorException(
                    $"Actor type {Type.FullNameInCode()} declares reminder '{attribute.Name}' without an IntervalSeconds or a Cron schedule");
            }

            if (attribute.Cron.IsNotEmpty()) CronSchedule.Parse(attribute.Cron!);

            if (attribute.MessageType.GetConstructor(Type.EmptyTypes) == null)
            {
                throw new InvalidActorException(
                    $"Actor type {Type.FullNameInCode()} declares reminder '{attribute.Name}' with message {attribute.MessageType.FullNameInCode()}, which needs a public parameterless constructor");
            }
        }
    }

    /// <summary>
    ///     GH-6257. The declared reminders of one new actor of this type
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Reminder message types are rooted by the actor type's attributes")]
    internal IReadOnlyList<ActorReminder> DeclaredReminders(string identity, string id, string? tenantId,
        DateTimeOffset now)
    {
        var attributes = DeclaredReminderAttributes;
        if (attributes.Length == 0) return [];

        var list = new List<ActorReminder>();
        foreach (var attribute in attributes)
        {
            var message = Activator.CreateInstance(attribute.MessageType)!;

            // A reminder message that names its actor is pointed at this one
            if (_messageIdMembers.TryFind(attribute.MessageType, out var member) && member != null && ParseId(id) is { } typedId)
            {
                switch (member)
                {
                    case PropertyInfo { CanWrite: true } p when p.PropertyType == IdType:
                        p.SetValue(message, typedId);
                        break;
                    case FieldInfo f when f.FieldType == IdType:
                        f.SetValue(message, typedId);
                        break;
                }
            }

            var request = new ActorReminderRequest(attribute.Name, message, null,
                attribute.IntervalSeconds > 0 ? TimeSpan.FromSeconds(attribute.IntervalSeconds) : null,
                attribute.IntervalSeconds > 0 ? null : attribute.Cron) { Policy = attribute.Policy() };

            list.Add(request.ToReminder(this, identity, tenantId, now));
        }

        return list;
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
        _messageIdMembers = _messageIdMembers.AddOrUpdate(messageType, idMember);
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
        if (_placementRule != null) return customPlacementKeyFor(identity, tenant);

        return TenantPlacement && tenant != null ? tenant : identity;
    }

    // GH-6947. Worked out from the id in the identity, the same way on every node
    private string customPlacementKeyFor(string identity, string? tenant)
    {
        if (!ActorIdentity.TryParse(new Uri(identity), out _, out _, out var id))
        {
            throw new InvalidActorException($"'{identity}' is not an actor identity");
        }

        string key;
        try
        {
            key = _placementRule!.FromId(id);
        }
        catch (Exception e)
        {
            throw new InvalidActorException(
                $"The placement of actor type {Type.FullNameInCode()} could not work out a key from the id '{id}': {e.Message}");
        }

        if (key.IsEmpty())
        {
            throw new InvalidActorException(
                $"The placement of actor type {Type.FullNameInCode()} worked out an empty key from the id '{id}'");
        }

        // Placed with another type: wherever that type places the actor with this id
        return _placedWith != null
            ? _placedWith.PlacementKeyFor(_placedWith.IdentityFor(key, tenant), tenant)
            : $"{_placementRule.Name}:{key}";
    }
}
