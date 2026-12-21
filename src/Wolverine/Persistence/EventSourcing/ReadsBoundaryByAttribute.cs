namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     GH-6808. States the tag types a DCB handler's <c>Load()</c> builds its <c>EventTagQuery</c> from, for
///     <c>describe-event-model</c>. It changes nothing at runtime: the query is still whatever <c>Load()</c> returns.
/// </summary>
/// <remarks>
///     <para>
///         Wolverine never reads the body of <c>Load()</c>, so when a command carries more than one tag and the events its
///         <see cref="DcbModelAttribute">[DcbModel]</see> folds carry more than one of them, the derived Event Model has
///         to assume the boundary may be read by any of them, and a declaration that reads by fewer is reported as a
///         <c>SourceDisagreement</c>. With this attribute the derived model reads the boundary by exactly the tag types it
///         names, so the hotspot is raised only when they disagree with the declaration, or when one of them is a tag no
///         event the model folds carries.
///     </para>
///     <para>
///         Put it on the <c>Load()</c> / <c>Before()</c> method that returns the <c>EventTagQuery</c>, on the handler
///         method, or on the handler class. Without it, nothing changes.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     public static class CheckOutHandler
///     {
///         [ReadsBoundaryBy(typeof(BookingId))]
///         public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);
///
///         public static CheckedOut Handle(CheckOut command, [DcbModel] CheckOutDecision decision) => ...;
///     }
///     </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class ReadsBoundaryByAttribute : Attribute
{
    public ReadsBoundaryByAttribute(params Type[] tagTypes)
    {
        ArgumentNullException.ThrowIfNull(tagTypes);
        if (tagTypes.Length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tagTypes), "Name at least one tag type the boundary is read by");
        }

        TagTypes = tagTypes;
    }

    /// <summary>
    ///     The tag types the boundary query is built from
    /// </summary>
    public Type[] TagTypes { get; }
}
