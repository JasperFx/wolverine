using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Attributes;

namespace Wolverine.Http.Compat.Tests;

// GH-6284: 202 Accepted with a generated status endpoint

#region sample_operation_status_saga
public record StartReport(string ReportId, int Pages);

public record FinishReport(string Id);

public record FailReport(string Id, string Reason);

public record ReportResult(int Pages);

// The saga says how its state maps to the answers of its status endpoint
public class ReportJob : Saga, IOperationStatus<ReportResult>
{
    public string Id { get; set; } = null!;
    public int Pages { get; set; }

    public OperationState Status { get; set; } = OperationState.Running;
    public ReportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(FinishReport _)
    {
        Status = OperationState.Completed;
        Result = new ReportResult(Pages);

        // Not MarkCompleted(): these sagas are kept in memory, which cannot keep a completed saga for its status
        // endpoint. With durable saga storage, call MarkCompleted() and the saga is still kept for a while
    }

    public void Handle(FailReport message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails
        {
            Status = 422,
            Title = "The report could not be built",
            Detail = message.Reason
        };
    }
}
#endregion

#region sample_accepted_operation_endpoint
public static class ReportEndpoints
{
    // 202 Accepted, Location: /reports/{id}/status
    [WolverinePost("/reports")]
    public static (AcceptedOperation<ReportJob>, ReportJob) Post(StartReport command)
    {
        var job = new ReportJob { Id = command.ReportId, Pages = command.Pages };
        return (new AcceptedOperation<ReportJob>(job.Id), job);
    }

    // The status endpoint's route, and the Retry-After while the report runs, chosen by the endpoint
    [WolverinePost("/customers/{customerId}/reports")]
    [OperationStatusEndpoint("/customers/{customerId}/report-status/{id}", RetryAfterSeconds = 30)]
    public static (AcceptedOperation<ReportJob>, ReportJob) PostForCustomer(string customerId, StartReport command)
    {
        var job = new ReportJob { Id = command.ReportId, Pages = command.Pages };
        return (new AcceptedOperation<ReportJob>(job.Id), job);
    }
}
#endregion

public static class SecureReportEndpoints
{
    // The generated status endpoint requires the same authorization
    [WolverinePost("/secure/reports")]
    [Authorize]
    public static (AcceptedOperation<ReportJob>, ReportJob) Post(StartReport command)
    {
        var job = new ReportJob { Id = command.ReportId, Pages = command.Pages };
        return (new AcceptedOperation<ReportJob>(job.Id), job);
    }
}

/// <summary>Authenticates a request that carries an X-User header, and no other</summary>
public class HeaderUserAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "HeaderUser";

    public HeaderUserAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-User", out var user)) return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user.ToString())], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

// Mapped only by the startup refusal tests
public class SagaWithNoStatus : Saga
{
    public string Id { get; set; } = null!;
}

[WolverineIgnore]
public static class SagaWithNoStatusEndpoint
{
    [WolverinePost("/refused/no-status")]
    public static (AcceptedOperation<SagaWithNoStatus>, SagaWithNoStatus) Post(StartReport command) =>
        (new AcceptedOperation<SagaWithNoStatus>(command.ReportId), new SagaWithNoStatus { Id = command.ReportId });
}

[WolverineIgnore]
public static class StatusRouteWithoutIdEndpoint
{
    [WolverinePost("/refused/no-id")]
    [OperationStatusEndpoint("/refused/status")]
    public static (AcceptedOperation<ReportJob>, ReportJob) Post(StartReport command) =>
        (new AcceptedOperation<ReportJob>(command.ReportId), new ReportJob { Id = command.ReportId });
}

[WolverineIgnore]
public static class RouteWithIdAlreadyEndpoint
{
    [WolverinePost("/refused/{id}/reports")]
    public static (AcceptedOperation<ReportJob>, ReportJob) Post(string id) =>
        (new AcceptedOperation<ReportJob>(id), new ReportJob { Id = id });
}
