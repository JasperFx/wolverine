using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx.Core;
using Wolverine.Util;

namespace Wolverine.Actors;

/// <summary>
///     GH-6257. One durable reminder of one actor: a row of the <c>wolverine_actor_reminders</c> table, keyed by the
///     actor's identity and the reminder's name. When it comes due, the node that owns the actor's slot puts the
///     reminder's message in the actor's own mailbox.
/// </summary>
public sealed record ActorReminder
{
    /// <summary>The actor's identity</summary>
    public required string ActorUri { get; init; }

    /// <summary>The reminder's name, unique per actor. Scheduling a reminder under a name replaces the earlier one</summary>
    public required string Name { get; init; }

    public required string Alias { get; init; }

    public string? TenantId { get; init; }

    /// <summary>The same placement hash as the actor's registry row</summary>
    public long PlacementHash { get; init; }

    /// <summary>The Wolverine message type name of the message the reminder delivers</summary>
    public required string MessageType { get; init; }

    /// <summary>The message the reminder delivers, as JSON</summary>
    public required string Body { get; init; }

    /// <summary>When it next comes due</summary>
    public DateTimeOffset NextDue { get; init; }

    /// <summary>Set for a reminder that repeats at a fixed interval</summary>
    public TimeSpan? Interval { get; init; }

    /// <summary>Set for a reminder that repeats on a cron schedule</summary>
    public string? Cron { get; init; }

    /// <summary>True for a reminder that fires once and is then deleted</summary>
    public bool IsOnce => Interval == null && Cron.IsEmpty();

    /// <summary>
    ///     GH-6948. What to do about missed occurrences, when the reminder ends, how far its occurrences are spread out
    ///     and how late one may still be delivered. Null for a reminder with no policy, which behaves as reminders always
    ///     have
    /// </summary>
    public ActorReminderPolicy? Policy { get; init; }

    /// <summary>GH-6948. How many times this reminder has fired, counted for <see cref="ActorReminderPolicy.Times" /></summary>
    public int Fired { get; init; }

    /// <summary>
    ///     GH-6948. When the slot delivers this occurrence: <see cref="NextDue" />, moved later by the reminder's jitter,
    ///     if it has one. The move is the same for one occurrence of one reminder every time it is worked out, so a
    ///     restart does not reshuffle it
    /// </summary>
    public DateTimeOffset DueAt => Policy?.Jitter is { } jitter && jitter > TimeSpan.Zero
        ? NextDue + jitterFor(jitter)
        : NextDue;

    private TimeSpan jitterFor(TimeSpan jitter)
    {
        var seed = $"{ActorUri}|{Name}|{NextDue.UtcTicks}".GetDeterministicHashCode();
        var fraction = (uint)seed / (double)uint.MaxValue;
        return TimeSpan.FromTicks((long)(jitter.Ticks * fraction));
    }

    /// <summary>
    ///     When this reminder comes due after firing at <paramref name="now" />, or null for a reminder that fires once.
    ///     Occurrences missed while nothing was running are not caught up: having fired once for all of them, an interval
    ///     reminder resumes one interval from now, or, when it skips missed occurrences, at the first occurrence of its
    ///     schedule after now
    /// </summary>
    public DateTimeOffset? NextAfter(DateTimeOffset now)
    {
        if (Interval is { } interval && interval > TimeSpan.Zero)
        {
            var next = NextDue + interval;
            if (next > now) return next;

            // GH-6948. Skipping keeps to the reminder's own schedule
            if (Policy?.Missed == MissedReminders.Skip)
            {
                var behind = (now - NextDue).Ticks / interval.Ticks + 1;
                return NextDue + TimeSpan.FromTicks(interval.Ticks * behind);
            }

            return now + interval;
        }

        if (Cron.IsNotEmpty())
        {
            return CronSchedule.Parse(Cron!).NextOccurrence(now);
        }

        return null;
    }

    /// <summary>
    ///     GH-6948. This reminder after it fired at <paramref name="now" />: its next occurrence, counted, or null when it
    ///     is done because it fires once, has reached its <see cref="ActorReminderPolicy.Times" /> or would next come due
    ///     after its <see cref="ActorReminderPolicy.Until" />
    /// </summary>
    public ActorReminder? AfterFiring(DateTimeOffset now)
    {
        var fired = Fired + 1;
        if (Policy?.Times is { } times && fired >= times) return null;

        var next = NextAfter(now);
        if (next == null) return null;
        if (Policy?.Until is { } until && next.Value > until) return null;

        return this with { NextDue = next.Value, Fired = fired };
    }

