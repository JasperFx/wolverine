namespace Wolverine.Http;

/// <summary>
///     GH-6274. Binds the raw HTTP request body to this parameter instead of deserializing it as JSON. Supported
///     parameter types are <see cref="string" /> (the body as text, decoded with the request's charset and UTF-8
///     when it names none), <c>byte[]</c>, <see cref="ReadOnlyMemory{T}">ReadOnlyMemory&lt;byte&gt;</see>,
///     <see cref="System.IO.Stream" /> and <see cref="System.IO.Pipelines.PipeReader" />.
/// </summary>
/// <remarks>
///     A <c>string</c>, <c>byte[]</c> or <c>ReadOnlyMemory&lt;byte&gt;</c> raw body can sit beside a JSON request
///     body in the same endpoint -- the webhook case, where a signature is computed over the exact bytes. The
///     request is buffered so the body is read twice: once as raw bytes, then again as JSON. A
///     <see cref="System.IO.Stream" /> or <see cref="System.IO.Pipelines.PipeReader" /> hands the endpoint the
///     body itself, so nothing else on the endpoint may read the body.
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class RawBodyAttribute : Attribute;
