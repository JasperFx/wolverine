using Microsoft.AspNetCore.Http;

namespace Wolverine.Http;

/// <summary>
///     GH-6283. Reads the <c>validateOnly</c> query flag for the generated code of endpoints that take validate-only
///     requests. Public only so the generated code can call it
/// </summary>
public static class ValidateOnlyRequest
{
    /// <summary>
    ///     The query string flag a caller sets to ask for a validate-only request
    /// </summary>
    public const string QueryParameter = "validateOnly";

    /// <summary>
    ///     True when the request carries <c>validateOnly=true</c>
    /// </summary>
    public static bool IsRequested(HttpContext context)
    {
        return context.Request.Query.TryGetValue(QueryParameter, out var values) &&
               bool.TryParse(values.ToString(), out var flag) && flag;
    }

    /// <summary>
    ///     Writes a 400 and returns false for a <c>validateOnly</c> value that is not a boolean, or for a validate-only
    ///     request to an endpoint that refuses them. The reason an endpoint refuses is in the startup log, not the
    ///     response
    /// </summary>
    public static async Task<bool> CheckAsync(HttpContext context, bool refused)
    {
        if (!context.Request.Query.TryGetValue(QueryParameter, out var values)) return true;

        if (!bool.TryParse(values.ToString(), out var flag))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid validateOnly value",
                detail: $"The '{QueryParameter}' query string value must be true or false.").ExecuteAsync(context);
            return false;
        }

        if (flag && refused)
        {
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Validate-only requests are not supported",
                detail: "This endpoint does not take validate-only requests.").ExecuteAsync(context);
            return false;
        }

        return true;
    }
}
