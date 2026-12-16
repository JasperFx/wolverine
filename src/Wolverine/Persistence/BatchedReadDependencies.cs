using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Wolverine.Persistence;

/// <summary>
///     GH-6729. What a declarative read is keyed by, for the batching policies of Marten, Polecat and Fisher to see
///     before the frames are arranged. A frame's <see cref="Frame.Uses" /> are taken as well.
/// </summary>
internal interface IBatchedReadInputs
{
    /// <summary>Values the read is keyed by that are known before the frames are arranged, such as an identity</summary>
    IEnumerable<Variable> KeyedBy { get; }

    /// <summary>Types the read finds by type when the frames are arranged, such as a DCB read's EventTagQuery</summary>
    IEnumerable<Type> FindsByType { get; }
}

/// <summary>
///     GH-6729. Keeps a read out of a batched query when what it is keyed by is built from another read in the same
///     batch: an <c>[Entity]</c> whose id comes from a method that takes a <c>[FirstOrDefault]</c> document, or a DCB
///     boundary whose tag query is built from an <c>[Entity]</c>. Enlisting both would make the batch wait on its own
///     result, so the dependent read stays a standalone query after the batch, as it was before the batch existed.
/// </summary>
internal static class BatchedReadDependencies
{
    public static IReadOnlyList<T> WithoutDependentReads<T>(IGeneratedMethod method, IReadOnlyList<T> candidates)
        where T : class
    {
        if (candidates.Count <= 1) return candidates;

        var frames = candidates.OfType<Frame>().ToArray();

        var kept = new List<T>();
        foreach (var candidate in candidates)
        {
            if (candidate is not Frame frame)
            {
                kept.Add(candidate);
                continue;
            }

            var others = frames.Where(x => !ReferenceEquals(x, frame)).ToArray();
            var otherResults = others.SelectMany(resultTypesOf).ToHashSet();

            if (!dependsOnAnotherRead(method, frame, others, otherResults))
            {
                kept.Add(candidate);
            }
        }

        return kept;
    }

    private static bool dependsOnAnotherRead(IGeneratedMethod method, Frame frame, Frame[] others,
        HashSet<Type> otherResults)
    {
        var visited = new HashSet<Frame> { frame };

        var inputs = frame.Uses.ToList();
        var byType = new List<Type>();
        if (frame is IBatchedReadInputs declared)
        {
            inputs.AddRange(declared.KeyedBy);
            byType.AddRange(declared.FindsByType);
        }

        foreach (var input in inputs)
        {
            if (input.Creator == null) continue;
            if (others.Contains(input.Creator)) return true;
            if (producerDependsOnARead(method, input.Creator, others, otherResults, visited)) return true;
        }

        foreach (var type in byType)
        {
            if (otherResults.Contains(type)) return true;

            var producer = method.Frames.FirstOrDefault(x => !ReferenceEquals(x, frame) && x.Creates.Any(v => v.VariableType == type));
            if (producer == null) continue;
            if (others.Contains(producer)) return true;
            if (producerDependsOnARead(method, producer, others, otherResults, visited)) return true;
        }

        return false;
    }

    // A method (a Load, Before or value method) whose parameters take what another read produces, directly or through
    // another such method
    private static bool producerDependsOnARead(IGeneratedMethod method, Frame producer, Frame[] others,
        HashSet<Type> otherResults, HashSet<Frame> visited)
    {
        if (!visited.Add(producer)) return false;
        if (producer is not MethodCall call) return false;

        foreach (var parameter in call.Method.GetParameters())
        {
            var type = parameter.ParameterType;
            if (otherResults.Contains(type)) return true;

            var upstream = method.Frames.FirstOrDefault(x => !ReferenceEquals(x, producer) && x.Creates.Any(v => v.VariableType == type));
            if (upstream == null) continue;
            if (others.Contains(upstream)) return true;
            if (producerDependsOnARead(method, upstream, others, otherResults, visited)) return true;
        }

        return false;
    }

    private static IEnumerable<Type> resultTypesOf(Frame frame)
    {
        foreach (var variable in frame.Creates)
        {
            var type = variable.VariableType;
            yield return type;

            // The model inside an event stream or a DCB boundary is what a downstream method takes
            if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IEventStream<>) ||
                                       type.GetGenericTypeDefinition() == typeof(IEventBoundary<>)))
            {
                yield return type.GetGenericArguments()[0];
            }
        }
    }
}
