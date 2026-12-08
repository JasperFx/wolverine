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

    public void Schedule(string name, object message, DateTimeOffset dueAt)
    {
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), dueAt, null,
            null));
    }

    public void Schedule(string name, object message, TimeSpan interval, DateTimeOffset? firstDue)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval), "Must be positive");
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), firstDue,
            interval, null));
    }

    public void Schedule(string name, object message, string cronExpression)
    {
        // Parsed now so a bad expression fails the handler, not the slot's reminder loop
        CronSchedule.Parse(cronExpression);
        add(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), null, null,
            cronExpression));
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
