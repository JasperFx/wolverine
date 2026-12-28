using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Actors;

/// <summary>
///     GH-6949. Help for testing actors: check that an actor survives a save and a load, and read the reminders a handler
///     asked for in a unit test, with no host running. See also <see cref="ActorOptions.ReloadOnEveryMessage" />
/// </summary>
public static class ActorTesting
{
    /// <summary>
    ///     Compare the copy of a document actor held in memory on this node with the same actor freshly loaded from
    ///     storage, member by member: every public property and field the actor type declares, leaving out the bookkeeping
    ///     members of Wolverine's own base classes. A member that is not saved with the actor's state
    ///     (<c>[JsonIgnore]</c>, or one the serializer cannot write) shows up as a difference. The actor has to be held in
    ///     memory on this node, and not running a message. <paramref name="ignoring" /> names members to leave out, such
    ///     as a cache the actor rebuilds on its own. GH-7060: an event-sourced actor is compared with the same actor rebuilt
    ///     from its stream's events alone, never from the stored snapshot, so a member a handler changed without an event
    ///     (which the inline snapshot still saves) shows up as a difference
    /// </summary>
    [RequiresUnreferencedCode("Compares the actor's members by reflection")]
    [RequiresDynamicCode("Serializes the actor's members with reflection-based System.Text.Json")]
    public static async Task<ActorRoundTrip> CheckActorRoundTripAsync<TActor>(this IHost host, object id,
        string? tenantId = null, IEnumerable<string>? ignoring = null, CancellationToken token = default)
        where TActor : Saga
    {
        ArgumentNullException.ThrowIfNull(id);

        var runtime = host.GetRuntime();
        var actors = runtime.ActorRuntime() ?? throw new InvalidActorException("Actors are not turned on in this application");
        var type = actors.TypeFor(typeof(TActor)) ?? throw new InvalidActorException(
            $"{typeof(TActor).FullNameInCode()} is not an actor type of this application");

        var eventSourced = typeof(TActor).IsAssignableTo(typeof(EventSourcedActor));

        var typedId = id is string text ? type.ParseId(text) ?? id : id;
        var identity = type.IdentityFor(ActorIdentity.IdToString(typedId), tenantId);

        var slot = actors.SlotFor(type, identity, tenantId);
        // GH-7060. An event-sourced actor in memory reflects a stream version, which may be earlier than the stream's
        // latest: a store may catch the copy up at the next message's fetch instead of after the commit
        long version = 0;
        if (!slot.TryFind(identity, out var activation) ||
            (eventSourced ? activation.PeekEventSourced(out version) : activation.PeekInstance()) is not TActor inMemory)
        {
            throw new InvalidOperationException(
                $"Actor {identity} is not held in memory on this node, or is running a message, so there is no copy in memory to compare");
        }

        var persistence = type.Persistence ?? throw new InvalidActorException(
            $"The storage of {typeof(TActor).FullNameInCode()} cannot read an actor's saved state");

        TActor? reloaded;
        if (eventSourced)
        {
            // GH-7060. The actor rebuilt from its events alone, up to the version the copy in memory reflects: the inline
            // snapshot is written from the very copy held in memory, so reading it back would hide a member a handler
            // changed without an event
            var eventStore = persistence as IEventSourcingFrameProvider ?? throw new InvalidActorException(
                $"The storage of {typeof(TActor).FullNameInCode()} is not an event store, so the actor cannot be rebuilt from its stream");
            reloaded = await eventStore.AggregateStreamAsync(runtime, typeof(TActor), typedId, version, tenantId, token)
                .ConfigureAwait(false) as TActor;
        }
        else
        {
            reloaded = await persistence.LoadActorAsync(runtime, typeof(TActor), typedId, tenantId, token)
                .ConfigureAwait(false) as TActor;
        }

        if (reloaded == null)
        {
            return new ActorRoundTrip(identity,
                [new ActorMemberDifference("(the actor)", "held in memory", eventSourced ? "its stream has no events" : "not found in storage")])
            {
                RebuiltFromStream = eventSourced
            };
        }

        var ignored = new HashSet<string>(ignoring ?? [], StringComparer.Ordinal);
        var differences = new List<ActorMemberDifference>();
        foreach (var member in membersOf(typeof(TActor)).Where(x => !ignored.Contains(x.Name)))
        {
            var before = describe(valueOf(member, inMemory));
            var after = describe(valueOf(member, reloaded));
            if (before != after) differences.Add(new ActorMemberDifference(member.Name, before, after));
        }

        return new ActorRoundTrip(identity, differences) { RebuiltFromStream = eventSourced };
    }

