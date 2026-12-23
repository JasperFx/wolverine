using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Middleware;

/// <summary>
///     GH-6865. A frame that ends the chain early on a value one earlier call returned: a
///     <see cref="HandlerContinuation" />, an <c>IResult</c>, a <c>ProblemDetails</c>, validation messages.
/// </summary>
internal interface IMiddlewareStopFrame
{
    /// <summary>
    ///     The value the stop is decided on. Its creator is the call (usually a middleware method) the stop belongs to
    /// </summary>
    Variable StopVariable { get; }
}

/// <summary>
///     GH-6865. Whatever a call returns alongside a stop value is only good once that stop has been checked: a
///     middleware method that answers 404 returns null for the stream id it would otherwise have resolved. The frames
///     are arranged by what they use, so a frame that takes one of those values, a <c>FromMethod</c> identity
///     resolution or a batched query that loads an aggregate by it, could be arranged ahead of the stop check, run on
///     the stop path's value, and fail before the stop could answer.
/// </summary>
/// <remarks>
///     Each of the call's other results is marked as depending on the stop check, so everything that takes one is
///     arranged after it. A chain whose frames were already in that order is generated exactly as before. What the
///     frames between the call and its stop take, such as cascading messages, stays ahead of the stop as it always
///     was. GH-6870: a <c>Before</c> wrapped in a try/finally is not in the chain's frame list. The dependency hangs
///     on the wrapper, which emits the stop before it continues, and on the shadows the wrapper publishes for the
///     call's other results.
/// </remarks>
internal class MiddlewareStopOrdering : IMethodPreCompilationPolicy
{
    public void Apply(IGeneratedMethod method)
    {
        var frames = method.Frames;
        var sites = stopSites(frames);
        if (sites.Count == 0) return;

        // A stop value is never made to wait for another stop of the same call, or two stops would wait on each other.
        // Variables compare by type and name, so these compare by reference
        var stopVariables = new HashSet<Variable>(sites.Select(x => x.Stop.StopVariable), ReferenceEqualityComparer.Instance);

        for (var index = 0; index < sites.Count; index++)
        {
            var site = sites[index];
            if (site.Stop.StopVariable.Creator is not { } call) continue;

            // GH-6870. A Before with Finally methods is nested in a TryFinallyWrapperFrame, call and stop
            // together, so neither is in the chain's frame list. The wrapper emits the stop before it
            // continues, and the dependency hangs on the wrapper: hanging it on the nested stop would pull
            // that stop out into the method and emit the check twice.
            var anchor = site.Anchor;
            HashSet<Variable>? usedAheadOfTheStop = null;
            if (site.Nested == null)
            {
                var callIndex = frames.IndexOf(call);
                var stopIndex = frames.IndexOf(anchor);
                if (callIndex < 0 || stopIndex < callIndex) continue;

                usedAheadOfTheStop = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
                for (var i = callIndex + 1; i < stopIndex; i++)
                {
                    usedAheadOfTheStop.UnionWith(inputsOf(frames[i]));

                    // GH-6907. The enqueueing of the cascading messages the call returned beside the stop has to run
                    // before the stop. Its place in the frame list is not enough: a frame earlier in the list that
                    // waits for the stop -- a FromMethod reading another of the call's results -- pulls the call and
                    // the stop check up with it, and the messages would be emitted after the stop's return and lost on
                    // the stop path. Only the cascading frames: their one input is known here and never waits for the
                    // stop. Another frame between the two, such as HTTP's [Required] null check, may take a result
                    // that does wait for the stop, and making the stop wait for that frame would be a cycle
                    if (frames[i] is not CaptureCascadingMessages) continue;
                    var ranAhead = ranAheadOfTheStopVariableOf(frames[i], index, i);
                    if (!site.Stop.StopVariable.Dependencies.Any(x => ReferenceEquals(x, ranAhead)))
                    {
                        site.Stop.StopVariable.Dependencies.Add(ranAhead);
                    }
                }
            }

            Variable? stopped = null;
            foreach (var result in resultsBesideTheStop(call, site.Nested, stopVariables, usedAheadOfTheStop))
            {
                stopped ??= stoppedVariableOf(anchor, index);
                if (!result.Dependencies.Any(x => ReferenceEquals(x, stopped)))
                {
                    result.Dependencies.Add(stopped);
                }
            }
        }
    }