    /// <summary>
    ///     GH-6948. This reminder with its occurrence found at <paramref name="now" /> skipped instead of fired: its next
    ///     occurrence after now, not counted as a firing, or null when there is none
    /// </summary>
    public ActorReminder? Skipped(DateTimeOffset now)
    {
        var skipping = this with { Policy = (Policy ?? new ActorReminderPolicy()) with { Missed = MissedReminders.Skip } };
        var next = skipping.NextAfter(now);
        if (next == null) return null;
        if (Policy?.Until is { } until && next.Value > until) return null;

        return this with { NextDue = next.Value };
    }

    /// <summary>
    ///     GH-6948. Whether the slot should skip this occurrence rather than fire it, finding it at <paramref name="now" />:
    ///     the reminder ended, the occurrence is later than its delivery window, or the reminder skips missed occurrences
    ///     and this one was missed. An occurrence counts as missed once the reminder's next occurrence has come due too
    /// </summary>
    public bool ShouldSkipAt(DateTimeOffset now)
    {
        if (Policy is not { } policy) return false;
        if (policy.Until is { } until && now > until) return true;

        var late = now - DueAt;
        if (policy.DeliverWithin is { } window && late > window) return true;

        if (policy.Missed != MissedReminders.Skip || IsOnce) return false;

        var following = Interval is { } interval && interval > TimeSpan.Zero
            ? NextDue + interval
            : Cron.IsNotEmpty() ? CronSchedule.Parse(Cron!).NextOccurrence(NextDue) : null;

        return following.HasValue && following.Value <= now;
    }
}

/// <summary>
///     GH-6948. What a reminder does about the occurrences it missed while its slot had no owner or its actor was paused
/// </summary>
public enum MissedReminders
{
    /// <summary>Fire once for all of them, and carry on from now. What a reminder with no policy does</summary>
    FireOnce,

    /// <summary>Fire nothing for them, and carry on from the first occurrence of the reminder's schedule after now</summary>
    Skip
}

/// <summary>
///     GH-6948. Optional settings of one reminder. A reminder without them behaves as reminders always have
/// </summary>
public sealed partial record ActorReminderPolicy
{
    /// <summary>What to do about missed occurrences. <see cref="MissedReminders.FireOnce" /> by default</summary>
    public MissedReminders Missed { get; init; }

    /// <summary>The reminder deletes itself once this time has passed</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>The reminder deletes itself after firing this many times</summary>
    public int? Times { get; init; }

    /// <summary>
    ///     Move each occurrence later by a random amount up to this, so many reminders on the same schedule do not all come
    ///     due at once. The move of one occurrence of one reminder is always the same
    /// </summary>
    public TimeSpan? Jitter { get; init; }

    /// <summary>An occurrence found later than this is skipped, not fired. A one-time reminder skipped this way is deleted</summary>
    public TimeSpan? DeliverWithin { get; init; }

    /// <summary>Whether this policy changes nothing</summary>
    public bool IsDefault => Missed == MissedReminders.FireOnce && Until == null && Times == null && Jitter == null &&
                             DeliverWithin == null;

