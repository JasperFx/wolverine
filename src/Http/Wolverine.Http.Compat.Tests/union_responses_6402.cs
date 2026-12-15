#if NET11_0_OR_GREATER
using Alba;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Resources;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6402: default(TUnion) is answered with the endpoint's missing-body status, so the metadata lists it; and
///     several bodies on one status code are one case of a polymorphic type
/// </summary>
public class union_responses_6402 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await CompatHost.For(
        configureServices: services => services.AddOpenApi(),
        configureApp: app => app.MapOpenApi(),
        configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private IProducesResponseTypeMetadata[] responses(string route) => _host.Chain(route).Endpoint!.Metadata
        .OfType<IProducesResponseTypeMetadata>().ToArray();

    private async Task<JsonElement> openApiResponses(string route, string verb)
    {
        using var document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));
        return document.RootElement.GetProperty("paths").GetProperty(route).GetProperty(verb)
            .GetProperty("responses").Clone();
    }

    [Fact]
    public async Task a_default_union_is_answered_with_a_404()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/union/review/nothing");
            x.StatusCodeShouldBe(404);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public void the_404_for_a_default_union_is_in_the_metadata()
    {
        responses("/union/review/{kind}").Select(x => x.StatusCode).Distinct().Order().ShouldBe([200, 400, 404]);

        var missing = responses("/union/review/{kind}").Single(x => x.StatusCode == 404);
        missing.Type.ShouldBe(typeof(void));
        missing.ContentTypes.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_404_for_a_default_union_is_in_the_openapi_document()
    {
        var responses = await openApiResponses("/union/review/{kind}", "get");

        responses.EnumerateObject().Select(x => x.Name).Order().ShouldBe(["200", "400", "404"]);
        responses.GetProperty("404").TryGetProperty("content", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task a_default_union_on_an_endpoint_that_answers_204_lists_the_204()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/union/review-or-nothing/nothing");
            x.StatusCodeShouldBe(204);
        });

        responses("/union/review-or-nothing/{kind}").Select(x => x.StatusCode).Distinct().Order()
            .ShouldBe([200, 204, 400]);
    }

    [Fact]
    public void a_case_that_declares_the_404_is_not_shadowed()
    {
        // OrderMissing is the 404 of ShipOutcome, so default(ShipOutcome) adds nothing of its own
        responses("/union/ship/{kind}").Where(x => x.StatusCode == 404).ShouldHaveSingleItem()
            .Type.ShouldBe(typeof(OrderMissing));

        // NotFound describes its own 404
        responses("/union/lookup/{found}").Where(x => x.StatusCode == 404).ShouldAllBe(x => x.Type == typeof(void));
        responses("/union/lookup/{found}").ShouldNotContain(x => x is EmptyResponseMetadata);
    }

    [Fact]
    public async Task several_bodies_for_one_status_code_are_one_polymorphic_case()
    {
        var held = await _host.Scenario(x =>
        {
            x.Post.Url("/union/attempt-claim/held");
            x.StatusCodeShouldBe(409);
        });

        using (var body = JsonDocument.Parse(await held.ReadAsTextAsync()))
        {
            body.RootElement.EnumerateObject().Select(x => x.Name).ShouldBe(["$type", "heldBy", "heldUntil"]);
            body.RootElement.GetProperty("$type").GetString().ShouldBe("held");
            body.RootElement.GetProperty("heldBy").GetString().ShouldBe("Lando");
        }

        var invalid = await _host.Scenario(x =>
        {
            x.Post.Url("/union/attempt-claim/invalid");
            x.StatusCodeShouldBe(409);
        });

        using (var body = JsonDocument.Parse(await invalid.ReadAsTextAsync()))
        {
            body.RootElement.EnumerateObject().Select(x => x.Name).ShouldBe(["$type", "errors"]);
            body.RootElement.GetProperty("$type").GetString().ShouldBe("invalid");
        }

        var granted = await _host.Scenario(x => x.Post.Url("/union/attempt-claim/granted"));
        (await granted.ReadAsJsonAsync<ClaimGranted>())!.ClaimId.ShouldBe("claim-1");
    }

    [Fact]
    public async Task a_polymorphic_case_is_described_as_each_of_its_shapes()
    {
        using var document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));
        var schema = document.RootElement.GetProperty("paths").GetProperty("/union/attempt-claim/{kind}")
            .GetProperty("post").GetProperty("responses").GetProperty("409").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        // The 409 is the base type, and the base type's schema is a choice between its shapes
        var reference = schema.GetProperty("$ref").GetString()!;
        reference.ShouldEndWith(nameof(ClaimConflict));

        var conflict = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty(nameof(ClaimConflict));

        var shapes = conflict.GetProperty("anyOf").EnumerateArray()
            .Select(x => x.GetProperty("$ref").GetString()!).ToArray();
        shapes.ShouldContain(x => x.EndsWith(nameof(ClaimHeld)));
        shapes.ShouldContain(x => x.EndsWith(nameof(ClaimInvalid)));

        conflict.GetProperty("discriminator").GetProperty("propertyName").GetString().ShouldBe("$type");
    }

    [Fact]
    public void two_plain_cases_with_one_status_code_are_refused_with_the_way_out()
    {
        var ex = Should.Throw<InvalidUnionResponseException>(() =>
            UnionResponse.TryRead(typeof(TwoCasesWithOneStatusCode), "Swashbuckle", out _));

        // GH-6406. Only while Swashbuckle or NSwag is registered
        ex.Message.ShouldContain("[JsonDerivedType]");
        ex.Message.ShouldContain("cannot describe several bodies for one status code");
    }
}
#endif
