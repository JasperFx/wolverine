using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace WolverineWebApi;

// GH-6274: binding the raw request body

#region sample_raw_body_as_text
public static class RawTextEndpoint
{
    // The body as text, decoded with the request's charset (UTF-8 when it names none)
    [WolverinePost("/raw/text")]
    public static string Post([RawBody] string body) => $"received {body.Length} characters: {body}";
}
#endregion

#region sample_raw_body_as_bytes
public static class RawBytesEndpoint
{
    // Every byte as it arrived. byte[] and ReadOnlyMemory<byte> both work
    [WolverinePost("/raw/bytes")]
    public static string Post([RawBody] byte[] body) => $"received {body.Length} bytes";

    [WolverinePost("/raw/memory")]
    public static string Post2([RawBody] ReadOnlyMemory<byte> body) => $"received {body.Length} bytes";
}
#endregion

#region sample_raw_body_as_stream
public static class RawStreamEndpoints
{
    // The request body itself, unbuffered. [FromBody] or [RawBody] work the same on Stream and PipeReader
    [WolverinePut("/raw/stream")]
    public static async Task<string> Put([FromBody] Stream body, CancellationToken cancellation)
    {
        // Copy it to wherever it is going (blob storage, a file) instead of holding it in memory
        var length = 0L;
        var buffer = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellation)) > 0)
        {
            length += read;
        }

        return $"streamed {length} bytes";
    }

    [WolverinePut("/raw/pipe")]
    public static async Task<string> Put2([RawBody] PipeReader body, CancellationToken cancellation)
    {
        var length = 0L;
        while (true)
        {
            var result = await body.ReadAsync(cancellation);
            length += result.Buffer.Length;
            body.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted) break;
        }

        return $"piped {length} bytes";
    }
}
#endregion

#region sample_raw_body_with_declared_content_type
public static class RawCsvEndpoint
{
    // [AcceptsContentType] (or [Consumes]) narrows the content types the endpoint takes, and
    // names them in the OpenAPI document. Anything else is answered with 415
    [WolverinePost("/raw/csv"), AcceptsContentType("text/csv")]
    public static string Post([RawBody] string csv)
        => $"{csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} rows";
}
#endregion

public record GitHookPayload(string Action, int Number);

#region sample_raw_body_webhook_signature
public static class SignedWebhookEndpoint
{
    public const string Secret = "It's a secret to everybody";

    // The raw bytes and the deserialized model in one endpoint. Wolverine buffers the request,
    // reads the raw bytes, rewinds, and then deserializes the JSON body as usual
    public static ProblemDetails Validate(
        [RawBody] byte[] body,
        [FromHeader(Name = "X-Hub-Signature-256")] string? signature)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        var expected = "sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(body));

        if (signature != null && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature)))
        {
            return WolverineContinue.NoProblems;
        }

        return new ProblemDetails { Status = 401, Detail = "The webhook signature does not match its body" };
    }

    [WolverinePost("/raw/webhook")]
    public static string Post(GitHookPayload payload) => $"{payload.Action} #{payload.Number}";
}
#endregion

public static class RawBodyAndJsonInEitherOrderEndpoint
{
    // The JSON body comes first in the signature, but the raw bytes are still read first
    [WolverinePost("/raw/json-first")]
    public static string Post(GitHookPayload payload, [RawBody] string raw) => $"{payload.Action}:{raw.Length}";
}

public static class FromBodyStringEndpoint
{
    // GH-6274: [FromBody] on a string keeps the meaning it had before [RawBody] existed
    [WolverinePost("/raw/from-body-string")]
    public static string Post([FromBody] string? value) => value ?? "(null)";
}
