namespace Wolverine.Runtime;

/// <summary>
/// GH-6759. Lets a caller that hands one request to <c>IMessageBus.InvokeAsync&lt;T&gt;()</c> learn, when the answer is
/// null, whether a <c>[Deduplicated]</c> handler discarded that request as a repeat. The gRPC adapter needs to tell
/// that apart from a handler that gave no response, and <c>InvokeAsync&lt;T&gt;()</c> itself documents a null for
/// both, so its signature and result stay as they are.
///
/// <para>
/// The caller calls <see cref="Observe" /> in its own async method before it invokes, so the value is restored when
/// that method returns and never leaks to its caller. Only the request object itself is marked: a cascaded or nested
/// message that is discarded as a duplicate in the same async flow is a different object and is ignored.
/// </para>
/// </summary>
internal sealed class InlineInvocationObservation
{
    private static readonly AsyncLocal<InlineInvocationObservation?> _current = new();

    private InlineInvocationObservation(object request)
    {
        Request = request;
    }

    internal object Request { get; }

    /// <summary>A <c>[Deduplicated]</c> handler discarded <see cref="Request" /> as a duplicate</summary>
    internal bool DiscardedAsDuplicate { get; private set; }

    internal static InlineInvocationObservation Observe(object request)
    {
        var observation = new InlineInvocationObservation(request);
        _current.Value = observation;
        return observation;
    }

    internal static void MarkDiscardedAsDuplicate(object? message)
    {
        if (message != null && _current.Value is { } observation && ReferenceEquals(observation.Request, message))
        {
            observation.DiscardedAsDuplicate = true;
        }
    }
}
