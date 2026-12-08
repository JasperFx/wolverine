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
///     GH-6257. Declare a recurring reminder on an actor type. Every actor of the type gets it when it is created: the
///     message type is built with its parameterless constructor (its actor id member, if it has one, set to the actor's
///     id) and delivered to the actor at the interval or on the cron schedule
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ActorReminderAttribute : Attribute
{
    public ActorReminderAttribute(string name, Type messageType)
    {
        Name = name;
        MessageType = messageType;
    }

    public string Name { get; }
    public Type MessageType { get; }

    /// <summary>Repeat every this many seconds</summary>
    public int IntervalSeconds { get; set; }

    /// <summary>Or repeat on this cron schedule</summary>
    public string? Cron { get; set; }
}

/// <summary>
///     A reminder an actor asked for, or cancelled, while handling a message
/// </summary>
internal sealed record ActorReminderRequest(string Name, object? Message, DateTimeOffset? Due, TimeSpan? Interval,
    string? Cron)
{
    public bool IsCancel => Message == null;

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reminder messages are application message types, rooted by handler discovery")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reminder messages are application message types, rooted by handler discovery")]
    public ActorReminder ToReminder(ActorType type, string identity, string? tenantId, DateTimeOffset now)
    {
        var tenant = ActorIdentity.NormalizeTenant(tenantId);
        var due = Due ?? (Interval.HasValue
            ? now + Interval.Value
            : CronSchedule.Parse(Cron!).NextOccurrence(now) ?? DateTimeOffset.MaxValue);

        return new ActorReminder
        {
            ActorUri = identity,
            Name = Name,
            Alias = type.Alias,
            TenantId = tenant,
            PlacementHash = ActorIdentity.PlacementHash(type.PlacementKeyFor(identity, tenant)),
            MessageType = Message!.GetType().ToMessageTypeName(),
            Body = JsonSerializer.Serialize(Message, Message.GetType()),
            NextDue = due,
            Interval = Interval,
            Cron = Cron
        };
    }
}

/// <summary>
///     The reminder changes of the message being handled, written with the actor's state and then applied to the slot's
///     memory once the message succeeded
/// </summary>
internal sealed record PendingActorReminders(string ActorUri, IReadOnlyList<ActorReminderChange> Changes, bool Written);
