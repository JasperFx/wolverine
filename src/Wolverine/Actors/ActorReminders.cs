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
    ///     When this reminder comes due after firing at <paramref name="now" />, or null for a reminder that fires once.
    ///     Occurrences missed while nothing was running are not caught up: having fired once for all of them, an interval
    ///     reminder resumes one interval from now
    /// </summary>
    public DateTimeOffset? NextAfter(DateTimeOffset now)
    {
        if (Interval is { } interval && interval > TimeSpan.Zero)
        {
            var next = NextDue + interval;
            return next > now ? next : now + interval;
        }

        if (Cron.IsNotEmpty())
        {
            return CronSchedule.Parse(Cron!).NextOccurrence(now);
        }

        return null;
    }
}

/// <summary>
///     GH-6257. A change to an actor's reminders: an upsert of one reminder, or the deletion of one by name
/// </summary>
public sealed record ActorReminderChange(string ActorUri, string Name, ActorReminder? Upsert)
{
    public bool IsDelete => Upsert == null;

    public static ActorReminderChange Replace(ActorReminder reminder) => new(reminder.ActorUri, reminder.Name, reminder);

    public static ActorReminderChange Delete(string actorUri, string name) => new(actorUri, name, null);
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
    ///     tenant database, and the changes are written right after the commit instead
    /// </summary>
    Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token);
}

/// <summary>
///     The reminder changes of the message being handled, written with the actor's state and then applied to the slot's
///     memory once the message succeeded
/// </summary>
internal sealed record PendingActorReminders(string ActorUri, IReadOnlyList<ActorReminderChange> Changes, bool Written);
