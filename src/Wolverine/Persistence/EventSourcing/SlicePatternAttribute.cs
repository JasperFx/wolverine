using JasperFx.Events.EventModeling;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     Declare the Event Modeling <see cref="SlicePattern" /> of a message handler when nothing in the
///     code can derive it (GH-4395).
/// </summary>
/// <remarks>
///     <para>
///         A message handler's slice is a <see cref="SlicePattern.Command" /> or an
///         <see cref="SlicePattern.Automation" /> depending on <em>why</em> the message arrived -- a person
///         asked for it, or the system reacted to something -- and a handler signature cannot tell the two
///         apart, so Wolverine leaves the pattern unclaimed (GH-4387). The model can answer when another slice
///         in this application hands the message off, but a message that comes from another service over a
///         broker, from a hosted service, or from a controller that is not a Wolverine endpoint has no
///         producer in the model at all, and its slice carries no pattern.
///     </para>
///     <para>
///         This attribute puts the fact back next to the code, the same way <see cref="EmitsAttribute" />
///         does for event types. It is read on the <see cref="EventModelProvenance.Derived" /> rung and it
///         is purely diagnostic: nothing about dispatch, codegen or persistence reads it, so a wrong or stale
///         declaration costs a claim that disagrees with the board, which is exactly the drift the merge
///         exists to surface.
///     </para>
///     <para>
///         <b>How a message handler's pattern is decided</b> (GH-6373), first match wins:
///     </para>
///     <list type="number">
///         <item>A <see cref="Wolverine.TimeoutMessage" /> or a cron-scheduled message: <see cref="SlicePattern.Automation" />, from the trigger.</item>
///         <item>A listener on an endpoint named with <c>.ExternalSystem("...")</c>: <see cref="SlicePattern.Translation" />, from the trigger.</item>
///         <item>This attribute, on the handler method, else on the handler type.</item>
///         <item>Another message handler of this application produces the message -- returns it as an event or a
///             cascaded, scheduled or delayed message, as a single value, a <c>Task</c> of one, a tuple member or a
///             typed collection (<c>IEnumerable&lt;T&gt;</c>, <c>T[]</c>, <c>List&lt;T&gt;</c>, <c>IAsyncEnumerable&lt;T&gt;</c>):
///             <see cref="SlicePattern.Automation" />.</item>
///         <item>Otherwise none: the code cannot say.</item>
///     </list>
///     <para>
///         A message sent imperatively through <c>IMessageBus</c>, put in <c>OutgoingMessages</c>, or returned from
///         an HTTP endpoint or a gRPC service is not evidence for rule 4, because the derived source cannot see it,
///         so a handler of such a message is promoted by nothing. When that is not the answer, declare it. GH-6409: a
///         message the sending handler declares with <c>[Sends]</c> or <c>[Schedules]</c> is evidence, as a returned one is.
///     </para>
///     <para>
///         <b>On an HTTP endpoint it overrides the route</b> (GH-6373). A route says how a request arrives, not why,
///         so an endpoint standing in for a feed from outside is a <see cref="SlicePattern.Translation" /> and one a
///         scheduler calls is an <see cref="SlicePattern.Automation" />. Without it, a route derives
///         <see cref="SlicePattern.Command" />, or <see cref="SlicePattern.Query" /> for a <c>GET</c> that writes
///         nothing. A gRPC RPC, a schedule and an inbound external system still derive the pattern from the
///         trigger, and the attribute does not contradict them.
///     </para>
///     <para>
///         Put it on the handler method, or on the handler type when every method of it has the same
///         pattern. A declaration on the method wins over one on the type.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [SlicePattern(SlicePattern.Command)]
///     public static IssueAssigned Handle(AssignIssue command, IssueRepository issues)
///     </code>
/// </example>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class SlicePatternAttribute : Attribute
{
    public SlicePatternAttribute(SlicePattern pattern)
    {
        Pattern = pattern;
    }

    /// <summary>The slice pattern this handler declares.</summary>
    public SlicePattern Pattern { get; }
}
