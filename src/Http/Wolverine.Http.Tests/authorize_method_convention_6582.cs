using System.Security.Claims;
using Alba;
using JasperFx.CodeGeneration.Frames;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Shouldly;
using WolverineWebApi.AuthorizeConvention;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6582: Authorize / AuthorizeAsync are the Before / Validate convention under another name. No automatic 403, no
// extra OpenAPI responses: whatever the method returns is what happens, and the description is the same whichever
// name the endpoint uses.
public class authorize_method_convention_6582(AppFixture fixture) : IntegrationContext(fixture)
{
    public static TheoryData<string> CheckedRoutes =>
    [
        "/authorize-convention/before",
        "/authorize-convention/validate",
        "/authorize-convention/authorize",
        "/authorize-convention/authorize-async"
    ];

    [Theory]
    [MemberData(nameof(CheckedRoutes))]
    public async Task an_allowed_caller_gets_the_resource(string route)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url(route);
            x.ConfigureHttpContext(asAuditor);
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsJsonAsync<ApprovedReport>())!.Title.ShouldBe("Quarterly");
    }

    [Theory]
    [MemberData(nameof(CheckedRoutes))]
    public async Task a_refused_caller_gets_the_problem_the_method_returned(string route)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url(route);
            x.StatusCodeShouldBe(403);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Detail.ShouldBe("Only an auditor may read this report");
    }

    [Fact]
    public async Task authorize_returning_messages_is_a_400_as_validate_is()
    {
        foreach (var route in new[] { "/authorize-convention/validate-messages", "/authorize-convention/authorize-messages" })
        {
            await Scenario(x =>
            {
                x.Get.Url(route);
                x.StatusCodeShouldBe(400);
            });

            await Scenario(x =>
            {
                x.Get.Url(route);
            x.ConfigureHttpContext(asAuditor);
                x.StatusCodeShouldBeOk();
            });
        }
    }

    [Fact]
    public void the_authorize_method_is_woven_in_as_middleware()
    {
        var chain = HttpChains.ChainFor("GET", "/authorize-convention/authorize")!;
        chain.Middleware.OfType<MethodCall>().ShouldContain(x => x.Method.Name == "Authorize");

        var asyncChain = HttpChains.ChainFor("GET", "/authorize-convention/authorize-async")!;
        asyncChain.Middleware.OfType<MethodCall>().ShouldContain(x => x.Method.Name == "AuthorizeAsync");
    }

    [Fact]
    public void the_endpoint_metadata_is_identical_whichever_name_is_used()
    {
        var expected = describeMetadata("/authorize-convention/before");

        // Before advertises the ProblemDetails its return value can produce, and nothing invented for authorization
        expected.ShouldContain("400 ProblemDetails application/problem+json");
        expected.ShouldNotContain(x => x.StartsWith("401") || x.StartsWith("403"));

        describeMetadata("/authorize-convention/validate").ShouldBe(expected);
        describeMetadata("/authorize-convention/authorize").ShouldBe(expected);
        describeMetadata("/authorize-convention/authorize-async").ShouldBe(expected);

        describeMetadata("/authorize-convention/authorize-messages")
            .ShouldBe(describeMetadata("/authorize-convention/validate-messages"));
    }

    [Fact]
    public void the_openapi_document_is_identical_whichever_name_is_used()
    {
        var expected = describeOperation("/authorize-convention/before");
        expected.ShouldContain(x => x.StartsWith("400"));
        expected.ShouldContain(x => x.StartsWith("200"));

        describeOperation("/authorize-convention/validate").ShouldBe(expected);
        describeOperation("/authorize-convention/authorize").ShouldBe(expected);
        describeOperation("/authorize-convention/authorize-async").ShouldBe(expected);

        describeOperation("/authorize-convention/authorize-messages")
            .ShouldBe(describeOperation("/authorize-convention/validate-messages"));
    }

    private static void asAuditor(Microsoft.AspNetCore.Http.HttpContext context)
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "auditor")], "test"));
    }

    private string[] describeMetadata(string route)
    {
        return EndpointFor(route).Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => $"{x.StatusCode} {x.Type?.Name} {string.Join(",", x.ContentTypes)}".Trim())
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
    }

    private string[] describeOperation(string route)
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Get, route);

        var responses = operation.Responses!.Select(r =>
            // Content is a dictionary of OpenApiMediaType on Microsoft.OpenApi 2.x (net10.0) and of IOpenApiMediaType on
            // 3.x (net11.0), so read it without naming either
            $"{r.Key}: " + string.Join(";", (r.Value.Content?.Select(c => (c.Key, c.Value.Schema)) ?? [])
                .OrderBy(c => c.Key)
                .Select(c => $"{c.Key}={schemaName(c.Schema)}")));

        var parameters = (operation.Parameters ?? []).Select(p => $"param {p.In} {p.Name} {p.Required}");

        return responses.Concat(parameters).OrderBy(x => x).ToArray();
    }

    private static string schemaName(IOpenApiSchema? schema) => schema switch
    {
        null => "none",
        OpenApiSchemaReference reference => reference.Reference.Id ?? "ref",
        _ => schema.Type?.ToString() ?? "inline"
    };
}
