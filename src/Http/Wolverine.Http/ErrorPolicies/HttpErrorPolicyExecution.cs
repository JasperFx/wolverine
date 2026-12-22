using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Wolverine.Http;

/// <summary>
///     GH-6575. One request to an endpoint with error policies, across its attempts. The generated code's own exception
///     handling (the 409 conflict mapping, <c>OnCommitFailed</c>) asks it, from a <c>when</c> filter, whether the error
///     policies have something to do about an exception first.
/// </summary>
internal sealed class HttpAttempt
{
    private readonly HttpErrorPolicies _policies;
    private readonly HttpContext _context;
    private readonly long _started;

    private Exception? _decidedFor;
    private HttpFailureDecision _decision;

    public HttpAttempt(HttpErrorPolicies policies, HttpContext context)
    {
        _policies = policies;
        _context = context;
        _started = Stopwatch.GetTimestamp();
    }

    /// <summary>1 for the request's first attempt</summary>
    public int Number { get; set; } = 1;

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

    /// <summary>
    ///     The decision for this exception on this attempt, made once: a filter in the generated code may ask before the
    ///     exception reaches the retry loop
    /// </summary>
    public HttpFailureDecision DecisionFor(Exception exception)
    {
        if (ReferenceEquals(exception, _decidedFor)) return _decision;

        _decision = _policies.Decide(exception, Number, Elapsed, _context.RequestAborted.IsCancellationRequested,
            _context.Response.HasStarted);
        _decidedFor = exception;
        return _decision;
    }

    public void NextAttempt()
    {
        Number++;
        _decidedFor = null;
    }
}

/// <summary>
///     GH-6575. Runs an HTTP endpoint under its error policies: retries the whole request on a fresh unit of work,
///     answers with an HTTP continuation such as deferring the request to a message, or lets the exception propagate.
///     Only exceptions that escape the endpoint's generated code reach it.
/// </summary>
public static class HttpErrorPolicyExecution
{
    private static readonly AsyncLocal<HttpAttempt?> _current = new();

    internal static HttpAttempt? Current => _current.Value;

    /// <summary>
    ///     Used in a <c>when</c> filter of the generated code's own exception handling, such as the 409 conflict mapping
    ///     and <c>OnCommitFailed</c>: true when the endpoint should handle the exception itself, false when the error
    ///     policies have something to do about it -- a retry, a continuation, or letting it propagate -- so it has to
    ///     escape the endpoint. Always true outside an endpoint with error policies. Public only for generated code.
    /// </summary>
    public static bool ShouldHandleInEndpoint(Exception exception)
    {
        return _current.Value is not { } attempt || attempt.DecisionFor(exception).Kind == HttpFailureActionKind.Stop;
    }