    /// <summary>A short description, such as "skips missed occurrences, at most 3 times"</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if (Missed == MissedReminders.Skip) parts.Add("skips missed occurrences");
        if (Until is { } until) parts.Add($"until {until:u}");
        if (Times is { } times) parts.Add($"at most {times} times");
        if (Jitter is { } jitter) parts.Add($"jitter of {jitter}");
        if (DeliverWithin is { } window) parts.Add($"delivered within {window}");
        return parts.Count == 0 ? "no policy" : string.Join(", ", parts);
    }

    private sealed record Stored(string? Missed, DateTimeOffset? Until, int? Times, long? JitterMs, long? DeliverWithinMs,
        int? Fired);

    /// <summary>
    ///     GH-6948. The policy and the firing count of a reminder as one nullable text value, the way the message stores
    ///     keep them. Null for a reminder with no policy that has not been counted
    /// </summary>
    public static string? Write(ActorReminderPolicy? policy, int fired)
    {
        if ((policy == null || policy.IsDefault) && fired == 0) return null;

        return JsonSerializer.Serialize(new Stored(
            policy?.Missed == MissedReminders.Skip ? "skip" : null,
            policy?.Until,
            policy?.Times,
            policy?.Jitter is { } jitter ? (long)jitter.TotalMilliseconds : null,
            policy?.DeliverWithin is { } window ? (long)window.TotalMilliseconds : null,
            fired == 0 ? null : fired), StoredContext.Default.Stored);
    }

    /// <summary>GH-6948. Read back what <see cref="Write" /> wrote</summary>
    public static (ActorReminderPolicy? Policy, int Fired) Read(string? stored)
    {
        if (stored.IsEmpty()) return (null, 0);

        var value = JsonSerializer.Deserialize(stored!, StoredContext.Default.Stored);
        if (value == null) return (null, 0);

        var policy = new ActorReminderPolicy
        {
            Missed = value.Missed == "skip" ? MissedReminders.Skip : MissedReminders.FireOnce,
            Until = value.Until,
            Times = value.Times,
            Jitter = value.JitterMs is { } jitter ? TimeSpan.FromMilliseconds(jitter) : null,
            DeliverWithin = value.DeliverWithinMs is { } window ? TimeSpan.FromMilliseconds(window) : null
        };

        return (policy.IsDefault ? null : policy, value.Fired ?? 0);
    }

    [System.Text.Json.Serialization.JsonSerializable(typeof(Stored))]
    [System.Text.Json.Serialization.JsonSourceGenerationOptions(
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
    private sealed partial class StoredContext : System.Text.Json.Serialization.JsonSerializerContext;
}

/// <summary>
///     GH-6257. A change to an actor's reminders: an upsert of one reminder, or the deletion of one by name
/// </summary>
public sealed record ActorReminderChange(string ActorUri, string Name, ActorReminder? Upsert)
{
    /// <summary>
    ///     How far a stored time may be from the one in memory and still be the same occurrence: the message stores keep
    ///     fewer decimals of a second than .NET does
    /// </summary>
    internal static readonly TimeSpan DueTolerance = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 2);

    public bool IsDelete => Upsert == null;

    /// <summary>
    ///     Set on the change that a delivered reminder makes to itself: make the change only if the stored reminder is
    ///     still at the occurrence that was delivered. Two nodes can own an actor's slot for a short time, and each then
    ///     delivers the reminder from its own memory. Only one of them can move the stored reminder on, and the other one
    ///     fails with a <see cref="StaleActorReminderException" />. Null for a change that always applies
    /// </summary>
    public DateTimeOffset? IfStillDueAt { get; init; }

    /// <summary>
    ///     Whether this change may be made to a stored reminder that next comes due at <paramref name="storedDue" />, or
    ///     to none, with null
    /// </summary>
    internal bool AppliesTo(DateTimeOffset? storedDue) =>
        IfStillDueAt is not { } expected || (storedDue is { } due && IsSameOccurrence(due, expected));

    internal static bool IsSameOccurrence(DateTimeOffset one, DateTimeOffset other, TimeSpan? tolerance = null) =>
        (one - other).Duration() <= (tolerance ?? DueTolerance);

    public static ActorReminderChange Replace(ActorReminder reminder) => new(reminder.ActorUri, reminder.Name, reminder);

    public static ActorReminderChange Delete(string actorUri, string name) => new(actorUri, name, null);
}

/// <summary>
///     A reminder was delivered to its actor, but the stored reminder is no longer at the occurrence that was delivered:
///     another node that owned the actor's slot at the same time fired it, or replaced or cancelled it. Nothing the
///     delivered message did is committed, and it is not tried again. Not a <see cref="JasperFx.ConcurrencyException" />,
///     which would be retried
/// </summary>
public class StaleActorReminderException : Exception
{
    public StaleActorReminderException(string actorUri, string reminderName, DateTimeOffset due) : base(
        $"Reminder '{reminderName}' of actor {actorUri}, due at {due:O}, was already fired, replaced or cancelled by another node")
    {
        ActorUri = actorUri;
        ReminderName = reminderName;
        Due = due;
    }

    internal StaleActorReminderException(ActorReminderChange change) : this(change.ActorUri, change.Name,
        change.IfStillDueAt ?? default)
    {
    }

    /// <summary>The actor's identity</summary>
    public string ActorUri { get; }

    /// <summary>The name of the reminder that was delivered</summary>
    public string ReminderName { get; }

    /// <summary>The occurrence that was delivered</summary>
    public DateTimeOffset Due { get; }

    /// <summary>
    ///     Whether a store failed with this exception, directly or wrapped in one of its own
    /// </summary>
    internal static bool IsCauseOf(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is StaleActorReminderException) return true;
            if (e is AggregateException aggregate && aggregate.InnerExceptions.Any(IsCauseOf)) return true;
        }

        return false;
    }
}

/// <summary>
///     GH-6257. Implemented by an envelope transaction that can write actor reminder changes into the same transaction
///     as the actor's own state, so that a reminder cannot fire without its effect being saved, nor be saved without
///     firing
/// </summary>
public interface IActorReminderTransaction
{
    /// <summary>
    ///     Write the changes in this transaction. False when this transaction cannot reach the reminder table, such as a
    ///     tenant database, and the changes are written right after the commit instead. A change whose
    ///     <see cref="ActorReminderChange.IfStillDueAt" /> no longer matches the stored reminder fails the transaction
    ///     with a <see cref="StaleActorReminderException" />, here or when it is committed
    /// </summary>
    Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token);
}

/// <summary>
///     The reminder changes of the message being handled, written with the actor's state and then applied to the slot's
///     memory once the message succeeded
/// </summary>
internal sealed record PendingActorReminders(string ActorUri, IReadOnlyList<ActorReminderChange> Changes, bool Written);
