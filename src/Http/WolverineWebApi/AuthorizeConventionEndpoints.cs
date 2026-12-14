using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace WolverineWebApi.AuthorizeConvention;

// GH-6582: Before, Validate and Authorize are the same convention under three names. These four endpoints differ only
// in the name of the method that checks the caller, so their behaviour and their OpenAPI description must be identical.

public record ApprovedReport(string Title);

internal static class ReportAccess
{
    public static ProblemDetails Check(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };
}

#region sample_before_method_as_a_check

public static class BeforeCheckedReportEndpoint
{
    public static ProblemDetails Before(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/before")]
    public static ApprovedReport Get() => new("Quarterly");
}

#endregion

#region sample_validate_method_as_a_check

public static class ValidateCheckedReportEndpoint
{
    public static ProblemDetails Validate(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/validate")]
    public static ApprovedReport Get() => new("Quarterly");
}

#endregion

#region sample_authorize_method_as_a_check

public static class AuthorizeCheckedReportEndpoint
{
    // Exactly what Before or Validate would do. A 403 here is this method's choice, not a Wolverine default
    public static ProblemDetails Authorize(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/authorize")]
    public static ApprovedReport Get() => new("Quarterly");
}

#endregion

public static class AuthorizeAsyncCheckedReportEndpoint
{
    public static Task<ProblemDetails> AuthorizeAsync(ClaimsPrincipal user) => Task.FromResult(ReportAccess.Check(user));

    [WolverineGet("/authorize-convention/authorize-async")]
    public static ApprovedReport Get() => new("Quarterly");
}

// The simple validation return value is honoured on Authorize, as it is on Validate
public static class AuthorizeWithMessagesEndpoint
{
    public static IEnumerable<string> Authorize(ClaimsPrincipal user)
    {
        if (!user.IsInRole("auditor")) yield return "Only an auditor may read this report";
    }

    [WolverineGet("/authorize-convention/authorize-messages")]
    public static ApprovedReport Get() => new("Quarterly");
}

public static class ValidateWithMessagesEndpoint
{
    public static IEnumerable<string> Validate(ClaimsPrincipal user)
    {
        if (!user.IsInRole("auditor")) yield return "Only an auditor may read this report";
    }

    [WolverineGet("/authorize-convention/validate-messages")]
    public static ApprovedReport Get() => new("Quarterly");
}
