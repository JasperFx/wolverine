using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6372. The consistency boundary query of a command slice as <c>describe-event-model</c> reports it: what
///     <see cref="EventModelDescriptor.BoundaryQueryFor" /> computes from the slice's reads, narrowed per tag to the
///     events that can carry that tag.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="EventModelDescriptor.BoundaryQueryFor" /> puts every event a read model applies on every tag
///         the slice reads the model by. A Dynamic Consistency Boundary query item selects events of its types
///         <em>that carry its tag</em>, so an applied event that never carries the tag is never read through it:
///         <c>Registered</c>, tagged only by the guest, is not read through the room's tag. This keeps, on each
///         tag's term, the events the model says carry that tag, which is the query a handler's <c>Load()</c>
///         narrows with <c>AndEventsOfType</c> as far as the declarations can say. The body of <c>Load()</c> is
///         never read.
///     </para>
///     <para>
///         The tags an event carries are the ones some slice of the model reports for it
///         (<see cref="EventModelSliceDescriptor.EventTags" />): its <c>[DcbTag]</c> members, the typed tag rules
///         (<c>TagWith&lt;TEvent, TTag&gt;</c>), the members of a registered tag type, and a declaration's
///         <c>TaggedBy&lt;T&gt;()</c>. An event no slice reports tags for is kept on every term, because the model
///         cannot say it is not read there; an untyped tag rule is invisible to the model in the same way.
///     </para>
/// </remarks>
public static class EventModelBoundaryQueries
{
    /// <summary>The boundary query of <paramref name="slice" />, narrowed per tag to the events that can carry it.</summary>
    public static BoundaryQueryDescriptor For(EventModelDescriptor model, EventModelSliceDescriptor slice)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(slice);

        var query = model.BoundaryQueryFor(slice);
        if (query.IsEmpty) return query;

        var known = KnownEventTags(model);
        var terms = query.Terms
            .Select(term => term with
            {
                EventTypes = term.EventTypes.Where(type => carries(known, type, term.Tag)).ToList()
            })
            .ToList();

        return new BoundaryQueryDescriptor(terms);
    }

    /// <summary>
    ///     Every event the model reports tags for, with the union of the tags its slices report for it. An event
    ///     reported with no tags is left out: that says nothing about which tags it carries.
    /// </summary>
    public static IReadOnlyList<EmittedEventTags> KnownEventTags(EventModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var known = new List<EmittedEventTags>();
        foreach (var tagged in model.Slices.SelectMany(x => x.EventTags).Where(x => x.Tags.Count > 0))
        {
            var index = known.FindIndex(x => EventModelSliceDescriptor.SameType(x.Event, tagged.Event));
            if (index < 0)
            {
                known.Add(tagged);
                continue;
            }

            known[index] = known[index] with { Tags = known[index].Tags.Union(tagged.Tags, StringComparer.Ordinal).ToList() };
        }

        return known;
    }

    private static bool carries(IReadOnlyList<EmittedEventTags> known, TypeDescriptor eventType, string tag)
    {
        var tags = known.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.Event, eventType));
        return tags is null || tags.Tags.Contains(tag, StringComparer.Ordinal);
    }
}
