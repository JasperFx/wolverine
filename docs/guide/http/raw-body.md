# Raw Request Body <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Most Wolverine.HTTP endpoints take their request body as a JSON model, or as [form data](./forms). Sometimes you
need the body exactly as it arrived instead: a webhook receiver that has to verify a signature over the exact
bytes, an endpoint that accepts `text/plain`, or an upload that is not multipart. For those, mark a parameter with
`[RawBody]`:

<!-- snippet: sample_raw_body_as_text -->
<a id='snippet-sample_raw_body_as_text'></a>
```cs
public static class RawTextEndpoint
{
    // The body as text, decoded with the request's charset (UTF-8 when it names none)
    [WolverinePost("/raw/text")]
    public static string Post([RawBody] string body) => $"received {body.Length} characters: {body}";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RawBodyEndpoints.cs#L12-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raw_body_as_text' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[RawBody]` works on these parameter types:

| Parameter type          | What it binds                                                                                     |
|-------------------------|---------------------------------------------------------------------------------------------------|
| `string`                | The body as text, decoded with the charset of the request's `Content-Type`, or UTF-8 without one |
| `byte[]`                | Every byte of the body                                                                            |
| `ReadOnlyMemory<byte>`  | Every byte of the body                                                                            |
| `Stream`                | `HttpRequest.Body`, unbuffered                                                                    |
| `PipeReader`            | `HttpRequest.BodyReader`, unbuffered                                                              |

Any other type marked `[RawBody]` fails at startup. An empty body binds an empty string or an empty array.

<!-- snippet: sample_raw_body_as_bytes -->
<a id='snippet-sample_raw_body_as_bytes'></a>
```cs
public static class RawBytesEndpoint
{
    // Every byte as it arrived. byte[] and ReadOnlyMemory<byte> both work
    [WolverinePost("/raw/bytes")]
    public static string Post([RawBody] byte[] body) => $"received {body.Length} bytes";

    [WolverinePost("/raw/memory")]
    public static string Post2([RawBody] ReadOnlyMemory<byte> body) => $"received {body.Length} bytes";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RawBodyEndpoints.cs#L21-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raw_body_as_bytes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Streaming the Body <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

A `Stream` or `PipeReader` parameter hands the endpoint the request body itself, so a large upload never has to be
held in memory. ASP.NET Core's own `[FromBody]` works the same as `[RawBody]` on these two types:

<!-- snippet: sample_raw_body_as_stream -->
<a id='snippet-sample_raw_body_as_stream'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RawBodyEndpoints.cs#L33-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raw_body_as_stream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The body can only be read once, so an endpoint that takes a `Stream` or `PipeReader` cannot also read a JSON body,
a form, uploaded files or a `MultipartReader`. Wolverine refuses such an endpoint at startup.

::: info
`[FromBody]` on a `string`, `byte[]` or `ReadOnlyMemory<byte>` parameter keeps the meaning it had before Wolverine
7.0 (a `string` binds from the query string by its name), so no existing endpoint changes. Use `[RawBody]` to read
the body into those types.
:::

## Content Types <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Without anything else, a raw body endpoint takes a request of any content type, since a webhook does not get to
choose its sender's `Content-Type`. The OpenAPI document describes a `string` body as `text/plain` and every other
raw body as `application/octet-stream`.

To narrow what the endpoint accepts, and to name those content types in the OpenAPI document, use Wolverine's
`[AcceptsContentType]` or ASP.NET Core's `[Consumes]`. A request with any other content type is answered with 415:

<!-- snippet: sample_raw_body_with_declared_content_type -->
<a id='snippet-sample_raw_body_with_declared_content_type'></a>
```cs
public static class RawCsvEndpoint
{
    // [AcceptsContentType] (or [Consumes]) narrows the content types the endpoint takes, and
    // names them in the OpenAPI document. Anything else is answered with 415
    [WolverinePost("/raw/csv"), AcceptsContentType("text/csv")]
    public static string Post([RawBody] string csv)
        => $"{csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} rows";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RawBodyEndpoints.cs#L69-L78' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raw_body_with_declared_content_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Raw Bytes and a JSON Model Together <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

A signed webhook needs both: the exact bytes to check the signature against, and the deserialized model to act on.
Take the raw body as a `byte[]`, `ReadOnlyMemory<byte>` or `string` beside a JSON request body, in the endpoint or in
its middleware. Wolverine then buffers the request, reads the raw bytes first, rewinds, and deserializes the JSON
body as usual. Here the signature check is a `Validate` method that stops the request before the endpoint runs:

<!-- snippet: sample_raw_body_webhook_signature -->
<a id='snippet-sample_raw_body_webhook_signature'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RawBodyEndpoints.cs#L82-L108' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raw_body_webhook_signature' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a test for it with [Alba](./integration-testing):

<!-- snippet: sample_testing_a_signed_webhook -->
<a id='snippet-sample_testing_a_signed_webhook'></a>
```cs
[Fact]
public async Task signed_webhook_reads_the_raw_bytes_and_the_json_model()
{
    var json = """{"action":"opened","number":6274}""";
    var bytes = Encoding.UTF8.GetBytes(json);
    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SignedWebhookEndpoint.Secret));
    var signature = "sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(bytes));

    var result = await Scenario(x =>
    {
        x.Post.ByteArray(bytes).ToUrl("/raw/webhook");
        x.WithRequestHeader("Content-Type", "application/json");
        x.WithRequestHeader("X-Hub-Signature-256", signature);
    });

    (await result.ReadAsTextAsync()).ShouldBe("opened #6274");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/raw_request_body_binding_6274.cs#L138-L156' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_signed_webhook' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Only a JSON body can be read beside a raw body. A form or file upload beside a raw body fails at startup.
