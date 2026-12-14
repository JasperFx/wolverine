using JasperFx.Events.EventModeling;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     Declare the Event Modeling <see cref="SlicePattern" /> of a message handler or HTTP endpoint when the default
///     Wolverine derives is not the answer (GH-4395).
/// </summary>
/// <remarks>
///     <para>
///         A handler signature cannot tell a <see cref="SlicePattern.Command" /> from an
///         <see cref="SlicePattern.Automation" />: that depends on <em>why</em> the message arrived -- a person asked
///         for it, or the system reacted to something. This attribute puts the answer next to the code, the same way
///         <see cref="EmitsAttribute" /> does for event types. It is read on the <see cref="EventModelProvenance.Derived" />
///         rung and it is purely diagnostic: nothing about dispatch, codegen or persistence reads it.
///     </para>
///     <para>
///         <b>How a slice's pattern is decided</b> (GH-6553), first match wins:
///     </para>
///     <list type="number">
///         <item>A declared pattern always wins: this attribute, on the handler or endpoint method, else on its type, or the
///             pattern a declared Event Model gives the slice. Nothing inferred overrides it, and it raises no disagreement.</item>
///         <item>An HTTP endpoint, by its verb: a <c>GET</c> is a <see cref="SlicePattern.Query" />; <c>POST</c>,
///             <c>PUT</c>, <c>PATCH</c> and <c>DELETE</c> are a <see cref="SlicePattern.Command" />.</item>
///         <item>Everything else is a <see cref="SlicePattern.Command" />: a message handler, whoever produces its message and
///             whatever its input is, a <see cref="Wolverine.TimeoutMessage" />, a cron-scheduled message, a gRPC RPC.</item>
///     </list>
///     <para>
///         A listener on an endpoint named with <c>.ExternalSystem("...")</c> then makes the slice a
///         <see cref="SlicePattern.Translation" />, unless this attribute says otherwise. <see cref="SlicePattern.Automation" />
///         is only ever declared, never inferred. Before 7.2 a message handler produced by another handler was promoted to
///         an Automation, and a timeout or a cron schedule was one from its trigger.
///     </para>
///     <para>
///         When this attribute and a declared Event Model disagree, the merge reports the disagreement rather than
///         choosing silently, so a stale attribute shows up.
///     </para>
///     <para>
///         Put it on the handler method, or on the handler type when every method of it has the same
///         pattern. A declaration on the method wins over one on the type.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [SlicePattern(SlicePattern.Automation)]
///     public static AssignIssue Handle(IssueOpened opened)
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
