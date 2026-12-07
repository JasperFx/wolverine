using JasperFx.Core;
using Wolverine.Actors;

namespace Wolverine;

/// <summary>
///     GH-6255. A stateful saga that Wolverine keeps in memory on exactly one node of the cluster. An actor uses the
///     same handler methods and conventions as any <see cref="Saga" /> (<c>Start</c>, <c>Handle</c>,
///     <c>NotFound</c>, <c>MarkCompleted()</c>), but its messages are routed to the one slot of the actor topology
///     that owns it, processed strictly in order from the actor's own mailbox, and handled against the copy kept in
///     memory instead of a copy loaded from storage for every message. Its state is still saved on every message, and
///     the saga's optimistic concurrency check is the fence against a stale copy.
/// </summary>
/// <remarks>
///     Actors are opt-in: an application with actor types must call <c>opts.UseActors(...)</c>. Name the actor with
///     <see cref="Actors.ActorAttribute" /> so renaming the class does not orphan the actors already stored.
/// </remarks>
public abstract class Actor : Saga
{
    // Deliberately a private field: never serialized with the actor's state
    private List<ActorReminderRequest>? _reminderRequests;

    /// <summary>
    ///     GH-6257. Remind this actor once, at <paramref name="dueAt" />, by delivering <paramref name="message" /> to
    ///     its own mailbox. Replaces any reminder already scheduled under <paramref name="name" />. Durable: written with
    ///     this actor's state when the current message succeeds
    /// </summary>
    public void ScheduleReminder(string name, object message, DateTimeOffset dueAt)
    {
        request(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), dueAt, null,
            null));
    }

    /// <summary>
    ///     GH-6257. Remind this actor every <paramref name="interval" />, first at <paramref name="firstDue" /> or one
    ///     interval from now. Replaces any reminder already scheduled under <paramref name="name" />
    /// </summary>
    public void ScheduleReminder(string name, object message, TimeSpan interval, DateTimeOffset? firstDue = null)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval), "Must be positive");
        request(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), firstDue,
            interval, null));
    }

    /// <summary>
    ///     GH-6257. Remind this actor on a cron schedule. Replaces any reminder already scheduled under
    ///     <paramref name="name" />
    /// </summary>
    public void ScheduleReminder(string name, object message, string cronExpression)
    {
        // Parsed now so a bad expression fails the handler, not the slot's reminder loop
        CronSchedule.Parse(cronExpression);
        request(new ActorReminderRequest(name, message ?? throw new ArgumentNullException(nameof(message)), null,
            null, cronExpression));
    }

    /// <summary>
    ///     GH-6257. Cancel this actor's reminder of that name, if there is one
    /// </summary>
    public void CancelReminder(string name)
    {
        request(new ActorReminderRequest(name, null, null, null, null));
    }

    private void request(ActorReminderRequest request)
    {
        if (request.Name.IsEmpty()) throw new ArgumentOutOfRangeException(nameof(request), "A reminder needs a name");

        _reminderRequests ??= new List<ActorReminderRequest>();
        _reminderRequests.RemoveAll(x => x.Name == request.Name);
        _reminderRequests.Add(request);
    }

    internal List<ActorReminderRequest>? TakeReminderRequests()
    {
        var requests = _reminderRequests;
        _reminderRequests = null;
        return requests;
    }
}