    /// <param name="inner">The endpoint's request delegate</param>
    /// <param name="chain">The endpoint</param>
    /// <param name="ensureHandlerBuilt">
    ///     GH-6873. Builds the endpoint's generated handler if it is not built yet. Run before the retry budget starts
    ///     counting: with dynamic code generation, the first request to an endpoint builds its code, and that time is
    ///     not time spent on the request's attempts
    /// </param>
    internal static RequestDelegate Wrap(RequestDelegate inner, HttpChain chain, Action? ensureHandlerBuilt = null) =>
        async context =>
    {
        var policies = chain.ErrorPolicies;
        if (policies == null)
        {
            await inner(context).ConfigureAwait(false);
            return;
        }

        if (policies.ReadsRequestBodyAgain)
        {
            // Every attempt reads the same request body, as does a deferral to a message
            context.Request.EnableBuffering();
        }

        // GH-6873. On a cold endpoint, building its code (about a second locally, several on a busy CI runner) used
        // to count against the 2 second retry budget, so a race lost on the first request was answered 409 with no
        // retry at all
        ensureHandlerBuilt?.Invoke();

        var attempt = new HttpAttempt(policies, context);
        var originalServices = context.RequestServices;
        var originalStatusCode = context.Response.StatusCode;
        var originalHeaders = snapshot(context.Response.Headers);
        AsyncServiceScope? scope = null;

        try
        {
            while (true)
            {
                _current.Value = attempt;

                try
                {
                    await inner(context).ConfigureAwait(false);
                    return;
                }
                catch (Exception e)
                {
                    var decision = attempt.DecisionFor(e);
                    _current.Value = null;

                    switch (decision.Kind)
                    {
                        case HttpFailureActionKind.Retry:
                            logger(context).LogInformation(e,
                                "Retrying {Method} {Route} (attempt {Attempt} failed with {Exception}) after {Delay}",
                                context.Request.Method, chain.RoutePattern?.RawText, attempt.Number, e.GetType().Name,
                                decision.Delay);

                            HttpHandler.RequestActivity(context)?.AddEvent(new ActivityEvent(RetryEventName,
                                tags: new ActivityTagsCollection
                                {
                                    { "wolverine.http.attempt", attempt.Number },
                                    { "exception.type", e.GetType().FullName }
                                }));

                            if (decision.Delay > TimeSpan.Zero)
                            {
                                try
                                {
                                    await Task.Delay(decision.Delay, context.RequestAborted).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                                {
                                    // The client is gone. Nothing will read a response, so there is nothing to retry for
                                    if (!context.Response.HasStarted)
                                    {
                                        context.Response.StatusCode = HttpHandler.ClientClosedRequest;
                                    }

                                    return;
                                }
                            }

                            // A fresh unit of work: a new container scope, so anything scoped to the request (a
                            // DbContext, a session) starts over, and the request as the endpoint first saw it
                            if (scope.HasValue) await scope.Value.DisposeAsync().ConfigureAwait(false);
                            scope = originalServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                            context.RequestServices = scope.Value.ServiceProvider;

                            resetForNextAttempt(context, originalStatusCode, originalHeaders);
                            attempt.NextAttempt();
                            continue;

                        case HttpFailureActionKind.Respond:
                            resetForNextAttempt(context, originalStatusCode, originalHeaders);

                            logger(context).LogInformation(e,
                                "{Method} {Route} failed with {Exception} on attempt {Attempt}; answering with '{Action}'",
                                context.Request.Method, chain.RoutePattern?.RawText, e.GetType().Name, attempt.Number,
                                decision.Source!.Description);

                            var result = decision.Source!.BuildResponse(new HttpFailure(context, e, chain, attempt.Number));
                            await result.ExecuteAsync(context).ConfigureAwait(false);
                            return;

                        default:
                            // Stop: nothing in the endpoint handled it, and the policies have nothing to add.
                            // Propagate: Discard(), so the exception goes on up the ASP.NET Core pipeline
                            throw;
                    }
                }
            }
        }
        finally
        {
            _current.Value = null;

            if (scope.HasValue)
            {
                context.RequestServices = originalServices;
                await scope.Value.DisposeAsync().ConfigureAwait(false);
            }
        }
    };

    /// <summary>The name of the span event recorded for each retry of a request</summary>
    public const string RetryEventName = "wolverine.http.retry";

    private static ILogger logger(HttpContext context)
    {
        return context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Wolverine.Http.ErrorPolicies") ??
               Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    private static KeyValuePair<string, StringValues>[] snapshot(IHeaderDictionary headers)
    {
        return headers.ToArray();
    }

    private static void resetForNextAttempt(HttpContext context, int statusCode,
        KeyValuePair<string, StringValues>[] headers)
    {
        // Whatever the failed attempt set on the response goes, and whatever was there before it comes back
        context.Response.Headers.Clear();
        foreach (var (key, value) in headers) context.Response.Headers[key] = value;
        context.Response.StatusCode = statusCode;

        if (context.Request.Body.CanSeek)
        {
            context.Request.Body.Position = 0;
        }
    }
}
