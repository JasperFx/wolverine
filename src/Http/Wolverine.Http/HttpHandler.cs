using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Headers;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Wolverine.Http.Runtime;
using Wolverine.Http.Runtime.MultiTenancy;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Wolverine.Http;

public abstract partial class HttpHandler
{
    private readonly WolverineHttpOptions _options;
    private JsonSerializerOptions _jsonOptions;

    /// <summary>
    /// GH-4528. The non-standard but widely-understood "client closed request" status (nginx), used only for
    /// logging and metrics when the client aborts mid-request -- nothing is actually written to a socket that
    /// is already gone. <see cref="StatusCodes"/> has no constant for it because it is not an IANA code.
    /// </summary>
    public const int ClientClosedRequest = 499;

    // ReSharper disable once PublicConstructorInAbstractClass
    public HttpHandler(WolverineHttpOptions wolverineHttpOptions)
    {
        _options = wolverineHttpOptions;
        _jsonOptions = wolverineHttpOptions.JsonSerializerOptions.Value;
    }

    /// <summary>
    ///     GH-5042. The System.Text.Json options this endpoint reads request bodies and writes responses with.
    ///     Defaults to <see cref="WolverineHttpOptions" />' options, which are ASP.NET Core's <c>JsonOptions</c>.
    ///     A library that maps its own pre-generated handlers into another application can set this so its
    ///     wire format does not depend on the host's JSON configuration. See also
    ///     <see cref="HttpChain.JsonSerializerOptions" />
    /// </summary>
    public JsonSerializerOptions JsonSerializerOptions
    {
        get => _jsonOptions;
        set => _jsonOptions = value ?? throw new ArgumentNullException(nameof(value));
    }

    public ResponseCacheAttribute? Caching { get; set; }
    
    public void WriteCacheControls(HttpContext context, int maxAgeInSeconds, bool noStore)
    {
        context.Response.GetTypedHeaders().CacheControl = new()
        {
            MaxAge = maxAgeInSeconds.Seconds(), NoStore = noStore, 
        };
    }

    /// <summary>
    /// GH-5310. The span the generated endpoint code tags with the handler type, saga id, stream id and audited
    /// members: ASP.NET Core's activity for the request, otherwise <see cref="Activity.Current"/>. Reading
    /// <see cref="Activity.Current"/> alone is not enough, because a persistence integration can make its own
    /// activity current part way through an endpoint (Marten's <c>marten.connection</c> with
    /// <c>TrackConnections</c> on). Public only because generated code calls it.
    /// </summary>
    public static Activity? RequestActivity(HttpContext httpContext)
    {
        return httpContext.Features.Get<IHttpActivityFeature>()?.Activity ?? Activity.Current;
    }

    public async ValueTask<string?> TryDetectTenantId(HttpContext httpContext)
    {
        var tenantId = await _options.TryDetectTenantId(httpContext);
        if (tenantId != null)
        {
            Activity.Current?.SetTag(MetricsConstants.TenantIdKey, tenantId);
        }

        return tenantId;
    }

    public Task WriteProblems(int statusCode, string message, HttpContext context, object? identity)
    {
        if (identity != null)
        {
            message = message.Replace("{Id}", identity.ToString());
        }
        
        var problems = new ProblemDetails
        {
            Status = statusCode,
            Detail = message
        };

        return Results.Problem(problems).ExecuteAsync(context);
    }

    /// <summary>
    ///     GH-6275. Write a missing resource as a <see cref="ProblemDetails" /> with <paramref name="statusCode" />,
    ///     shaped by <see cref="WolverineHttpOptions.CustomizeMissingResourceProblem" /> when the application set it.
    ///     <c>{Id}</c> in <paramref name="message" /> is replaced by the identity. Public only because generated code
    ///     calls it.
    /// </summary>
    public Task WriteMissingResourceProblem(HttpContext context, int statusCode, string message, object? identity,
        Type resourceType)
    {
        if (identity != null)
        {
            message = message.Replace("{Id}", identity.ToString());
        }

        var problems = new ProblemDetails
        {
            Status = statusCode,
            Detail = message
        };

        _options.MissingResourceProblemCustomization?.Invoke(new MissingResource(context, resourceType, identity, problems));

        return Results.Problem(problems).ExecuteAsync(context);
    }

    /// <summary>
    ///     GH-6275. As <see cref="WriteJsonAsync{T}" />, but a null body is a 404 with a <see cref="ProblemDetails" />
    ///     body. Public only because generated code calls it.
    /// </summary>
    public Task WriteJsonOrMissingProblemAsync<T>(HttpContext context, T? body, string missingMessage)
    {
        if (body == null)
        {
            return WriteMissingResourceProblem(context, 404, missingMessage, null, typeof(T));
        }

        return context.Response.WriteAsJsonAsync(body, _jsonOptions, context.RequestAborted);
    }

    /// <summary>
    ///     GH-6275. As <see cref="WriteString" />, but a null string is a 404 with a <see cref="ProblemDetails" />
    ///     body. Public only because generated code calls it.
    /// </summary>
    public Task WriteStringOrMissingProblem(HttpContext context, string? text, string missingMessage)
    {
        return text == null
            ? WriteMissingResourceProblem(context, 404, missingMessage, null, typeof(string))
            : WriteString(context, text);
    }

    public Task WriteTenantIdNotFound(HttpContext context)
    {
        return Results.Problem(new ProblemDetails
        {
            Status = 400,
            Detail = TenantIdDetection.NoMandatoryTenantIdCouldBeDetectedForThisHttpRequest
        }).ExecuteAsync(context);
    }

    public abstract Task Handle(HttpContext httpContext);

