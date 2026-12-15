#if NET11_0_OR_GREATER
using Alba;
using JasperFx.CodeGeneration;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Resources;

namespace Wolverine.Http.Compat.Tests;

/// <summary>GH-6266: a C# union as the response of an endpoint, each case its own kind of HTTP response</summary>
public class union_responses : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await CompatHost.For(
        configureServices: services => services.AddOpenApi(),
        configureApp: app => app.MapOpenApi(),
        configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private int[] statusCodes(string route) => _host.Chain(route).Endpoint!.Metadata
        .OfType<IProducesResponseTypeMetadata>().Select(x => x.StatusCode).Distinct().OrderBy(x => x).ToArray();

    [Theory]
    [InlineData("/union/ship")]
    [InlineData("/union/ship-async")]
    [InlineData("/union/ship-invoke")]
    public async Task plain_cases_use_the_status_code_declared_on_the_case_type(string route)
    {
        var shipped = await _host.Scenario(x => x.Get.Url(route + "/shipped"));
        (await shipped.ReadAsJsonAsync<Shipped>())!.OrderId.ShouldBe("abc");

        var missing = await _host.Scenario(x =>
        {
            x.Get.Url(route + "/missing");
            x.StatusCodeShouldBe(404);
        });
        (await missing.ReadAsJsonAsync<OrderMissing>())!.Message.ShouldBe("No order abc");

        var conflict = await _host.Scenario(x =>
        {
            x.Get.Url(route + "/conflict");
            x.StatusCodeShouldBe(409);
        });
        (await conflict.ReadAsJsonAsync<AlreadyShipped>())!.OrderId.ShouldBe("abc");
    }

    [Fact]
    public async Task a_default_union_is_a_missing_response()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/union/ship/nothing");
            x.StatusCodeShouldBe(404);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task result_cases_write_themselves()
    {
        var found = await _host.Scenario(x => x.Get.Url("/union/lookup/true"));
        (await found.ReadAsJsonAsync<CompatDto>())!.Name.ShouldBe("found");

        var missing = await _host.Scenario(x =>
        {
            x.Get.Url("/union/lookup/false");
            x.StatusCodeShouldBe(404);
        });
        (await missing.ReadAsTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_http_aware_case_is_applied_and_a_problem_details_case_is_a_problem()
    {
        var created = await _host.Scenario(x =>
        {
            x.Post.Url("/union/create/true");
            x.StatusCodeShouldBe(201);
            x.Header("Location").SingleValueShouldEqual("/union/things/1");
        });
        (await created.ReadAsJsonAsync<CreationResponse<CompatDto>>())!.Value.Name.ShouldBe("made");

        await _host.Scenario(x =>
        {
            x.Post.Url("/union/create/false");
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Fact]
    public async Task a_union_of_plain_types_is_still_just_json()
    {
        var first = await _host.Scenario(x => x.Get.Url("/union/plain/true"));
        (await first.ReadAsJsonAsync<CompatDto>())!.Name.ShouldBe("plain");

        var second = await _host.Scenario(x => x.Get.Url("/union/plain/false"));
        (await second.ReadAsJsonAsync<Shipped>())!.OrderId.ShouldBe("abc");
    }

    [Fact]
    public void every_case_is_a_documented_response()
    {
        statusCodes("/union/ship/{kind}").ShouldBe([200, 404, 409]);
        statusCodes("/union/lookup/{found}").ShouldBe([200, 404]);
        // GH-6402. No case of CreateOutcome is a 404, so the 404 that default(CreateOutcome) is answered with is listed
        statusCodes("/union/create/{ok}").ShouldBe([201, 400, 404]);

        _host.Chain("/union/ship/{kind}").Endpoint!.Metadata.OfType<IProducesResponseTypeMetadata>()
            .Single(x => x.StatusCode == 409).Type.ShouldBe(typeof(AlreadyShipped));
    }

    [Fact]
    public async Task a_derived_case_is_not_swallowed_by_its_base_case()
    {
        var held = await _host.Scenario(x =>
        {
            x.Get.Url("/union/claim/held");
            x.StatusCodeShouldBe(409);
        });
        (await held.ReadAsJsonAsync<HeldRefusal>())!.HeldBy.ShouldBe("Lando");

        await _host.Scenario(x =>
        {
            x.Get.Url("/union/claim/refused");
            x.StatusCodeShouldBe(400);
        });

        await _host.Scenario(x => x.Get.Url("/union/claim/shipped"));
    }

    [Fact]
    public async Task an_int_case_is_a_status_code_and_a_string_case_is_text()
    {
        var gone = await _host.Scenario(x =>
        {
            x.Delete.Url("/union/remove/gone");
            x.StatusCodeShouldBe(204);
        });
        (await gone.ReadAsTextAsync()).ShouldBeEmpty();

        var text = await _host.Scenario(x =>
        {
            x.Delete.Url("/union/remove/text");
            x.ContentTypeShouldBe("text/plain");
        });
        (await text.ReadAsTextAsync()).ShouldBe("removed");

        await _host.Scenario(x =>
        {
            x.Delete.Url("/union/remove/missing");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_union_that_is_itself_a_result_writes_itself()
    {
        var found = await _host.Scenario(x => x.Get.Url("/union/self-writing/true"));
        (await found.ReadAsJsonAsync<CompatDto>())!.Name.ShouldBe("found");

        await _host.Scenario(x =>
        {
            x.Get.Url("/union/self-writing/false");
            x.StatusCodeShouldBe(404);
        });

        UnionResponse.TryRead(typeof(SelfWritingOutcome), out _).ShouldBeFalse();
    }

    [Fact]
    public async Task every_case_is_a_response_in_the_openapi_document()
    {
        using var document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));
        var responses = document.RootElement.GetProperty("paths").GetProperty("/union/ship/{kind}")
            .GetProperty("get").GetProperty("responses");

        responses.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ShouldBe(["200", "404", "409"]);

        responses.GetProperty("409").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetRawText().ShouldContain(nameof(AlreadyShipped));
    }

    [Fact]
    public void cases_are_read_most_derived_first()
    {
        UnionResponse.TryRead(typeof(ClaimOutcome), out var cases).ShouldBeTrue();

        var types = cases.Select(x => x.CaseType).ToList();
        types.IndexOf(typeof(HeldRefusal)).ShouldBeLessThan(types.IndexOf(typeof(Refusal)));
    }

    [Fact]
    public void a_union_of_plain_types_is_not_read_as_http_responses()
    {
        UnionResponse.TryRead(typeof(PlainOutcome), out _).ShouldBeFalse();
        UnionResponse.TryRead(typeof(CompatDto), out _).ShouldBeFalse();
    }

    [Fact]
    public void two_plain_cases_with_one_status_code_are_refused_with_swashbuckle()
    {
        // GH-6406. Allowed, and described as oneOf, unless Swashbuckle or NSwag is registered
        UnionResponse.TryRead(typeof(TwoCasesWithOneStatusCode), out _).ShouldBeTrue();

        var ex = Should.Throw<InvalidUnionResponseException>(() =>
            UnionResponse.TryRead(typeof(TwoCasesWithOneStatusCode), "Swashbuckle", out _));

        ex.Message.ShouldContain(nameof(Shipped));
        ex.Message.ShouldContain(nameof(CompatDto));
        ex.Message.ShouldContain("200");
    }

    [Fact]
    public void a_case_that_is_itself_a_union_is_refused()
    {
        Should.Throw<InvalidUnionResponseException>(() => UnionResponse.TryRead(typeof(NestedOutcome), out _))
            .Message.ShouldContain(nameof(ShipOutcome));
    }

    [Fact]
    public void a_union_response_is_refused_with_newtonsoft()
    {
        var policy = new UnionResponseWriterPolicy { UsesNewtonsoft = true };
        var chain = _host.Chain("/union/ship/{kind}");

        Should.Throw<InvalidUnionResponseException>(() => policy.TryApply(chain))
            .Message.ShouldContain("System.Text.Json");
    }

    [Fact]
    public void a_union_response_is_refused_with_deduplicated_with_response()
    {
        var chain = HttpChain.ChainFor(typeof(DeduplicatedUnionEndpoint), nameof(DeduplicatedUnionEndpoint.Post));

        Should.Throw<InvalidHttpDeduplicationException>(() => chain.DetermineFrames(new GenerationRules()).ToList())
            .Message.ShouldContain("[DeduplicatedWithResponse]");
    }

    [Fact]
    public void the_generated_code_switches_over_the_cases()
    {
        var code = _host.Chain("/union/ship/{kind}").SourceCode!;
        code.ShouldContain("case Wolverine.Http.Compat.Tests.OrderMissing");
        code.ShouldContain("StatusCode = 409");
    }
}
#endif
