namespace Wolverine.Http;

/// <summary>
///     GH-6273. Turns on HTTP conditional requests (RFC 9110) for an endpoint, or for every endpoint in a class, based on
///     the version of the resource:
///     <list type="bullet">
///         <item>
///             A read (GET or QUERY) writes an <c>ETag</c> header from the version of the resource it returns, and
///             answers a request whose <c>If-None-Match</c> matches it with an empty 304.
///         </item>
///         <item>
///             Any other endpoint compares the <c>If-Match</c> header with the version of the entity or aggregate it
///             loads declaratively (<c>[Entity]</c>, <c>[ReadAggregate]</c>, <c>[WriteAggregate]</c>, <c>[Aggregate]</c>,
///             <c>[Document]</c>, ...) before the endpoint runs, and answers a mismatch with a 412
///             <c>ProblemDetails</c>. Its response gets an <c>ETag</c> too when the resource it returns has a version.
///         </item>
///     </list>
///     The version is the member named by <see cref="VersionMember" />, else a property marked with an attribute named
///     <c>[Version]</c> (Marten's, for example), else a public property named <c>Version</c> or <c>Revision</c>.
///     Works with every store <c>[Entity]</c> works with, because it only reads the loaded value.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class ConditionalRequestAttribute : Attribute
{
    /// <summary>
    ///     The name of the property or field on the resource, entity or aggregate type that holds its version. Null finds
    ///     it by convention.
    /// </summary>
    public string? VersionMember { get; set; }

    /// <summary>
    ///     On an endpoint that is not a read, answer a request without an <c>If-Match</c> header with a 428
    ///     (Precondition Required) <c>ProblemDetails</c>. Off by default, so a client that does not send <c>If-Match</c>
    ///     is not checked at all.
    /// </summary>
    public bool RequireIfMatch { get; set; }
}
