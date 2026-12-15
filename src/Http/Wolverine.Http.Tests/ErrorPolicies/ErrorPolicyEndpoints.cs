using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;

namespace Wolverine.Http.Tests.ErrorPolicies;

// GH-6575. Endpoints for the HTTP error policy tests. Each request carries an id of its own, so the number of times
// it was attempted can be counted, and how many of those attempts fail

public record ErrorPolicyRequest(string Id, int FailTimes);

public class GlobalRetryException : Exception;

public class HttpRetryException : Exception;

public class EndpointRetryException : Exception;

public class PrecedenceException : Exception;

public class HttpLevelException : PrecedenceException;

public class PropagatedException : Exception;

public class CooldownException : Exception;

public class NeverRetriedException : Exception;

public static class Attempts
{
    private static readonly ConcurrentDictionary<string, int> _attempts = new();
    private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _notes = new();

    public static int Next(string id) => _attempts.AddOrUpdate(id, 1, (_, x) => x + 1);

    public static int Count(string id) => _attempts.TryGetValue(id, out var count) ? count : 0;

    public static void Note(string id, string note) => _notes.GetOrAdd(id, _ => new()).Enqueue(note);

    public static string[] Notes(string id) => _notes.TryGetValue(id, out var notes) ? notes.ToArray() : [];

    public static string Fail<T>(ErrorPolicyRequest request) where T : Exception, new()
    {
        var attempt = Next(request.Id);
        if (attempt <= request.FailTimes) throw new T();
        return $"attempt {attempt}";
    }
}

public static class GlobalRetryEndpoint
{
    [WolverinePost("/error-policies/global-retry")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<GlobalRetryException>(request);
}

public static class HttpRetryEndpoint
{
    [WolverinePost("/error-policies/http-retry")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<HttpRetryException>(request);
}

public static class EndpointRetryEndpoint
{
    // Three retries, no cooldowns. MapWolverineEndpoints() and opts.Policies say nothing about this exception
    [RetryNow(typeof(EndpointRetryException), 0, 0, 0)]
    [WolverinePost("/error-policies/endpoint-retry")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<EndpointRetryException>(request);
}

public static class CappedRetryEndpoint
{
    // The global rule retries GlobalRetryException twice, but this endpoint allows two attempts in all
    [MaximumAttempts(2)]
    [WolverinePost("/error-policies/capped")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<GlobalRetryException>(request);
}

public static class EndpointPrecedenceEndpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.OnException<PrecedenceException>().RespondWithProblemDetails(418);
    }

    [WolverinePost("/error-policies/precedence/endpoint")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<HttpLevelException>(request);
}

public static class HttpPrecedenceEndpoint
{
    [WolverinePost("/error-policies/precedence/http")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<HttpLevelException>(request);
}

public static class GlobalPrecedenceEndpoint
{
    [WolverinePost("/error-policies/precedence/global")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<PrecedenceException>(request);
}

public static class PropagatingEndpoint
{
    public static void Configure(HttpChain chain)
    {
        // Discard() on HTTP: let the exception go on up the ASP.NET Core pipeline
        chain.OnException<PropagatedException>().Discard();
    }

    [WolverinePost("/error-policies/propagate")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<PropagatedException>(request);
}

public static class CooldownEndpoint
{
    public static void Configure(HttpChain chain)
    {
        // The second cooldown is past the endpoint's budget, so the retries end and the 503 answers
        chain.RetryBudget = TimeSpan.FromMilliseconds(500);
        chain.OnException<CooldownException>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5))
            .Then.RespondWithProblemDetails(503);
    }

    [WolverinePost("/error-policies/cooldown")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<CooldownException>(request);
}

public static class SlowCooldownEndpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.RetryBudget = TimeSpan.FromSeconds(30);
        chain.OnException<CooldownException>().RetryWithCooldown(TimeSpan.FromSeconds(20));
    }

    [WolverinePost("/error-policies/slow-cooldown")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<CooldownException>(request);
}

public static class OnExceptionFirstEndpoint
{
    // The endpoint's own OnException has the first say, so the global retry never sees this exception
    [WolverinePost("/error-policies/on-exception-first")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<GlobalRetryException>(request);

    public static IResult OnException(GlobalRetryException ex) => Results.StatusCode(299);
}

public static class NeverRetriedEndpoint
{
    // Only the global, message-only rules match: requeue and dead letter have nothing to work on in a request
    [WolverinePost("/error-policies/never-retried")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<NeverRetriedException>(request);
}

public interface IScopedProbe
{
    Guid Id { get; }
}

public class ScopedProbe : IScopedProbe
{
    public Guid Id { get; } = Guid.NewGuid();
}

public static class FreshScopeEndpoint
{
    [WolverinePost("/error-policies/fresh-scope")]
    public static string Post(ErrorPolicyRequest request, IScopedProbe probe, HttpContext context)
    {
        var attempt = Attempts.Next(request.Id);
        Attempts.Note(request.Id, probe.Id.ToString());

        if (attempt <= request.FailTimes)
        {
            // A header the failed attempt set must not survive into the answer
            context.Response.Headers["x-failed-attempt"] = attempt.ToString();
            throw new GlobalRetryException();
        }

        return $"attempt {attempt}";
    }
}