    private readonly record struct StopSite(IMiddlewareStopFrame Stop, Frame Anchor, TryFinallyWrapperFrame? Nested);

    // A top-level stop, and a stop nested in a try/finally wrapper. The wrapper is the anchor for the
    // nested one: it is the frame the arranger can see.
    private static List<StopSite> stopSites(IList<Frame> frames)
    {
        var sites = new List<StopSite>();
        foreach (var frame in frames)
        {
            switch (frame)
            {
                case IMiddlewareStopFrame stop:
                    sites.Add(new StopSite(stop, frame, null));
                    break;

                case TryFinallyWrapperFrame wrapper when wrapper.Continuation is IMiddlewareStopFrame stop:
                    sites.Add(new StopSite(stop, wrapper, wrapper));
                    break;
            }
        }

        return sites;
    }

    // The call's other results, plus the same-named shadows a try/finally wrapper publishes for them.
    // Downstream frames bind to whichever of the two the arranger finds first.
    private static IEnumerable<Variable> resultsBesideTheStop(Frame call, TryFinallyWrapperFrame? wrapper,
        HashSet<Variable> stopVariables, HashSet<Variable>? usedAheadOfTheStop)
    {
        foreach (var result in call.Creates)
        {
            if (!ReferenceEquals(result.Creator, call)) continue;
            if (stopVariables.Contains(result)) continue;
            if (usedAheadOfTheStop != null && usedAheadOfTheStop.Contains(result)) continue;

            yield return result;

            if (wrapper == null) continue;

            foreach (var shadow in wrapper.Creates)
            {
                if (ReferenceEquals(shadow, result)) continue;
                if (shadow.VariableType != result.VariableType || shadow.Usage != result.Usage) continue;
                if (stopVariables.Contains(shadow)) continue;

                yield return shadow;
            }
        }
    }

    // What a frame takes, as far as it is known before the frames are arranged
    private static IEnumerable<Variable> inputsOf(Frame frame)
    {
        foreach (var variable in frame.Uses) yield return variable;

        if (frame is MethodCall call)
        {
            foreach (var argument in call.Arguments)
            {
                if (argument != null) yield return argument;
            }
        }
    }

    // A variable the stop frame "creates", only so that a dependency on it is a dependency on the stop. It is never
    // declared or read by any generated code. Named apart from every other, as variables compare by type and name
    private static Variable stoppedVariableOf(Frame frame, int index)
    {
        return frame.Creates.FirstOrDefault(x => x.VariableType == typeof(MiddlewareStopChecked))
               ?? new Variable(typeof(MiddlewareStopChecked), "middlewareStopChecked" + index, frame);
    }

    // GH-6907. A placeholder the frame "creates", only so that the stop value can depend on that frame having run.
    // Never declared or read by any generated code
    private static Variable ranAheadOfTheStopVariableOf(Frame frame, int siteIndex, int frameIndex)
    {
        return frame.Creates.FirstOrDefault(x => x.VariableType == typeof(RanAheadOfMiddlewareStop))
               ?? new Variable(typeof(RanAheadOfMiddlewareStop), $"ranAheadOfMiddlewareStop{siteIndex}_{frameIndex}", frame);
    }
}

/// <summary>
///     GH-6907. The type of the placeholder variable <see cref="MiddlewareStopOrdering" /> uses to keep a frame between a
///     call and its stop ahead of the stop check
/// </summary>
internal sealed class RanAheadOfMiddlewareStop;

/// <summary>
///     GH-6865. The type of the placeholder variable <see cref="MiddlewareStopOrdering" /> hangs a stop check on
/// </summary>
internal sealed class MiddlewareStopChecked;
