using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx.Core;
using Wolverine.Util;
using JasperFx.Core.Reflection;

namespace Wolverine.Actors;

internal interface IActorReminderSource
{
    List<ActorReminderRequest>? TakeReminderRequests();
}

/// <summary>
///     The reminders an actor asked for, or cancelled, while handling the current message
/// </summary>
internal sealed class ActorReminderRequests
{
    private List<ActorReminderRequest>? _requests;

    public void Schedule(string name, object message, DateTimeOffset dueAt, ActorReminderPolicy? policy = null)
    {
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), dueAt, null,
            null) { Policy = validate(policy) });
    }

    public void Schedule(string name, object message, TimeSpan interval, DateTimeOffset? firstDue,
        ActorReminderPolicy? policy = null)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval), "Must be positive");
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), firstDue,
            interval, null) { Policy = validate(policy) });
    }

    public void Schedule(string name, object message, string cronExpression, ActorReminderPolicy? policy = null)
    {
        // Parsed now so a bad expression fails the handler, not the slot's reminder loop
        CronSchedule.Parse(cronExpression);
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), null, null,
            cronExpression) { Policy = validate(policy) });
    }

    // GH-6948. Checked in the handler, so a bad policy fails the message that asked for it
    internal static ActorReminderPolicy? validate(ActorReminderPolicy? policy)
    {
        if (policy == null || policy.IsDefault) return null;

        if (policy.Times is <= 0) throw new ArgumentOutOfRangeException(nameof(policy), "A reminder's Times must be positive");
        if (policy.Jitter is { } jitter && jitter < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(policy), "A reminder's Jitter cannot be negative");
        if (policy.DeliverWithin is { } window && window < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(policy), "A reminder's DeliverWithin cannot be negative");

        return policy;
    }

    public void Cancel(string name)
    {
        add(new ActorReminderRequest(name, null, null, null, null));
    }

    private void add(ActorReminderRequest request)
    {
        if (request.Name.IsEmpty()) throw new ArgumentOutOfRangeException(nameof(request), "A reminder needs a name");

        _requests ??= new List<ActorReminderRequest>();
        _requests.RemoveAll(x => x.Name == request.Name);
        _requests.Add(request);
    }

    /// <summary>GH-6949. What is asked for so far, without taking it</summary>
    public IReadOnlyList<ActorReminderRequest> Peek() => _requests?.ToArray() ?? [];

    public List<ActorReminderRequest>? Take()
    {
        var requests = _requests;
        _requests = null;
        return requests;
    }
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

    /// <summary>GH-6948. Fire nothing for missed occurrences, and carry on from the first occurrence after now</summary>
    public bool SkipMissed { get; set; }

    /// <summary>GH-6948. Delete the reminder after it fired this many times. 0, the default, for no limit</summary>
    public int Times { get; set; }

    /// <summary>GH-6948. Move each occurrence later by a random amount up to this many seconds. 0 for none</summary>
    public int JitterSeconds { get; set; }

    /// <summary>GH-6948. Skip an occurrence found more than this many seconds late. 0 for no limit</summary>
    public int DeliverWithinSeconds { get; set; }

    internal ActorReminderPolicy? Policy()
    {
        var policy = new ActorReminderPolicy
        {
            Missed = SkipMissed ? MissedReminders.Skip : MissedReminders.FireOnce,
            Times = Times > 0 ? Times : null,
            Jitter = JitterSeconds > 0 ? TimeSpan.FromSeconds(JitterSeconds) : null,
            DeliverWithin = DeliverWithinSeconds > 0 ? TimeSpan.FromSeconds(DeliverWithinSeconds) : null
        };

        return policy.IsDefault ? null : policy;
    }
}

/// <summary>
///     A reminder an actor asked for, or cancelled, while handling a message
/// </summary>
internal sealed record ActorReminderRequest(string Name, object? Message, DateTimeOffset? Due, TimeSpan? Interval,
    string? Cron)
{
    public bool IsCancel => Message == null;

    // GH-6948
    public ActorReminderPolicy? Policy { get; init; }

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
            Cron = Cron,
            Policy = Policy
        };
    }
}
