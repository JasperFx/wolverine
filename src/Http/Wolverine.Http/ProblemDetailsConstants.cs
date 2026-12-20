namespace Wolverine.Http;

/// <summary>
///     GH-6745. The titles, details and extension names of the ProblemDetails Wolverine.Http writes for a request it
///     cannot bind or an <c>Idempotency-Key</c> it refuses
/// </summary>
public static class ProblemDetailsConstants
{
    public const string InvalidJsonFormatTitle = "Invalid JSON format";
    public const string RequestBodyRequiredTitle = "Request body is required";
    public const string RequestBodyNotReadTitle = "Request body could not be read";
    public const string InvalidQueryStringValueTitle = "Invalid query string value";
    public const string InvalidHeaderValueTitle = "Invalid header value";

    /// <summary>
    ///     The 422's detail, formatted with the key's header name
    /// </summary>
    public const string IdempotencyKeyReusedDetail =
        "This '{0}' was already used for a different request; send a new key for a new request";

    /// <summary>
    ///     The 409's detail, formatted with the key's header name
    /// </summary>
    public const string IdempotencyKeyInProgressDetail =
        "A request with this '{0}' is still being processed; retry later";

    public const string PathExtension = "path";
    public const string ValueExtension = "value";
    public const string ParameterExtension = "parameter";
    public const string HeaderExtension = "header";
    public const string LineNumberExtension = "lineNumber";
    public const string BytePositionInLineExtension = "bytePositionInLine";
}
