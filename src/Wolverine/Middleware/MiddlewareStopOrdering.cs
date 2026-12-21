using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;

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
///     was.
/// </remarks>
internal class MiddlewareStopOrdering : IMethodPreCompilationPolicy
{
    public void Apply(IGeneratedMethod method)
    {
        var frames = method.Frames;

        var stops = frames.OfType<IMiddlewareStopFrame>().ToArray();
        if (stops.Length == 0) return;

        // A stop value is never made to wait for another stop of the same call, or two stops would wait on each other.
        // Variables compare by type and name, so these compare by reference
        var stopVariables = new HashSet<Variable>(stops.Select(x => x.StopVariable), ReferenceEqualityComparer.Instance);

        for (var index = 0; index < stops.Length; index++)
        {
            var stop = stops[index];
            var frame = (Frame)stop;
            if (stop.StopVariable.Creator is not { } call) continue;

            var callIndex = frames.IndexOf(call);
            var stopIndex = frames.IndexOf(frame);
            if (callIndex < 0 || stopIndex < callIndex) continue;

            var usedAheadOfTheStop = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
            for (var i = callIndex + 1; i < stopIndex; i++)
            {
                usedAheadOfTheStop.UnionWith(inputsOf(frames[i]));
            }

            Variable? stopped = null;
            foreach (var result in call.Creates.ToArray())
            {
                if (!ReferenceEquals(result.Creator, call)) continue;
                if (stopVariables.Contains(result)) continue;
                if (usedAheadOfTheStop.Contains(result)) continue;

                stopped ??= stoppedVariableOf(frame, index);
                if (!result.Dependencies.Any(x => ReferenceEquals(x, stopped)))
                {
                    result.Dependencies.Add(stopped);
                }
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
}

/// <summary>
///     GH-6865. The type of the placeholder variable <see cref="MiddlewareStopOrdering" /> hangs a stop check on
/// </summary>
internal sealed class MiddlewareStopChecked;