    /// <summary>
    ///     The reminders a handler of this actor scheduled or cancelled so far, for a unit test that calls the handler
    ///     directly, with no host running. One per reminder name, the last request for that name
    /// </summary>
    public static IReadOnlyList<RequestedReminder> RequestedReminders(this Actor actor) =>
        actor.PeekReminderRequests().Select(RequestedReminder.From).ToArray();

    /// <inheritdoc cref="RequestedReminders(Actor)" />
    public static IReadOnlyList<RequestedReminder> RequestedReminders(this EventSourcedActor actor) =>
        actor.PeekReminderRequests().Select(RequestedReminder.From).ToArray();

    // The members Wolverine's own base classes declare, such as the version and the last modified time the storage
    // keeps, are bookkeeping, not the actor's state: a database may round a time, for one
    private static bool isOwnMember(MemberInfo member) =>
        member.DeclaringType?.Assembly is { } assembly && assembly != typeof(Saga).Assembly &&
        assembly != typeof(Actor).Assembly;

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Called only from a method that requires unreferenced code")]
    private static IEnumerable<MemberInfo> membersOf(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(x => x.CanRead && x.GetIndexParameters().Length == 0 && isOwnMember(x))
                     .OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            yield return property;
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)
                     .Where(isOwnMember)
                     .OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            yield return field;
        }
    }

    private static object? valueOf(MemberInfo member, object target) => member switch
    {
        PropertyInfo p => p.GetValue(target),
        FieldInfo f => f.GetValue(target),
        _ => null
    };

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Called only from a method that requires dynamic code")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Called only from a method that requires unreferenced code")]
    private static string describe(object? value)
    {
        if (value == null) return "null";

        try
        {
            return JsonSerializer.Serialize(value, value.GetType());
        }
        catch (Exception)
        {
            // A value the serializer cannot write, such as a service, is compared by what it says it is
            return value.ToString() ?? value.GetType().Name;
        }
    }
}

/// <summary>GH-6949. What <see cref="ActorTesting.CheckActorRoundTripAsync{TActor}" /> found</summary>
public sealed record ActorRoundTrip(string Actor, IReadOnlyList<ActorMemberDifference> Differences)
{
    /// <summary>Whether the actor loaded from storage equals the copy held in memory</summary>
    public bool Passed => Differences.Count == 0;

    /// <summary>Throw an <see cref="ActorRoundTripException" /> naming every member that differs, unless it passed</summary>
    public void AssertPassed()
    {
        if (!Passed) throw new ActorRoundTripException(this);
    }

    /// <summary>
    ///     GH-7060. Whether the actor was rebuilt from its stream's events (an event-sourced actor) rather than loaded
    ///     from its saved state (a document actor)
    /// </summary>
    public bool RebuiltFromStream { get; init; }

    public override string ToString()
    {
        var reload = RebuiltFromStream ? "a rebuild from its stream" : "a reload";
        var after = RebuiltFromStream ? "after the rebuild from its stream" : "after the reload";
        return Passed
            ? $"Actor {Actor} survives {reload}"
            : $"Actor {Actor} does not survive {reload}: " + string.Join("; ",
                Differences.Select(x => $"{x.Member} is {x.InMemory} in memory and {x.Reloaded} {after}"));
    }
}

/// <summary>
///     GH-6949. One member of an actor that differs between the copy in memory and the reloaded one. For an event-sourced
///     actor (GH-7060), <see cref="Reloaded" /> is the value rebuilt from its stream
/// </summary>
public sealed record ActorMemberDifference(string Member, string InMemory, string Reloaded);

/// <summary>GH-6949. An actor that does not survive a save and a load</summary>
public sealed class ActorRoundTripException(ActorRoundTrip roundTrip) : Exception(roundTrip.ToString())
{
    public ActorRoundTrip RoundTrip { get; } = roundTrip;
}

/// <summary>
///     GH-6949. One reminder a handler asked for: scheduled, or cancelled when <see cref="Message" /> is null. A
///     recurring reminder with no first due time comes due one interval after its message's handler finishes
/// </summary>
public sealed record RequestedReminder(string Name, object? Message, DateTimeOffset? DueAt, TimeSpan? Interval,
    string? Cron, ActorReminderPolicy? Policy)
{
    /// <summary>Whether the handler cancelled this reminder</summary>
    public bool IsCancelled => Message == null;

    internal static RequestedReminder From(ActorReminderRequest request) =>
        new(request.Name, request.Message, request.Due, request.Interval, request.Cron, request.Policy);
}
