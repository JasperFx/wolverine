namespace Wolverine.Attributes;

/// <summary>
///     GH-6409. <b>Purely diagnostic: this attribute changes no behavior.</b> Declares the messages a handler, saga or
///     actor method schedules for later when its signature can't say so: through <c>IMessageBus.ScheduleAsync()</c>,
///     or for an actor, as a reminder through <c>ScheduleReminder()</c>. Nothing about dispatch, code generation,
///     persistence or the reminders themselves reads it. <c>saga-flow</c> draws each one as a scheduled message, the
///     derived Event Model (<c>describe-event-model</c>) records the slice handling it as scheduled by this one, and the
///     saga's <c>SagaMethodDescriptor.Scheduled</c> carries it, so CritterWatch draws it too.
/// </summary>
/// <remarks>
///     <para>
///         Usually unnecessary. A method that returns a <see cref="TimeoutMessage" /> or a
///         <c>ScheduledMessage&lt;T&gt;</c> needs none: the signature already says it.
///     </para>
///     <para>
///         For an actor reminder, name the reminder with <see cref="Reminder" />, the same name the method passes to
///         <c>ScheduleReminder()</c>. A reminder delivers its message to the actor itself, so the host refuses to start
///         when an actor declares a reminder whose message the actor doesn't handle, as it does for
///         <c>[ActorReminder]</c>.
///     </para>
///     <para>
///         <b>Additive</b>, like <see cref="Wolverine.Persistence.EventSourcing.EmitsAttribute" />: the types named here
///         are added to whatever the signature already says. Put it on the method, or on the handler type when every
///         method of it schedules the same messages. Repeat it freely; the declarations accumulate.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [Schedules(typeof(DeviceWentQuiet), Reminder = "went-quiet")]
///     public void Handle(DeviceReading reading)
///     {
///         ScheduleReminder("went-quiet", new DeviceWentQuiet(), DateTimeOffset.UtcNow.AddMinutes(15));
///     }
///     </code>
/// </example>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class SchedulesAttribute : Attribute
{
    public SchedulesAttribute(params Type[] messageTypes)
    {
        MessageTypes = messageTypes ?? Array.Empty<Type>();
    }

    /// <summary>The message types this method schedules, in declaration order.</summary>
    public IReadOnlyList<Type> MessageTypes { get; }

    /// <summary>
    ///     For an actor, the name of the reminder the method schedules with <c>ScheduleReminder()</c>. A reminder
    ///     delivers one message, so a declaration with a reminder name names exactly one message type
    /// </summary>
    public string? Reminder { get; set; }
}
