using System.Runtime.CompilerServices;

namespace Wolverine.ErrorHandling;

/// <summary>
///     GH-6899. The exceptions an inline invocation (<c>IMessageBus.InvokeAsync()</c>) threw back to its caller once
///     the message handler's error policies had nothing more to do about them: its retries were used up, or no rule
///     offered one. An HTTP endpoint that relays a request with <c>InvokeAsync()</c> passes over the application-wide
///     rules (<c>opts.Policies.OnException()</c>) for such an exception, which the handler has already applied, so one
///     <c>RetryTimes(2)</c> means three runs of the handler, not nine.
/// </summary>
/// <remarks>
///     Held weakly against the exception object itself, so nothing about the exception changes and nothing is kept
///     alive. An exception the caller wraps in another is a new exception, and is not marked.
/// </remarks>
internal static class InlineFailures
{
    private static readonly ConditionalWeakTable<Exception, object> _exhausted = new();
    private static readonly object _marker = new();

    /// <summary>The message handler's error policies were applied to this exception, and it is going back to the caller</summary>
    public static void MarkPoliciesApplied(Exception exception)
    {
        _exhausted.AddOrUpdate(exception, _marker);
    }

    /// <summary>Did this exception come back from an inline invocation whose error policies were already applied?</summary>
    public static bool PoliciesWereApplied(Exception exception)
    {
        return _exhausted.TryGetValue(exception, out _);
    }
}