    /// <summary>
    ///     Used by generated code to bind a single-value wrapper type like <c>record struct OrderId(Guid Value)</c>
    ///     that has no TryParse of its own: parses the inner value, then wraps it
    /// </summary>
    public static bool TryParseSingleValue<TWrapper, TInner>(string? rawValue, Func<TInner, TWrapper> wrap,
        out TWrapper value) where TInner : IParsable<TInner>
    {
        if (rawValue != null && TInner.TryParse(rawValue, System.Globalization.CultureInfo.InvariantCulture, out var inner))
        {
            value = wrap(inner);
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    ///     GH-6861. Used by generated code, when <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly" /> is on, to
    ///     bind a single-value wrapper around a <see cref="DateOnly" />, like <c>record struct BookingDay(DateOnly Value)</c>:
    ///     the inner value is read as <c>yyyy-MM-dd</c> with the invariant culture and nothing else
    /// </summary>
    public static bool TryParseIsoDateOnlySingleValue<TWrapper>(string? rawValue, Func<DateOnly, TWrapper> wrap,
        out TWrapper value)
    {
        if (DateOnly.TryParseExact(rawValue, CodeGen.ParsingCode.IsoDateOnlyFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var inner))
        {
            value = wrap(inner);
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    ///     Used by generated code to bind a single-value wrapper type around a string, like
    ///     <c>record struct CustomerCode(string Value)</c>
    /// </summary>
    public static bool TryParseSingleValue<TWrapper>(string? rawValue, Func<string, TWrapper> wrap, out TWrapper value)
    {
        if (rawValue != null)
        {
            value = wrap(rawValue);
            return true;
        }

        value = default!;
        return false;
    }

    public static string? ReadSingleHeaderValue(HttpContext context, string headerKey)
    {
        // A header sent more than once binds as its comma-joined values, as in ASP.NET Core, instead of throwing
        return (string?)context.Request.Headers[headerKey];
    }

    public static string[] ReadManyHeaderValues(HttpContext context, string headerKey)
    {
        return context.Request.Headers[headerKey].ToArray()!;
    }

    /// <summary>
    ///     GH-6276. Every value of a header, whether it was sent more than once, as a comma separated list, or both.
    ///     Values are trimmed and empty ones dropped. Public only because generated code calls it.
    /// </summary>
    public static List<string> ReadHeaderValues(HttpContext context, string headerKey)
    {
        var values = new List<string>();
        foreach (var raw in context.Request.Headers[headerKey])
        {
            if (raw == null) continue;

            foreach (var value in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                values.Add(value);
            }
        }

        return values;
    }

    /// <summary>
    ///     GH-6276. The <see cref="System.Reflection.ParameterInfo" /> of an endpoint method's parameter, for a
    ///     <c>BindAsync(HttpContext, ParameterInfo)</c> binder. Kept for code generated by Wolverine 7.1 and earlier;
    ///     generated code calls <see cref="HttpEndpointParameters.Find" /> now.
    /// </summary>
    /// <remarks>
    ///     GH-6567. No <c>[DynamicallyAccessedMembers]</c> on <paramref name="handlerType" /> any more: a static method
    ///     of this class with one is inherited by every generated endpoint class, and the
    ///     <c>[DynamicDependency(All)]</c> the generated <c>HttpAotRoots</c> puts on each of those reached it, so every
    ///     Native AOT publish of a Wolverine.Http application reported IL2111 once per endpoint.
    /// </remarks>
    [Obsolete("Generated code calls HttpEndpointParameters.Find() since Wolverine 7.2. Regenerate the code with `codegen write`.")]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "GH-6567. Called only from code generated by Wolverine 7.1 and earlier, always with typeof() of the endpoint class, and the generated HttpAotRoots roots every endpoint class with DynamicallyAccessedMemberTypes.All, which keeps its methods.")]
    public static System.Reflection.ParameterInfo EndpointParameter(Type handlerType, string methodName, int position)
    {
        return HttpEndpointParameters.Find(handlerType, methodName, position);
    }

    /// <summary>
    ///     GH-6276. A 400 <c>ProblemDetails</c> for a claim, cookie or <c>BindAsync</c> value that is present but
    ///     cannot be bound. Public only because generated code calls it.
    /// </summary>
    public static Task WriteBindingValueParsingProblem(HttpContext context, string source, string name,
        string? rawValue, string expectedType)
    {
        var details = new ProblemDetails
        {
            Status = 400,
            Title = $"Invalid {source} value",
            Detail = rawValue == null
                ? $"The {source} '{name}' could not be bound to the expected type {expectedType}"
                : $"The {source} '{name}' has the value '{rawValue}' which cannot be parsed to the expected type {expectedType}"
        };

        details.Extensions[source] = name;

        return Results.Problem(details).ExecuteAsync(context);
    }

    public static IFormFile? ReadSingleFormFileValue(HttpContext context)
    {
        return context.Request.Form.Files.SingleOrDefault();
    }

    public static IFormFile? ReadFormFileByName(HttpContext context, string name)
    {
        return context.Request.Form.Files.GetFile(name);
    }

    public static IFormFileCollection? ReadManyFormFileValues(HttpContext context)
    {
        return context.Request.Form.Files;
    }

    /// <summary>
    ///     Opens a <see cref="MultipartReader" /> over the unbuffered request body, with the same limits
    ///     <c>Request.Form</c> would apply: <see cref="FormOptions" />, overridden by the endpoint's
    ///     <see cref="IFormOptionsMetadata" /> (<c>[RequestFormLimits]</c>).
    /// </summary>
    public static async ValueTask<(MultipartReader?, HandlerContinuation)> ReadMultipartAsync(HttpContext context)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType) ||
            !mediaType.MediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return (null, HandlerContinuation.Stop);
        }

