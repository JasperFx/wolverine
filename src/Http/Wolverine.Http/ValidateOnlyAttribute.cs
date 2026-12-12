namespace Wolverine.Http;

/// <summary>
///     GH-6283. How an endpoint answers a validate-only request, <c>?validateOnly=true</c>
/// </summary>
public enum ValidateOnlyMode
{
    /// <summary>
    ///     The endpoint ignores the <c>validateOnly</c> flag and handles every request for real
    /// </summary>
    Off,

    /// <summary>
    ///     A validate-only request runs authorization, the validation middleware, tenant detection and the endpoint's
    ///     <c>Load</c> and <c>Validate</c> methods, then stops before the endpoint method with an empty 204. An endpoint
    ///     with a <c>Before</c> method refuses validate-only requests in this mode
    /// </summary>
    On,

    /// <summary>
    ///     Like <see cref="On" />, but the <c>Before</c> methods run too. Use it only when every <c>Before</c> method on
    ///     the endpoint and its middleware changes nothing, because Wolverine can't tell
    /// </summary>
    IncludingBeforeMethods
}

/// <summary>
///     GH-6283. Lets callers send <c>?validateOnly=true</c> to this endpoint, or to every endpoint in a class, to check
///     a request without doing it. Wolverine runs authorization, the validation middleware, tenant detection and the
///     endpoint's <c>Load</c> and <c>Validate</c> methods, then stops before the endpoint method: success is an empty
///     204, and a failure is the same <c>ProblemDetails</c> and status the real request would get. Nothing is committed
///     and no messages are sent. <see cref="WolverineHttpOptions.ValidateOnlyRequests" /> turns it on for every endpoint.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class ValidateOnlyAttribute : Attribute
{
    /// <summary>
    ///     Run the <c>Before</c> methods in a validate-only request too. Without it, an endpoint with a <c>Before</c>
    ///     method, its own or a middleware type's, refuses validate-only requests, because a <c>Before</c> method may
    ///     change something. Set it only when every one of them is safe to run on its own
    /// </summary>
    public bool IncludeBeforeMethods { get; set; }

    /// <summary>
    ///     Turn validate-only requests off for this endpoint or class, when
    ///     <see cref="WolverineHttpOptions.ValidateOnlyRequests" /> turns them on everywhere else
    /// </summary>
    public bool Disabled { get; set; }

    internal ValidateOnlyMode Mode => Disabled ? ValidateOnlyMode.Off :
        IncludeBeforeMethods ? ValidateOnlyMode.IncludingBeforeMethods : ValidateOnlyMode.On;
}
