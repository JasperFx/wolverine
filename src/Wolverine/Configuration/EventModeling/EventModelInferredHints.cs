using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6047 (jasperfx#1308). What a forward step -- <c>scaffold</c>, <c>scaffold --pending-specs</c>,
///     <c>write-specs</c> -- says about the hints of a slice its definition marks with <c>.Inferred()</c>: one finding
///     per guess, with the stable code Bobcat's import gives the same guess, so a guess is never acted on silently.
/// </summary>
/// <remarks>
///     The codes are keyed on <see cref="InferredHintDescriptor.Role" />, the stable name of a hint:
///     <list type="bullet">
///         <item><see cref="EventModelRole.StartsStream" />: <c>inferred-stream-start</c>.</item>
///         <item>
///             <see cref="EventModelRole.AggregateTypes" />: <c>stream-start-unknown</c> when no slice of the model starts
///             that aggregate's stream (so whether this one does is the open question), else <c>inferred-against</c>.
///             The marker carries no reason, so the model tells the two apart only this way.
///         </item>
///         <item>
///             More than one <see cref="EventModelRole.AggregateTypes" /> entry, or a <see cref="EventModelRole.DeciderModel" />
///             entry: one <c>several-streams</c> for the slice.
///         </item>
///         <item><see cref="EventModelRole.Pattern" />: <c>inferred-pattern</c>.</item>
///         <item><see cref="EventModelRole.TriggerKind" /> and <see cref="EventModelRole.TriggerLabel" />: <c>inferred-trigger</c>.</item>
///     </list>
/// </remarks>
public static class EventModelInferredHints
{
    /// <summary>A slice decides against an aggregate the definition marks as inferred.</summary>
    public const string InferredAgainst = "inferred-against";

    /// <summary>A slice starts a stream, and the definition marks that as inferred.</summary>
    public const string InferredStreamStart = "inferred-stream-start";

    /// <summary>
    ///     A slice decides against an inferred aggregate whose stream no slice of the model starts, so whether this
    ///     one starts it is unknown.
    /// </summary>
    public const string StreamStartUnknown = "stream-start-unknown";

    /// <summary>A slice draws on several streams, or a DCB decider, and at least one of them is inferred.</summary>
    public const string SeveralStreams = "several-streams";

    /// <summary>The slice's pattern is marked as inferred.</summary>
    public const string InferredPattern = "inferred-pattern";

    /// <summary>How (or by whom) the slice is triggered is marked as inferred.</summary>
    public const string InferredTrigger = "inferred-trigger";

    /// <summary>One guess on a slice, as a forward step reports it.</summary>
    /// <param name="Code">A stable code, one of the constants on <see cref="EventModelInferredHints" />.</param>
    /// <param name="Slice">The slice's name.</param>
    /// <param name="Message">What the guess is and what to do about it; may be reworded, unlike the code.</param>
    /// <param name="Hints">The marked hints the finding is about.</param>
    public sealed record Finding(string Code, string Slice, string Message, IReadOnlyList<InferredHintDescriptor> Hints)
    {
        /// <summary>The aggregate (or decider model) names the finding is about.</summary>
        public IReadOnlyList<string> Aggregates => Hints.Where(x => x.Type is not null).Select(x => x.Type!.Name)
            .Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     The findings for one slice, in the order its hints were marked, with the slice's <c>several-streams</c> last.
    ///     Empty for a slice with no <c>.Inferred()</c> marker.
    /// </summary>
    public static IReadOnlyList<Finding> For(EventModelDescriptor model, EventModelSliceDescriptor slice)
    {
        if (slice.InferredHints.Count == 0) return Array.Empty<Finding>();

        var findings = new List<Finding>();
        foreach (var hint in slice.InferredHints)
        {
            var marker = markerOf(slice, hint);
            var confirmed = slice.IsConfirmed(hint) ? " The code already agrees, so deleting the marker confirms it." : "";
            var guess = $"'{Describe(hint)}' is marked .Inferred() on the model: a guess, not a decision.";
            switch (hint.Role)
            {
                case EventModelRole.StartsStream:
                    findings.Add(new Finding(InferredStreamStart, slice.Name,
                        $"{guess} It was taken as declared. Decide it, then delete {marker}.{confirmed}", [hint]));
                    break;

                case EventModelRole.AggregateTypes:
                    if (hint.Type is { } aggregate && !startedAnywhere(model, aggregate))
                    {
                        findings.Add(new Finding(StreamStartUnknown, slice.Name,
                            $"{guess} No slice in the model starts the {aggregate.Name} stream, so whether this one starts it is unknown; it was taken to append. " +
                            $"If it starts the stream, declare .StartsStream<{aggregate.Name}>() instead. Then delete {marker}.{confirmed}", [hint]));
                    }
                    else
                    {
                        findings.Add(new Finding(InferredAgainst, slice.Name,
                            $"{guess} It was taken as declared. Decide it, then delete {marker}.{confirmed}", [hint]));
                    }

                    break;

                case EventModelRole.DeciderModel:
                    // Reported once below, as several-streams
                    break;

                case EventModelRole.Pattern:
                    findings.Add(new Finding(InferredPattern, slice.Name,
                        $"{guess} It was taken as declared. Decide it, then delete {marker}.{confirmed}", [hint]));
                    break;

                case EventModelRole.TriggerKind:
                case EventModelRole.TriggerLabel:
                    findings.Add(new Finding(InferredTrigger, slice.Name,
                        $"{guess} It was taken as declared. Decide it, then delete {marker}.{confirmed}", [hint]));
                    break;

                default:
                    // A role a later JasperFx makes markable: still reported, under a code named for the role
                    findings.Add(new Finding($"inferred-{kebab(hint.Role.ToString())}", slice.Name,
                        $"{guess} Decide it, then delete {marker}.{confirmed}", [hint]));
                    break;
            }
        }

        var streams = slice.InferredHints.Where(x => x.Role == EventModelRole.AggregateTypes).ToList();
        var deciders = slice.InferredHints.Where(x => x.Role == EventModelRole.DeciderModel).ToList();
        if (streams.Count > 1 || deciders.Count > 0)
        {
            var hints = streams.Concat(deciders).ToList();
            findings.Add(new Finding(SeveralStreams, slice.Name,
                $"the slice draws on several streams or a DCB decider, and the model marks {string.Join(", ", hints.Select(x => $"'{Describe(x)}'"))} .Inferred(): " +
                "where it decides is a design decision, not a guess to keep. Decide it, then delete .Inferred().", hints));
        }

        return findings;
    }

    /// <summary>
    ///     The guess as the TODO comment in generated code names it: <c>inferred: decides against Appointment</c>.
    ///     One line per marked hint, in the order they were marked.
    /// </summary>
    public static IReadOnlyList<string> TodoLines(EventModelSliceDescriptor slice)
        => slice.InferredHints
            .Select(x => $"TODO: inferred: {Describe(x)} -- a guess on the model. Decide it, then delete {markerOf(slice, x)}")
            .ToList();

    // As JasperFx's own hotspot text says it: the chapter default's marker is the one after ForAggregate
    private static string markerOf(EventModelSliceDescriptor slice, InferredHintDescriptor hint)
        => hint.Role == EventModelRole.AggregateTypes && slice.AggregateDeclaration == AggregateDeclaration.Default
            ? "the .Inferred() after ForAggregate"
            : ".Inferred()";

    /// <summary>A marked hint in words: <c>decides against Appointment</c>, <c>starts the HomeCheck stream</c>.</summary>
    public static string Describe(InferredHintDescriptor hint) => hint.Role switch
    {
        EventModelRole.AggregateTypes => $"decides against {hint.Value}",
        EventModelRole.StartsStream => $"starts the {hint.Value} stream",
        EventModelRole.DeciderModel => $"decides through the DCB model {hint.Value}",
        EventModelRole.Pattern => $"is a {hint.Value} slice",
        EventModelRole.TriggerKind => $"is triggered by {hint.Value}",
        EventModelRole.TriggerLabel => $"is triggered by \"{hint.Value}\"",
        _ => hint.ToString()
    };

    private static bool startedAnywhere(EventModelDescriptor model, TypeDescriptor aggregate)
        => model.Slices.Any(x => x.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, aggregate));

    private static string kebab(string pascal)
        => string.Concat(pascal.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