        var options = context.RequestServices.GetService<IOptions<FormOptions>>()?.Value ?? new FormOptions();
        var limits = context.GetEndpoint()?.Metadata.GetMetadata<IFormOptionsMetadata>();
        var boundaryLengthLimit = limits?.MultipartBoundaryLengthLimit ?? options.MultipartBoundaryLengthLimit;

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > boundaryLengthLimit)
        {
            await Results.Problem(new()
            {
                Type = "https://httpstatuses.com/400",
                Title = "Invalid multipart boundary",
                Status = StatusCodes.Status400BadRequest,
                Detail = string.IsNullOrWhiteSpace(boundary)
                    ? "The multipart Content-Type header has no boundary."
                    : $"The multipart boundary is longer than the limit of {boundaryLengthLimit} characters.",
                Instance = context.Request.Path
            }).ExecuteAsync(context);

            return (null, HandlerContinuation.Stop);
        }

        var reader = new MultipartReader(boundary, context.Request.Body)
        {
            HeadersCountLimit = limits?.MultipartHeadersCountLimit ?? options.MultipartHeadersCountLimit,
            HeadersLengthLimit = limits?.MultipartHeadersLengthLimit ?? options.MultipartHeadersLengthLimit,
            BodyLengthLimit = limits?.MultipartBodyLengthLimit ?? options.MultipartBodyLengthLimit
        };

        return (reader, HandlerContinuation.Continue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Task WriteString(HttpContext context, string? text, int missingStatusCode = 404)
    {
        // A null string resource used to dereference straight into a NullReferenceException below, so a
        // string returning endpoint answered 500 where every other resource type answered 404.
        if (text == null)
        {
            context.Response.StatusCode = missingStatusCode;
            return Task.CompletedTask;
        }

        context.Response.ContentType = "text/plain";

        // WriteAsync encodes as UTF-8, so the header is the encoded byte count. text.Length counts chars, which
        // undercounts any non-ASCII text and makes Kestrel abort the response with a Content-Length mismatch
        context.Response.ContentLength = Encoding.UTF8.GetByteCount(text);
        return context.Response.WriteAsync(text, context.RequestAborted);
    }

    /// <summary>
    /// GH-4547. Arrange for a logical deduplication claim to be released <b>before</b> a failure response
    /// reaches the caller.
    ///
    /// <para>
    /// GH-4501 gave the HTTP chain a compensating release in a <c>finally</c>, keyed on the response
    /// status. That is correct but not atomic with the response: <c>WriteProblems</c> flushes the 404 and
    /// only then does the finally run the DELETE, so a client that retries promptly under the same
    /// <c>Idempotency-Key</c> can beat the release and be told "already handled" for work that never
    /// happened -- the exact failure GH-4501 set out to remove. The window is one database round trip,
    /// which is comfortably inside an automatic retry policy.
    /// </para>
    ///
    /// <para>
    /// <see cref="HttpResponse.OnStarting(Func{Task})" /> callbacks are awaited before the response
    /// headers are flushed, so releasing there closes the window. The generated <c>finally</c> is kept as
    /// well, for the paths where no response ever starts (a throw), and a double release is harmless --
    /// <c>IDeduplicationStore.ReleaseAsync</c> is a DELETE and is documented as idempotent.
    /// </para>
    /// </summary>
    public static void ReleaseDeduplicationClaimBeforeFailureResponse(HttpContext context,
        IMessageDeduplicator deduplicator, string? deduplicationId, Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return;

        context.Response.OnStarting(async () =>
        {
            // 400 and up, not "not 2xx" -- a 3xx is an answer, and a POST that redirects to the resource
            // it just created has succeeded exactly once and must keep its claim. Same rule the finally
            // uses, deliberately.
            if (context.Response.StatusCode >= 400)
            {
                await deduplicator
                    .ReleaseAsync(deduplicationId, ancillaryStoreMarker, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        });
    }

    private static readonly object _deduplicatedEndpointRan = new();

    /// <summary>Records that a <c>[Deduplicated]</c> endpoint ran, so its claim is not released as unused.</summary>
    public static void MarkDeduplicatedEndpointRan(HttpContext context)
        => context.Items[_deduplicatedEndpointRan] = true;

    /// <summary>Did the <c>[Deduplicated]</c> endpoint run, rather than middleware ending the request first?</summary>
    public static bool DeduplicatedEndpointRan(HttpContext context)
        => context.Items.ContainsKey(_deduplicatedEndpointRan);

    public void ApplyHttpAware(object target, HttpContext context)
    {
        if (target is IHttpAware a) a.Apply(context);
    }

    /// <summary>
    ///     GH-7035. A <see cref="CreationResponse" /> or <see cref="AcceptResponse" /> set the status and the
    ///     <c>Location</c> before the commit, and the commit failed: nothing was created or accepted, so whatever answers
    ///     for the failed commit does so without that <c>Location</c>. Public only for generated code.
    /// </summary>
    public static void ResetHttpAwareAfterFailedCommit(object target, HttpContext context)
    {
        var response = context.Response;
        if (response.HasStarted) return;

        var (url, status) = target switch
        {
            CreationResponse created => (created.Url, StatusCodes.Status201Created),
            AcceptResponse accepted => (accepted.Url, StatusCodes.Status202Accepted),
            _ => (null, 0)
        };

        if (url == null) return;

        if (response.Headers.Location == url) response.Headers.Remove(HeaderNames.Location);
        if (response.StatusCode == status) response.StatusCode = StatusCodes.Status200OK;
    }
    
    private const int FingerprintBufferSize = 16 * 1024;

    // MultipartReader's own default
    private const int MultipartReaderBufferSize = 4 * 1024;

    private static readonly byte[] _fingerprintSeparator = [0];

    // What follows the query string when the body is hashed as something other than the bytes sent. UTF-8 never
    // encodes 0xFF, so neither the endpoint nor the query string can contain it, and a body hashed as its bytes
    // (which follows the 0 separator) can never produce the same input as one hashed as its parts or its form.
    private static readonly byte[] _multipartFingerprintMarker = [0xFF, (byte)'M'];
    private static readonly byte[] _formFingerprintMarker = [0xFF, (byte)'F'];

    // Set once the endpoint's work is done: from then on its [DeduplicatedWithResponse] claim is kept.
    private static readonly object _deduplicatedWorkDone = new();

    // Set once a claim written inside the endpoint's transaction has committed: a later failure is not a lost race.
    private static readonly object _deduplicatedResponseCommitted = new();

    // GH-5165. Set once the database commit of a claim-and-release endpoint succeeded, ahead of anything that can still
    // throw inside the commit call.
    private static readonly object _deduplicatedDatabaseCommitted = new();

    // Set once a claim-and-release endpoint holds the claim on its key: its claim is kept as soon as its work is done.
    // A claim written inside the transaction is not kept until its commit, so the work being done is not enough there.
    private static readonly object _deduplicatedClaimHeld = new();

    /// <summary>
    /// GH-4742. Folds the <see cref="DeduplicationScope" /> parts into a <c>[DeduplicatedWithResponse]</c> key.
    /// Each part is length-prefixed so none can shift another; a missing key passes through so it is still
    /// refused as missing.
    /// </summary>
    public static string? ScopeDeduplicationId(HttpContext context, string? key, DeduplicationScope scope,
        string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(key)) return key;

        var tenant = scope.HasFlag(DeduplicationScope.Tenant) ? tenantId ?? string.Empty : string.Empty;
        var user = scope.HasFlag(DeduplicationScope.User) ? userOf(context) : string.Empty;
        var endpoint = scope.HasFlag(DeduplicationScope.Endpoint) ? endpointOf(context.Request) : string.Empty;

        return $"{tenant.Length}:{tenant}|{user.Length}:{user}|{endpoint.Length}:{endpoint}|{key}";
    }

    // The first non-blank of the name, the name identifier and "sub": JWT bearer often maps no name. Anonymous
    // callers share "".
    private static string userOf(HttpContext context)
    {
        var principal = context.User;
        if (principal?.Identity is not { IsAuthenticated: true } identity) return string.Empty;

        return new[]
               {
                   identity.Name,
                   principal.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                   principal.FindFirst("sub")?.Value
               }.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
               ?? throw new InvalidOperationException(
                   $"[DeduplicatedWithResponse] scopes {context.Request.Method} {context.Request.Path} by user, but the authenticated caller has no name, name identifier or 'sub' claim to scope by, so every such caller would share one scope. See GH-4742");
    }

    /// <summary>
    /// GH-4742. SHA-256 of the method and path, the query string and the body bytes: what was sent, not the
    /// bound object. The endpoint is always included, so a key reused on another endpoint is a different request
    /// even when the scope leaves the endpoint out. Requires a buffered body; null when there is no key.
    /// <para>
    /// A multipart body is hashed as its parts, each part's headers and content, so the boundary is left out: a
    /// client picks a new one whenever it builds the request again.
    /// </para>
    /// <para>
    /// A form-encoded body is hashed as its fields, by name. A form that middleware read before the body was
    /// buffered, as antiforgery validation does for a token sent as a form field, leaves no body to hash, so that form
    /// is hashed the same way, with its files in the order sent. The antiforgery token field is always left out.
    /// </para>
    /// </summary>
    public static async Task<string?> ComputeDeduplicationFingerprintAsync(HttpContext context,
        string? deduplicationId)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return null;

        var request = context.Request;
        if (!request.Body.CanSeek)
        {
            throw new InvalidOperationException(
                $"The request body for {request.Method} {request.Path} cannot be rewound, so its deduplication fingerprint cannot be computed. Something replaced HttpRequest.Body with a forward-only stream. See GH-4742");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(endpointOf(request)));
        hash.AppendData(_fingerprintSeparator);
        hash.AppendData(Encoding.UTF8.GetBytes(request.QueryString.Value ?? string.Empty));

        var buffer = ArrayPool<byte>.Shared.Rent(FingerprintBufferSize);
        try
        {
            if (await hashMultipartSectionsAsync(context, buffer).ConfigureAwait(false) is { } sections)
            {
                hash.AppendData(_multipartFingerprintMarker);
                hash.AppendData(sections);
            }
            else if (await readUrlEncodedFormAsync(context).ConfigureAwait(false) is { Count: > 0 } fields)
            {
                hash.AppendData(_formFingerprintMarker);
                hash.AppendData(await hashFormAsync(context, fields, null, buffer).ConfigureAwait(false));
            }
            else
            {
                request.Body.Position = 0;
                var read = await request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false);

                if (read == 0 && formReadAhead(context) is { } form)
                {
                    // Hashed as a body read here would be, so a host that leaves the body readable after the form
                    // read and one that does not give the same fingerprint for a form-encoded body
                    hash.AppendData(_formFingerprintMarker);
                    hash.AppendData(await hashFormAsync(context, form, form.Files, buffer).ConfigureAwait(false));
                }
                else
                {
                    // Unchanged from GH-4742, so a claim stored by an earlier version still matches its retry
                    hash.AppendData(_fingerprintSeparator);
                    hash.AppendData(buffer, 0, read);
                    if (read > 0)
                    {
                        await appendToEndAsync(hash, request.Body, buffer, context.RequestAborted)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            request.Body.Position = 0;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// A hash of each part's headers and content, in the order sent, or null when the body is not multipart,
    /// cannot be read as multipart or has more parts than a form may have values, which the caller hashes as the
    /// bytes sent.
    /// </summary>
    private static async Task<byte[]?> hashMultipartSectionsAsync(HttpContext context, byte[] buffer)
    {
        var request = context.Request;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !mediaType.MediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary)) return null;

        // The limits the endpoint's own read applies, so a request it accepts is one this can read
        var options = context.RequestServices?.GetService<IOptions<FormOptions>>()?.Value ?? new FormOptions();
        var limits = context.GetEndpoint()?.Metadata.GetMetadata<IFormOptionsMetadata>();

        // The endpoint's form read refuses a longer boundary anyway
        if (boundary.Length > (limits?.MultipartBoundaryLengthLimit ?? options.MultipartBoundaryLengthLimit))
        {
            return null;
        }

        var partsLimit = limits?.ValueCountLimit ?? options.ValueCountLimit;
        var parts = 0;
        var antiforgeryField = antiforgeryFieldOf(context);

        using var sections = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            request.Body.Position = 0;

            // The reader wants its buffer 128 bytes longer than the boundary, which a raised boundary limit can push
            // past its default
            var reader = new MultipartReader(boundary, request.Body,
                Math.Max(MultipartReaderBufferSize, boundary.Length + 128))
            {
                HeadersCountLimit = limits?.MultipartHeadersCountLimit ?? options.MultipartHeadersCountLimit,
                HeadersLengthLimit = limits?.MultipartHeadersLengthLimit ?? options.MultipartHeadersLengthLimit
            };

            while (await reader.ReadNextSectionAsync(context.RequestAborted).ConfigureAwait(false) is { } section)
            {
                if (++parts > partsLimit) return null;

                if (isAntiforgeryToken(section, antiforgeryField))
                {
                    await section.Body.DrainAsync(context.RequestAborted).ConfigureAwait(false);
                    continue;
                }

                appendHeaders(part, section.Headers ?? []);

                await appendToEndAsync(part, section.Body, buffer, context.RequestAborted).ConfigureAwait(false);

                // One fixed-size hash per part, so content cannot shift from one part into the next
                sections.AppendData(part.GetHashAndReset());
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return null;
        }

        return sections.GetHashAndReset();
    }

    /// <summary>
    /// The form, when something ahead of the endpoint read it before the body was buffered and left no body behind
    /// </summary>
    private static IFormCollection? formReadAhead(HttpContext context)
    {
        return context.Features.Get<IFormFeature>()?.Form is { } form && (form.Count > 0 || form.Files.Count > 0)
            ? form
            : null;
    }

    /// <summary>
    /// The fields of a form-encoded body, or null when the body is not form-encoded or cannot be read as a form
    /// within the limits the endpoint's own read applies, which the caller hashes as the bytes sent.
    /// </summary>
    private static async Task<Dictionary<string, StringValues>?> readUrlEncodedFormAsync(HttpContext context)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var options = context.RequestServices?.GetService<IOptions<FormOptions>>()?.Value ?? new FormOptions();
        var limits = context.GetEndpoint()?.Metadata.GetMetadata<IFormOptionsMetadata>();

        try
        {
            request.Body.Position = 0;

            using var reader = new FormReader(request.Body, mediaType.Encoding ?? Encoding.UTF8)
            {
                ValueCountLimit = limits?.ValueCountLimit ?? options.ValueCountLimit,
                KeyLengthLimit = limits?.KeyLengthLimit ?? options.KeyLengthLimit,
                ValueLengthLimit = limits?.ValueLengthLimit ?? options.ValueLengthLimit
            };

            return await reader.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or DecoderFallbackException)
        {
            return null;
        }
    }

    // A form field of this name is left out of the fingerprint: a client that loads the page again is given a new
    // antiforgery token for the same request
    private static string? antiforgeryFieldOf(HttpContext context)
        => context.RequestServices?.GetService<IOptions<AntiforgeryOptions>>()?.Value.FormFieldName;

    private static bool isAntiforgeryToken(MultipartSection section, string? antiforgeryField)
    {
        return antiforgeryField != null &&
               ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) &&
               disposition.IsFormDisposition() &&
               string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, antiforgeryField,
                   StringComparison.Ordinal);
    }

    /// <summary>
    /// A hash of a form's fields by name, as a form keeps no order for them, and its files in the order sent,
    /// leaving out the antiforgery token.
    /// </summary>
    private static async Task<byte[]> hashFormAsync(HttpContext context,
        IEnumerable<KeyValuePair<string, StringValues>> form, IFormFileCollection? files, byte[] buffer)
    {
        var antiforgeryField = antiforgeryFieldOf(context);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var fields = form
            .Where(x => antiforgeryField == null || !string.Equals(x.Key, antiforgeryField, StringComparison.Ordinal))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToArray();

        appendLength(hash, fields.Length);
        foreach (var field in fields)
        {
            appendWithLength(hash, field.Key);
            appendLength(hash, field.Value.Count);
            foreach (var value in field.Value)
            {
                appendWithLength(hash, value ?? string.Empty);
            }
        }

        files ??= new FormFileCollection();
        appendLength(hash, files.Count);
        foreach (var formFile in files)
        {
            appendWithLength(file, formFile.Name);
            appendWithLength(file, formFile.FileName);
            appendHeaders(file, formFile.Headers ?? (IEnumerable<KeyValuePair<string, StringValues>>)[]);

            await using var content = formFile.OpenReadStream();
            await appendToEndAsync(file, content, buffer, context.RequestAborted).ConfigureAwait(false);

            // One fixed-size hash per file, so content cannot shift from one file into the next
            hash.AppendData(file.GetHashAndReset());
        }

        return hash.GetHashAndReset();
    }

    // Counted and length-prefixed, so a header or one of its values cannot shift into the next one or into the
    // content that follows
    private static void appendHeaders(IncrementalHash hash, IEnumerable<KeyValuePair<string, StringValues>> headers)
    {
        var sorted = headers.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToArray();

        appendLength(hash, sorted.Length);
        foreach (var header in sorted)
        {
            appendWithLength(hash, header.Key.ToLowerInvariant());
            appendLength(hash, header.Value.Count);
            foreach (var value in header.Value)
            {
                appendWithLength(hash, value ?? string.Empty);
            }
        }
    }

    private static async Task<long> appendToEndAsync(IncrementalHash hash, Stream stream, byte[] buffer,
        CancellationToken cancellation)
    {
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            length += read;
        }

        return length;
    }

    private static void appendWithLength(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        appendLength(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void appendLength(IncrementalHash hash, int length)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        hash.AppendData(bytes);
    }

    private static string endpointOf(HttpRequest request)
        => $"{request.Method.ToUpperInvariant()} {request.PathBase}{request.Path}";

    /// <summary>
    /// GH-4742. Answers a request that lost its claim: the stored response when it is a repeat of the same
    /// request, 422 when it is a different one, and 409 while the first is still running, or for as long as the
    /// claim stays unanswered (its response could not be stored).
    /// </summary>
    public async Task AnswerDeduplicatedRepeatAsync(HttpContext context, DeduplicatedResponseClaim claim,
        string? fingerprint, string keyName)
    {
        context.Items[_deduplicatedRepeatAnswered] = true;

        if (claim.Fingerprint != fingerprint)
        {
            recordDeduplicationOutcome(context, ClaimOutcome.Mismatched);
            await WriteProblems(StatusCodes.Status422UnprocessableEntity,
                string.Format(CultureInfo.InvariantCulture, ProblemDetailsConstants.IdempotencyKeyReusedDetail, keyName),
                context, null).ConfigureAwait(false);
            return;
        }

        if (claim.Response is not { } response)
        {
            recordDeduplicationOutcome(context, ClaimOutcome.InProgress);
            await WriteProblems(StatusCodes.Status409Conflict,
                string.Format(CultureInfo.InvariantCulture, ProblemDetailsConstants.IdempotencyKeyInProgressDetail, keyName),
                context, null).ConfigureAwait(false);
            return;
        }

        recordDeduplicationOutcome(context, ClaimOutcome.Replayed);

        context.Response.StatusCode = response.StatusCode;

        if (_options.MarkDeduplicatedReplays)
        {
            context.Response.Headers[_options.DeduplicatedReplayHeaderName] = "true";
        }

        if (response.Location != null)
        {
            context.Response.Headers.Location = response.Location;
        }

        if (response.Body != null)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// GH-5160. Answers a request whose commit failed, when a concurrent request with the same key committed its claim first:
    /// this request's work rolled back, so it is answered from that claim as any repeat is. False, and the caller
    /// rethrows <paramref name="failure" />, when there is no key, the response has started, there is no claim to
    /// answer from or it cannot be read, or the claim is this request's own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The commit runs before the response is written, so nothing has been sent. What this request's endpoint and
    /// middleware set for a response its rolled-back work no longer backs (status, <c>Location</c>, any other
    /// header) is cleared first, as ASP.NET Core's exception handler clears a response it replaces.
    /// </para>
    /// <para>
    /// On Marten the outbox flush and any session listener's after-commit work run inside <c>SaveChangesAsync</c>,
    /// after the database commit. A failure there finds this request's OWN claim committed. That is not a lost race:
    /// it is rethrown, as on claim-and-release, and a retry is answered from the claim. Told apart by
    /// <paramref name="ownClaim" />'s token, which is unique to this attempt.
    /// </para>
    /// </remarks>
    public async Task<bool> TryAnswerDeduplicatedCommitFailureAsync(HttpContext context,
        DeduplicatedResponses responses, string? deduplicationId, string? fingerprint,
        PendingDeduplicatedResponseClaim? ownClaim, string keyName, Type? ancillaryStoreMarker, Exception failure)
    {
        // GH-5206: decided here, once and for all; a failure of the commit is not a failure before it
        context.Items[_deduplicatedCommitFailed] = true;

        if (string.IsNullOrWhiteSpace(deduplicationId) || context.Response.HasStarted) return false;

        var logger = context.RequestServices.GetService<ILogger<DeduplicatedResponses>>();

        DeduplicatedResponseClaim? winner;
        try
        {
            if (ownClaim != null && await responses.HoldsClaimAsync(ownClaim, ancillaryStoreMarker).ConfigureAwait(false))
            {
                logger?.LogWarning(failure,
                    "The commit for deduplicated id '{DeduplicationId}' failed after its claim was written; a retry will be answered from that claim",
                    deduplicationId);
                recordDeduplicationOutcome(context, ClaimOutcome.Claimed);
                return false;
            }

            winner = await responses.FindAsync(deduplicationId, ancillaryStoreMarker).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Never mask the commit failure being unwound
            logger?.LogError(e, "Failed to read the claim on deduplicated id '{DeduplicationId}' after its commit failed",
                deduplicationId);
            return false;
        }

        if (winner == null) return false;

        logger?.LogInformation(failure,
            "A concurrent request committed deduplicated id '{DeduplicationId}' first; this request's commit failed and its work was rolled back",
            deduplicationId);

        context.Response.Clear();
        await AnswerDeduplicatedRepeatAsync(context, winner, fingerprint, keyName).ConfigureAwait(false);
        return true;
    }

    /// <summary>GH-5160. The commit of a <c>[DeduplicatedWithResponse]</c> claim written inside the transaction succeeded.</summary>
    public static void MarkDeduplicatedResponseCommitted(HttpContext context)
    {
        context.Items[_deduplicatedResponseCommitted] = true;
        releaseDeduplicatedRefusalWatch(context);

        if (IsDeduplicatedWorkDone(context)) recordDeduplicationOutcome(context, ClaimOutcome.Claimed);
    }

    /// <summary>GH-5160. Has the commit of a <c>[DeduplicatedWithResponse]</c> claim written inside the transaction succeeded?</summary>
    public static bool IsDeduplicatedResponseCommitted(HttpContext context)
        => context.Items.ContainsKey(_deduplicatedResponseCommitted);

    /// <summary>
    /// GH-4742. Called once the endpoint has run, after any commit on claim-and-release and just before it when the
    /// claim is written inside the transaction: the response about to be written, for the claim to store, as
    /// <see cref="WriteJsonAsync{T}" /> will write it, with the status and <c>Location</c> already set; an
    /// <see cref="IResult" /> is described from the result, before it executes. Unless that response is a failure
    /// (400 and up), the work is done and the claim is kept from here on. Null records nothing.
    /// </summary>
    public DeduplicatedResponse? CompleteDeduplicatedRequest<T>(HttpContext context, string? deduplicationId,
        T? resource, int missingResourceStatusCode)
        => CompleteDeduplicatedRequest(context, deduplicationId, resource, missingResourceStatusCode, true);

    /// <summary>
    /// As <see cref="CompleteDeduplicatedRequest{T}(HttpContext, string, T, int)" />. With
    /// <paramref name="storeBody" /> false the body is never serialized, and the claim stores the status and
    /// <c>Location</c> alone. See <see cref="DeduplicatedWithResponseRequirement.StoreBody" />.
    /// </summary>
    public DeduplicatedResponse? CompleteDeduplicatedRequest<T>(HttpContext context, string? deduplicationId,
        T? resource, int missingResourceStatusCode, bool storeBody)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return null;

        // By the declared type, which picked the response writer: an IResult returned as object is written as JSON
        if (typeof(IResult).IsAssignableFrom(typeof(T)) && resource is IResult result)
        {
            return completeDeduplicatedResult(context, deduplicationId, result, storeBody);
        }

        var status = resource is null ? missingResourceStatusCode : context.Response.StatusCode;
        if (status >= 400) return null;

        markDeduplicatedWorkDone(context);

        var location = context.Response.Headers.Location;

        try
        {
            return new DeduplicatedResponse(status,
                resource is null || !storeBody ? null : JsonSerializer.Serialize(resource, _jsonOptions),
                location.Count == 0 ? null : location.ToString());
        }
        catch (Exception e)
        {
            // The work is done, so the claim stays: repeats get 409 until it expires rather than running it again.
            context.RequestServices.GetService<ILogger<DeduplicatedResponses>>()?.LogError(e,
                "Failed to serialize the response for deduplicated id '{DeduplicationId}' to store it", deduplicationId);
            return null;
        }
    }

    private static readonly HashSet<Type> _replayableResults =
    [
        typeof(Ok), typeof(Ok<>), typeof(Created), typeof(Created<>), typeof(Accepted), typeof(Accepted<>),
        typeof(NoContent), typeof(StatusCodeHttpResult), typeof(EmptyHttpResult)
    ];

    private static readonly HashSet<Type> _resultUnions =
        [typeof(Results<,>), typeof(Results<,,>), typeof(Results<,,,>), typeof(Results<,,,,>), typeof(Results<,,,,,>)];

    private static bool isReplayableResult(Type type)
        => _replayableResults.Contains(type.IsGenericType ? type.GetGenericTypeDefinition() : type);

    private static bool isResultUnion(Type type)
        => type.IsGenericType && _resultUnions.Contains(type.GetGenericTypeDefinition());

    internal static bool CanReplayResultOf(Type resultType)
    {
        if (isResultUnion(resultType))
        {
            return resultType.GetGenericArguments().Any(CanReplayResultOf);
        }

        if (resultType.IsInterface)
        {
            var definition = resultType.IsGenericType ? resultType.GetGenericTypeDefinition() : resultType;
            return _replayableResults.Any(replayable => replayable.GetInterfaces().Any(implemented =>
                (implemented.IsGenericType ? implemented.GetGenericTypeDefinition() : implemented) == definition));
        }

        return isReplayableResult(resultType);
    }

    private static DeduplicatedResponse? completeDeduplicatedResult(HttpContext context, string deduplicationId,
        IResult result, bool storeBody)
    {
        // Only ASP.NET Core's unions are known to write exactly what the arm they hold writes
        while (isResultUnion(result.GetType()) && result is INestedHttpResult nested) result = nested.Result;

        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? context.Response.StatusCode;
        if (status >= 400 || result is ChallengeHttpResult or ForbidHttpResult) return null;

        markDeduplicatedWorkDone(context);

        var type = result.GetType();

        if (!isReplayableResult(type))
        {
            context.RequestServices.GetService<ILogger<DeduplicatedResponses>>()?.LogError(
                "The {ResultType} answering deduplicated id '{DeduplicationId}' is not stored, because it writes more than a status, a JSON body and a Location",
                type.FullNameInCode(), deduplicationId);
            return null;
        }

        try
        {
            // Created.ExecuteAsync sets the header only when Location is not empty.
            var location = readLocation(result, type);
            if (string.IsNullOrEmpty(location)) location = context.Response.Headers.Location.ToString();

            return new DeduplicatedResponse(status,
                storeBody && result is IValueHttpResult { Value: { } value }
                    ? serializeAsResultWrites(context, type, value)
                    : null,
                string.IsNullOrEmpty(location) ? null : location);
        }
        catch (Exception e)
        {
            context.RequestServices.GetService<ILogger<DeduplicatedResponses>>()?.LogError(e,
                "Failed to serialize the response for deduplicated id '{DeduplicationId}' to store it", deduplicationId);
            return null;
        }
    }

    private static ImHashMap<Type, Func<IResult, string?>> _locationReaders =
        ImHashMap<Type, Func<IResult, string?>>.Empty;

    // ASP.NET Core has no interface for Location, so Created<T> and Accepted<T> get a getter built once per closed type
    private static string? readLocation(IResult result, Type type)
    {
        switch (result)
        {
            case Created created: return created.Location;
            case Accepted accepted: return accepted.Location;
        }

        if (!type.IsGenericType) return null;

        if (!_locationReaders.TryFind(type, out var reader))
        {
            var definition = type.GetGenericTypeDefinition();
            var name = definition == typeof(Created<>) ? nameof(readCreatedLocation)
                : definition == typeof(Accepted<>) ? nameof(readAcceptedLocation)
                : null;

            reader = name == null
                ? static _ => null
                : (Func<IResult, string?>)typeof(HttpHandler)
                    .GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .MakeGenericMethod(type.GetGenericArguments()[0])
                    .CreateDelegate(typeof(Func<IResult, string?>));

            _locationReaders = _locationReaders.AddOrUpdate(type, reader);
        }

        return reader(result);
    }

    private static string? readCreatedLocation<T>(IResult result) => ((Created<T>)result).Location;
    private static string? readAcceptedLocation<T>(IResult result) => ((Accepted<T>)result).Location;

    // As ASP.NET Core's HttpResultsHelper.WriteResultAsJsonAsync writes Ok<T>, Created<T> and Accepted<T>: with its own
    // JsonOptions, as the declared TValue unless the runtime type differs and TValue has no known polymorphism.
    private static string serializeAsResultWrites(HttpContext context, Type resultType, object value)
    {
        var options = (context.RequestServices.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value
                       ?? new Microsoft.AspNetCore.Http.Json.JsonOptions()).SerializerOptions;

        var declared = resultType.GetGenericArguments()[0];
        var typeInfo = options.GetTypeInfo(declared);

        return value.GetType() == declared || declared.IsSealed || declared.IsValueType ||
               typeInfo.PolymorphismOptions != null
            ? JsonSerializer.Serialize(value, typeInfo)
            : JsonSerializer.Serialize<object>(value, options);
    }

    /// <summary>GH-4742. Has the endpoint's work been done, so its claim must be kept?</summary>
    public static bool IsDeduplicatedWorkDone(HttpContext context) => context.Items.ContainsKey(_deduplicatedWorkDone);

    // Both CompleteDeduplicatedRequest and KeepDeduplicatedClaimIfCommitted can get here in one request (the commit
    // succeeds, then the flush throws), so only the first counts
    private static void markDeduplicatedWorkDone(HttpContext context)
    {
        if (!context.Items.TryAdd(_deduplicatedWorkDone, true)) return;

        if (context.Items.ContainsKey(_deduplicatedClaimHeld))
        {
            recordDeduplicationOutcome(context, ClaimOutcome.Claimed);
        }
    }

    private static void recordDeduplicationOutcome(HttpContext context, ClaimOutcome outcome)
        => context.RequestServices.GetService<DeduplicatedResponses>()?.RecordOutcome(context, outcome);

    /// <summary>
    /// GH-5613. Records how a <c>[Deduplicated]</c> endpoint's request ended. Public only because generated code calls
    /// it.
    /// </summary>
    public static void RecordDeduplicationOutcome(HttpContext context, DeduplicatedExecutionOutcome outcome)
        => recordDeduplicationOutcome(context, outcome switch
        {
            DeduplicatedExecutionOutcome.Claimed => ClaimOutcome.Claimed,
            DeduplicatedExecutionOutcome.Duplicate => ClaimOutcome.Duplicate,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        });

    /// <summary>
    /// GH-5165. The database commit of a claim-and-release <c>[DeduplicatedWithResponse]</c> endpoint succeeded. Called
    /// by the persistence provider as soon as it does, before anything else inside the commit call can still throw.
    /// </summary>
    public static void MarkDeduplicatedDatabaseCommitted(HttpContext context)
        => context.Items[_deduplicatedDatabaseCommitted] = true;

    /// <summary>
    /// GH-5165. On a failure: if the endpoint's database commit had already succeeded, its work is done and the claim
    /// is kept, unanswered, so repeats are refused with 409 until it expires rather than running the work again.
    /// </summary>
    /// <remarks>
    /// On Marten, the outbox flush and session listeners run inside <c>SaveChangesAsync</c> after the database commit,
    /// so the call can throw over committed work. Only on a failure: a request that completes normally keeps its
    /// usual rule, which gives the claim back when the answer is a failure status.
    /// </remarks>
    public static void KeepDeduplicatedClaimIfCommitted(HttpContext context)
    {
        if (context.Items.ContainsKey(_deduplicatedDatabaseCommitted))
        {
            markDeduplicatedWorkDone(context);
        }
    }

    /// <summary>
    /// GH-4742. As <see cref="ReleaseDeduplicationClaimBeforeFailureResponse" />, for a
    /// <c>[DeduplicatedWithResponse]</c> claim: a response that starts before the work is done, whatever its
    /// status, gives the claim back before it is flushed.
    /// </summary>
    public static void ReleaseDeduplicatedResponseBeforeFailureResponse(HttpContext context,
        DeduplicatedResponses responses, string? deduplicationId, string claimToken, Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return;

        context.Items[_deduplicatedClaimHeld] = true;

        context.Response.OnStarting(async () =>
        {
            if (!IsDeduplicatedWorkDone(context))
            {
                await responses.ReleaseUnansweredAsync(deduplicationId, claimToken, ancillaryStoreMarker).ConfigureAwait(false);
            }
        });
    }

    private static bool isRequestJson(HttpContext context)
    {
        var contentType = context.Request.ContentType;
        if (contentType.IsEmpty())
        {
            return true; // Sure, we'll just go with this.
        }

        if (contentType.StartsWith("application/json") || contentType.StartsWith("text/json") || contentType.Contains("*/*"))
        {
            return true;
        }

        // Support custom MIME types with +json suffix per RFC 6839 (e.g. "application/vnd.myapp.v1+json")
        if (contentType.Contains("+json"))
        {
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public async ValueTask<(T?, HandlerContinuation)> ReadJsonAsync<T>(HttpContext context, bool optional = false)
    {
        // An optional body -- a nullable [FromBody] parameter, or a nullable [FromBody] member of an
        // [AsParameters] type -- binds null when the request carries no body, exactly as minimal APIs
        // decide it: the server is asked through IHttpRequestBodyDetectionFeature.CanHaveBody rather than
        // Content-Length, because a chunked or HTTP/2 request carries its body with no Content-Length at
        // all (GH-4935). Content-Length: 0 is kept as the short-circuit for servers without the feature.
        //
        // When the server says there CAN be a body, the body is read, and an empty one fails below as
        // invalid JSON, a 422 since GH-6619 (a 400 before, the answer minimal APIs give a zero-byte chunked body).
        // There is deliberately no peek-and-forgive here any more (GH-4935, question 1).
        if (optional && (context.Request.ContentLength == 0 ||
                         context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false))
        {
            return (default, HandlerContinuation.Continue);
        }

        try
        {
            var stream = context.Request.Body;

            if (!isRequestJson(context))
            {
                context.Response.StatusCode = 415;
                return (default, HandlerContinuation.Stop);
            }

            if (!acceptsJson(context))
            {
                context.Response.StatusCode = 406;
                return (default, HandlerContinuation.Stop);
            }

            var body = await JsonSerializer.DeserializeAsync<T>(stream, _jsonOptions,
                context.RequestAborted);

            return (body, HandlerContinuation.Continue);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // GH-4528: this used to set a 204. A client that disconnects mid-upload then showed as a
            // *successful* no-content response in access logs and metrics, which is how a rash of aborted
            // uploads hides. Nothing is actually sent on an aborted request -- the socket is gone -- so the
            // status here exists only for logging and metrics, and it must not read as success. 499 is the
            // widely-understood "client closed request" convention (nginx, and what most access-log
            // pipelines already bucket separately).
            context.Response.StatusCode = ClientClosedRequest;

            var logger = context.RequestServices.GetService<ILogger<T>>();
            logger?.LogDebug(
                "The client aborted the request to {Url} while Wolverine was reading the JSON body for {Type}",
                context.Request.Path, typeof(T).FullNameInCode());

            return (default, HandlerContinuation.Stop);
        }
        catch (BadHttpRequestException e)
        {
            // GH-4933: the server refused the request body itself before any JSON was parsed: Kestrel's 413 for a
            // body over [RequestSizeLimit] / MaxRequestBodySize, a 400 for a malformed chunk or a truncated body, a
            // 408 for a body that arrives too slowly. Those are client errors that carry their own status, so answer
            // with it, as minimal APIs do. The general catch below would report it as a 500 "server side
            // serialization problem", which sends the client a retryable status for a request that can never
            // succeed, and writes a client-triggerable Error log on every one.
            var logger = context.RequestServices.GetService<ILogger<T>>();
            logger?.LogDebug(e, "The request body at {Url} could not be read for {Type}",
                context.Request.Path, typeof(T).FullNameInCode());

            await Results.Problem(new()
            {
                Type = $"https://httpstatuses.com/{e.StatusCode}",
                Title = ProblemDetailsConstants.RequestBodyNotReadTitle,
                Status = e.StatusCode,
                Detail = WolverineErrorReference.MessageForClients(e),
                Instance = context.Request.Path
            }).ExecuteAsync(context);

            return (default, HandlerContinuation.Stop);
        }
        catch (Exception e)
        {
            var logger = context.RequestServices.GetService<ILogger<T>>();

            if (e is JsonException jsonException)
            {
                // A body the client sent that is not valid JSON for T is the client's error, answered below with a
                // ProblemDetails saying where it broke. Logged at Debug, as a body Kestrel refused is (GH-4933): at
                // Error, every malformed request any client sends wrote an application failure with a full stack
                // trace (the Wolverine 7.2 release rehearsal, F18)
                logger?.LogDebug(e, "The JSON body at {Url} could not be read as {Type}; answered {StatusCode}",
                    context.Request.Path, typeof(T).FullNameInCode(), _options.InvalidRequestBodyStatusCode);

                // GH-6619. A 422 by default: the request was understood, its body could not be processed. Query
                // string, header and route values that do not parse stay a 400
                var status = _options.InvalidRequestBodyStatusCode;
                var details = new ProblemDetails
                {
                    Type = $"https://httpstatuses.com/{status}",
                    Title = ProblemDetailsConstants.InvalidJsonFormatTitle,
                    Status = status,
                    Detail = WolverineErrorReference.MessageForClients(jsonException),
                    Instance = context.Request.Path,
                    Extensions =
                    {
                        { ProblemDetailsConstants.LineNumberExtension, jsonException.LineNumber ?? 0 },
                        { ProblemDetailsConstants.BytePositionInLineExtension, jsonException.BytePositionInLine ?? 0 }
                    }
                };

                // GH-6745. A JsonException a custom converter throws has its own message without the path, but
                // System.Text.Json still sets Path on it
                if (jsonException.Path != null)
                {
                    details.Extensions[ProblemDetailsConstants.PathExtension] = jsonException.Path;
                }

                await Results.Problem(details).ExecuteAsync(context);
            }
            else
            {
                // A server-side serialization problem (below), so an Error with the exception
                logger?.LogError(e, "Error trying to deserialize JSON from incoming HTTP body at {Url} to type {Type}",
                    context.Request.Path, typeof(T).FullNameInCode());

                // GH-4528: this used to be a naked `StatusCode = 400` -- no ProblemDetails, no body, no
                // Content-Type. The client learned nothing and the only clue was the server log.
                //
                // It is also the wrong *class* of status. What lands here is not malformed JSON (that is
                // JsonException, above) but a type System.Text.Json cannot handle: a NotSupportedException
                // for a member it cannot deserialize, a throw from a custom JsonConverter, a
                // JsonSerializerOptions mismatch. Those are server-side configuration bugs, and no amount of
                // fixing the request body will help, so answer 500 and say which type and which exception --
                // the two things that actually locate the bug.
                await Results.Problem(new()
                {
                    Type = "https://httpstatuses.com/500",
                    Title = "Request body could not be deserialized",
                    Status = StatusCodes.Status500InternalServerError,
                    Detail =
                        $"The request body could not be deserialized to {typeof(T).FullNameInCode()}. This is a server side serialization problem rather than a malformed request: {e.GetType().Name} was thrown while reading the body. Check the JsonSerializerOptions and any custom JsonConverter registered for this type.",
                    Instance = context.Request.Path,
                    Extensions =
                    {
                        { "exceptionType", e.GetType().FullName },
                        { "targetType", typeof(T).FullNameInCode() }
                    }
                }).ExecuteAsync(context);
            }

            return (default, HandlerContinuation.Stop);
        }
    }

    /// <summary>
    /// Reads a required JSON body as <see cref="ReadJsonAsync{T}"/> does, and refuses one that is JSON <c>null</c>
    /// with a ProblemDetails of <see cref="WolverineHttpOptions.InvalidRequestBodyStatusCode"/>, a 422 by default
    /// (GH-6619). Called by generated code for a non-nullable body when
    /// <see cref="WolverineHttpOptions.RejectNullRequestBodies"/> is on.
    /// </summary>
    public async ValueTask<(T?, HandlerContinuation)> ReadNonNullJsonAsync<T>(HttpContext context)
    {
        var (body, continuation) = await ReadJsonAsync<T>(context);
        if (continuation == HandlerContinuation.Stop || body is not null)
        {
            return (body, continuation);
        }

        // GH-5976. JSON null is valid JSON, so it deserializes without the JsonException that makes an empty
        // body unreadable. It gets the same answer an empty body does, as in minimal APIs, and MVC reports "A
        // non-empty request body is required." GH-6619: that answer is a 422 by default
        var logger = context.RequestServices.GetService<ILogger<T>>();
        logger?.LogDebug("The request body at {Url} for {Type} is required but was JSON null",
            context.Request.Path, typeof(T).FullNameInCode());

        var status = _options.InvalidRequestBodyStatusCode;
        await Results.Problem(new()
        {
            Type = $"https://httpstatuses.com/{status}",
            Title = ProblemDetailsConstants.RequestBodyRequiredTitle,
            Status = status,
            Detail = $"The request body for {typeof(T).NameInCode()} is required, and was JSON null.",
            Instance = context.Request.Path
        }).ExecuteAsync(context);

        return (default, HandlerContinuation.Stop);
    }

    private static bool acceptsJson(HttpContext context)
    {
        var headers = new RequestHeaders(context.Request.Headers);

        if (!headers.Accept.Any())
        {
            return true;
        }

        return headers.Accept
            .Any(x => x.MediaType is { HasValue: true } &&
                (x.MediaType.Value is "application/json" or "application/problem+json" or "*/*" or "text/json"
                 || x.MediaType.Value!.Contains("+json")));
    }

    /// <summary>
    ///     Write the endpoint's resource as JSON, or -- when it is null -- an empty response with
    ///     <paramref name="missingStatusCode" />. The status code is resolved once at bootstrapping time by
    ///     <c>HttpChain.ResolveMissingResponseBody()</c> and baked into the generated code, so this stays a
    ///     constant on the hot path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Task WriteJsonAsync<T>(HttpContext context, T? body, int missingStatusCode = 404)
    {
        if (body == null)
        {
            context.Response.StatusCode = missingStatusCode;
            return Task.CompletedTask;
        }

        return context.Response.WriteAsJsonAsync(body, _jsonOptions, context.RequestAborted);
    }

    /// <summary>
    ///     GH-6281. Write a page of results from an endpoint that takes a <see cref="Paging.PageRequest" />: the RFC 8288
    ///     <c>Link</c> headers, then the body through <see cref="Paging.PagingOptions.Writer" />. A null page is an empty
    ///     <paramref name="missingStatusCode" />
    /// </summary>
    public Task WritePagedListAsync<T>(HttpContext context, JasperFx.Pagination.IPagedList<T>? page, int missingStatusCode = 404)
    {
        if (page == null)
        {
            context.Response.StatusCode = missingStatusCode;
            return Task.CompletedTask;
        }

        var paging = _options.Paging;
        if (paging.WriteLinkHeaders)
        {
            context.Response.Headers.Link = Paging.PageLinks.Build(context.Request, page);
        }

        return paging.Writer.WriteAsync(context, page, _jsonOptions);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Task WriteProblems(ProblemDetails details, HttpContext context)
    {
        return Results.Problem(details).ExecuteAsync(context);
    }

    /// <summary>
    ///     GH-6751. Called by generated code for a <see cref="ProblemDetails" /> returned from a <c>Validate</c>,
    ///     <c>Before</c>, <c>Load</c> or other before-type method. One without a <see cref="ProblemDetails.Status" />
    ///     answered ASP.NET Core's default of 500, where the documentation and the OpenAPI document both said 400. It is
    ///     written with <paramref name="defaultStatusCode" />: 400, or the one <c>ProblemDetails</c> status the method
    ///     declares with <c>[ProducesResponseType]</c>
    /// </summary>
    public static Task WriteProblems(ProblemDetails details, HttpContext context, int defaultStatusCode)
    {
        details.Status ??= defaultStatusCode;
        return Results.Problem(details).ExecuteAsync(context);
    }

    /// <summary>
    /// Called by generated code when <see cref="WolverineHttpOptions.RejectUnparseableQueryValues"/>
    /// is enabled and a query string value is present but cannot be parsed to the expected
    /// parameter type. Writes a 400 ProblemDetails response naming the offending query string
    /// parameter, matching ASP.NET Core minimal API binding behavior. GH-3372.
    /// </summary>
    public static Task WriteQueryValueParsingProblem(HttpContext context, string parameterName, string? rawValue,
        string expectedType)
    {
        var details = new ProblemDetails
        {
            Status = 400,
            Title = ProblemDetailsConstants.InvalidQueryStringValueTitle,
            Detail =
                $"Query string parameter '{parameterName}' has the value '{rawValue}' which cannot be parsed to the expected type {expectedType}"
        };

        details.Extensions[ProblemDetailsConstants.ParameterExtension] = parameterName;
        details.Extensions[ProblemDetailsConstants.ValueExtension] = rawValue;

        return Results.Problem(details).ExecuteAsync(context);
    }

    /// <summary>
    /// Called by generated code when <see cref="WolverineHttpOptions.RejectUnparseableHeaderValues"/>
    /// is enabled and a header value is present but cannot be parsed to the expected parameter type.
    /// Writes a 400 ProblemDetails response naming the offending header, the header counterpart of
    /// <see cref="WriteQueryValueParsingProblem"/>.
    /// </summary>
    public static Task WriteHeaderValueParsingProblem(HttpContext context, string headerName, string? rawValue,
        string expectedType)
    {
        var details = new ProblemDetails
        {
            Status = 400,
            Title = ProblemDetailsConstants.InvalidHeaderValueTitle,
            Detail =
                $"Header '{headerName}' has the value '{rawValue}' which cannot be parsed to the expected type {expectedType}"
        };

        details.Extensions[ProblemDetailsConstants.HeaderExtension] = headerName;
        details.Extensions[ProblemDetailsConstants.ValueExtension] = rawValue;

        return Results.Problem(details).ExecuteAsync(context);
    }
}