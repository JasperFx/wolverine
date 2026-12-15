using System.Security.Cryptography;
using Alba;
using Microsoft.AspNetCore.Builder;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Shouldly;
using WolverineWebApi;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6274: binding the raw request body with [RawBody], or [FromBody] on a Stream or PipeReader
public class raw_request_body_binding_6274 : IntegrationContext
{
    public raw_request_body_binding_6274(AppFixture fixture) : base(fixture)
    {
    }

    #region sample_posting_a_raw_text_body
    [Fact]
    public async Task bind_the_body_as_text()
    {
        var result = await Scenario(x =>
        {
            x.Post.Text("Hello, Wolverine").ToUrl("/raw/text");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 16 characters: Hello, Wolverine");
    }
    #endregion

    [Fact]
    public async Task bind_the_body_as_text_honours_the_request_charset()
    {
        var text = "Grüße";
        var bytes = Encoding.Latin1.GetBytes(text);

        var result = await Scenario(x =>
        {
            x.Post.ByteArray(bytes).ToUrl("/raw/text");
            x.WithRequestHeader("Content-Type", "text/plain; charset=iso-8859-1");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 5 characters: Grüße");
    }

    [Fact]
    public async Task bind_the_body_as_text_whatever_the_content_type()
    {
        // No Accepts metadata without [Consumes] / [AcceptsContentType], so routing lets JSON through too
        var result = await Scenario(x =>
        {
            x.Post.ByteArray(Encoding.UTF8.GetBytes("""{"name":"x"}""")).ToUrl("/raw/text");
            x.WithRequestHeader("Content-Type", "application/json");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 12 characters: {\"name\":\"x\"}");
    }

    [Fact]
    public async Task bind_the_body_as_bytes()
    {
        var bytes = Enumerable.Range(0, 300).Select(x => (byte)x).ToArray();

        var result = await Scenario(x =>
        {
            x.Post.ByteArray(bytes).ToUrl("/raw/bytes");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 300 bytes");
    }

    [Fact]
    public async Task bind_the_body_as_read_only_memory()
    {
        var result = await Scenario(x =>
        {
            x.Post.ByteArray(new byte[42]).ToUrl("/raw/memory");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 42 bytes");
    }

    [Fact]
    public async Task an_empty_body_binds_an_empty_value()
    {
        var result = await Scenario(x =>
        {
            x.Post.ByteArray([]).ToUrl("/raw/bytes");
        });

        (await result.ReadAsTextAsync()).ShouldBe("received 0 bytes");
    }

    [Fact]
    public async Task bind_the_body_as_a_stream_with_from_body()
    {
        var result = await Scenario(x =>
        {
            x.Put.ByteArray(new byte[20_000]).ToUrl("/raw/stream");
        });

        (await result.ReadAsTextAsync()).ShouldBe("streamed 20000 bytes");
    }

    [Fact]
    public async Task bind_the_body_as_a_pipe_reader()
    {
        var result = await Scenario(x =>
        {
            x.Put.ByteArray(new byte[1234]).ToUrl("/raw/pipe");
        });

        (await result.ReadAsTextAsync()).ShouldBe("piped 1234 bytes");
    }

    [Fact]
    public async Task a_declared_content_type_is_honoured()
    {
        var result = await Scenario(x =>
        {
            x.Post.Text("a,b\nc,d\ne,f\n").ToUrl("/raw/csv");
            x.WithRequestHeader("Content-Type", "text/csv");
        });

        (await result.ReadAsTextAsync()).ShouldBe("3 rows");
    }

    [Fact]
    public async Task a_declared_content_type_refuses_anything_else()
    {
        await Scenario(x =>
        {
            x.Post.Text("a,b").ToUrl("/raw/csv");
            x.StatusCodeShouldBe(415);
        });
    }

    #region sample_testing_a_signed_webhook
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
    #endregion

    [Fact]
    public async Task signed_webhook_refuses_a_bad_signature()
    {
        await Scenario(x =>
        {
            x.Post.Json(new GitHookPayload("opened", 1)).ToUrl("/raw/webhook");
            x.WithRequestHeader("X-Hub-Signature-256", "sha256=00");
            x.StatusCodeShouldBe(401);
        });
    }

    [Fact]
    public async Task the_raw_body_is_read_before_the_json_body_whatever_the_parameter_order()
    {
        var json = """{"action":"closed","number":2}""";
        var result = await Scenario(x =>
        {
            x.Post.ByteArray(Encoding.UTF8.GetBytes(json)).ToUrl("/raw/json-first");
            x.WithRequestHeader("Content-Type", "application/json");
        });

        (await result.ReadAsTextAsync()).ShouldBe($"closed:{json.Length}");
    }

    [Fact]
    public async Task from_body_on_a_string_keeps_its_old_meaning()
    {
        // [FromBody] string has always bound from the query string by its name, and still does. [RawBody] is
        // the way to read the body as text
        var result = await Scenario(x =>
        {
            x.Post.Text("ignored").ToUrl("/raw/from-body-string").QueryString("value", "from-query");
        });

        (await result.ReadAsTextAsync()).ShouldBe("from-query");
    }

    [Fact]
    public void openapi_describes_a_text_body_as_text_plain()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/raw/text");

        operation.RequestBody.ShouldNotBeNull();
        operation.RequestBody.Content!.Keys.ShouldBe(["text/plain"]);
        operation.RequestBody.Content["text/plain"].Schema!.Type.ShouldBe(Microsoft.OpenApi.JsonSchemaType.String);
    }

    [Fact]
    public void openapi_describes_a_binary_body_as_octet_stream()
    {
        foreach (var (method, path) in new[]
                 {
                     (OperationType.Post, "/raw/bytes"), (OperationType.Post, "/raw/memory"),
                     (OperationType.Put, "/raw/stream"), (OperationType.Put, "/raw/pipe")
                 })
        {
            var (_, operation) = FindOpenApiDocument(method, path);

            operation.RequestBody.ShouldNotBeNull();
            operation.RequestBody.Content!.Keys.ShouldBe(["application/octet-stream"], path);
            operation.RequestBody.Content["application/octet-stream"].Schema!.Format.ShouldBe("binary", path);
        }
    }

    [Fact]
    public void openapi_uses_the_declared_content_type()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/raw/csv");

        operation.RequestBody!.Content!.Keys.ShouldBe(["text/csv"]);
    }

    [Fact]
    public void openapi_describes_the_json_model_beside_a_raw_body()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/raw/webhook");

        operation.RequestBody!.Content!.Keys.ShouldBe(["application/json"]);
    }
}

// The failure modes refuse the endpoint while the host maps it, before any request could reach it. These
// intentionally invalid endpoints carry [WolverineIgnore] so no other host discovers them; each test starts an
// Alba host that names its one endpoint type explicitly, which maps it in spite of [WolverineIgnore].
public class raw_request_body_guards_6274
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(raw_request_body_guards_6274).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The [WolverineIgnore] endpoint under test", t => t == endpointType);
            })));
    }

    private static async Task<InvalidHttpBindingException> startupFailureFor(Type endpointType)
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await startHostAsync(endpointType);
        });

        return findGuardFailure(ex) ?? throw new ShouldAssertException(
            $"Expected an InvalidHttpBindingException from the raw body guard, but got {ex}");
    }

    private static InvalidHttpBindingException? findGuardFailure(Exception? ex)
    {
        while (ex != null)
        {
            if (ex is InvalidHttpBindingException invalid) return invalid;
            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (findGuardFailure(inner) is { } found) return found;
                }
            }

            ex = ex.InnerException;
        }

        return null;
    }

    [Fact]
    public async Task an_explicitly_named_valid_endpoint_maps_and_answers()
    {
        // The control: a failure in the tests below comes from the guard, not from discovery
        await using var host = await startHostAsync(typeof(RawGuardControlEndpoint));
        await host.Scenario(x =>
        {
            x.Post.Text("hello").ToUrl("/raw-guard/control");
            x.ContentShouldBe("hello");
        });
    }

    [Fact]
    public async Task a_stream_beside_a_json_body_is_refused()
    {
        var ex = await startupFailureFor(typeof(RawStreamAndJsonEndpoint));
        ex.Message.ShouldContain("can only be read once");
    }

    [Fact]
    public async Task a_raw_body_on_a_get_is_refused()
    {
        var ex = await startupFailureFor(typeof(RawBodyOnGetEndpoint));
        ex.Message.ShouldContain("carries no body");
    }

    [Fact]
    public async Task an_unsupported_raw_body_type_is_refused()
    {
        var ex = await startupFailureFor(typeof(RawBodyOfWrongTypeEndpoint));
        ex.Message.ShouldContain("cannot hold a raw request body");
    }

    [Fact]
    public async Task a_raw_body_beside_a_form_is_refused()
    {
        var ex = await startupFailureFor(typeof(RawBodyAndFormEndpoint));
        ex.Message.ShouldContain("a form binding");
    }
}

[WolverineIgnore]
public static class RawGuardControlEndpoint
{
    [WolverinePost("/raw-guard/control")]
    public static string Post([RawBody] string body) => body;
}

public record RawGuardPayload(string Name);

[WolverineIgnore]
public static class RawStreamAndJsonEndpoint
{
    [WolverinePost("/raw-guard/stream-and-json")]
    public static string Post([RawBody] Stream body, RawGuardPayload payload) => payload.Name;
}

[WolverineIgnore]
public static class RawBodyOnGetEndpoint
{
    [WolverineGet("/raw-guard/get")]
    public static string Get([RawBody] string body) => body;
}

[WolverineIgnore]
public static class RawBodyOfWrongTypeEndpoint
{
    [WolverinePost("/raw-guard/wrong-type")]
    public static string Post([RawBody] int body) => body.ToString();
}

[WolverineIgnore]
public static class RawBodyAndFormEndpoint
{
    [WolverinePost("/raw-guard/form")]
    public static string Post([RawBody] byte[] body, [FromForm] string name) => name;
}
