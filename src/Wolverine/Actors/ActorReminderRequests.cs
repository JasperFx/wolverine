using JasperFx.Core;
using JasperFx.Core.Reflection;

namespace Wolverine.Actors;

/// <summary>
///     GH-6258. What makes a saga type an actor
/// </summary>
public static class ActorTypes
{
    /// <summary>
    ///     Is this saga type an actor: an <see cref="Actor" /> or an <see cref="EventSourcedActor" />?
    /// </summary>
    public static bool IsActorType(Type type) => type.CanBeCastTo<Actor>() || type.CanBeCastTo<EventSourcedActor>();
}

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
