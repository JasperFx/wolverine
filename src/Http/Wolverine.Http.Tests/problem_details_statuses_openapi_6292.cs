using Alba;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Shouldly;
using WolverineWebApi;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6292: a ProblemDetails from a Validate or Before method was always described as a 400, whatever status it
// answered, so a generated client threw away the problem body of a 422 from ApplyToOrProblem(). Every status below is
// one the endpoint really answers with a problem body, asserted in the generated OpenAPI document as well as in the
// endpoint metadata that feeds it.
public class problem_details_statuses_openapi_6292 : IntegrationContext
{
    private const string ProblemJson = "application/problem+json";

    public problem_details_statuses_openapi_6292(AppFixture fixture) : base(fixture)
    {
    }

    private IProducesResponseTypeMetadata[] producesFor(string route)
        => EndpointFor(route).Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().ToArray();

    private void documentsAProblem(OperationType method, string route, string status)
    {
        var (_, operation) = FindOpenApiDocument(method, route);

        operation.Responses!.ContainsKey(status)
            .ShouldBeTrue($"{method} {route} answers {status}, so the OpenAPI document must say so");

        (operation.Responses![status].Content?.ContainsKey(ProblemJson) ?? false)
            .ShouldBeTrue($"the {status} of {method} {route} carries a problem body, so the document must say so");
    }

    [Fact]
    public void a_merge_patch_with_apply_to_or_problem_declares_the_422()
    {
        producesFor("/contacts/{id}")
            .ShouldContain(x => x.StatusCode == 422 && x.Type == typeof(ProblemDetails) && x.ContentTypes.Contains(ProblemJson));

        documentsAProblem(OperationType.Patch, "/contacts/{id}", "422");
    }

    [Fact]
    public void a_json_patch_with_apply_to_or_problem_declares_the_422()
    {
        producesFor("/contacts/{id}/json-patch")
            .ShouldContain(x => x.StatusCode == 422 && x.Type == typeof(ProblemDetails));

        documentsAProblem(OperationType.Patch, "/contacts/{id}/json-patch", "422");
    }

    [Theory]
    [InlineData("/contacts/{id}")]
    [InlineData("/contacts/{id}/json-patch")]
    public void a_patch_keeps_the_400_it_already_declared(string route)
    {
        // Nothing an existing endpoint declared goes away
        documentsAProblem(OperationType.Patch, route, "400");
    }

    [Fact]
    public void a_conditional_patch_still_declares_the_412_problem()
    {
        documentsAProblem(OperationType.Patch, "/contacts/{id}", "412");
    }

    [Fact]
    public void a_validate_method_returning_problem_details_is_a_400_by_default()
    {
        var produces = producesFor("/problems");
        produces.ShouldContain(x => x.StatusCode == 400 && x.Type == typeof(ProblemDetails));

        // GH-6619: the one 422 is what an unreadable JSON body answers. The Validate method's problem is not it
        produces.Count(x => x.StatusCode == 422).ShouldBe(1);
        produces.Single(x => x.StatusCode == 422).ShouldBeOfType<ProducesProblemDetailsResponseTypeMetadata>();

        documentsAProblem(OperationType.Post, "/problems", "400");
    }

    [Fact]
    public void a_validate_method_with_its_own_status_declares_that_status_in_place_of_the_400()
    {
        documentsAProblem(OperationType.Post, "/problems/declared-status", "409");

        // GH-6619: an unreadable JSON body answers 422 now, so nothing on this endpoint answers 400. The Validate
        // method adds no default 400
        var produces = producesFor("/problems/declared-status");
        produces.ShouldNotContain(x => x.StatusCode == 400);
        produces.Single(x => x.StatusCode == 422).ShouldBeOfType<ProducesProblemDetailsResponseTypeMetadata>();

        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/problems/declared-status");
        operation.Responses!.ContainsKey("400").ShouldBeFalse();
    }

    [Fact]
    public void response_metadata_on_a_before_method_is_part_of_the_endpoint()
    {
        // GH-6619: an unreadable JSON body answers 422, and the Before method adds no 400
        producesFor("/problems/declared-status/before").ShouldNotContain(x => x.StatusCode == 400);

        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/problems/declared-status/before");
        operation.Responses!.ContainsKey("403").ShouldBeTrue();
    }

    [Fact]
    public async Task the_declared_status_is_the_one_the_endpoint_answers()
    {
        await Scenario(x =>
        {
            x.Post.Json(new ReserveSeat(101)).ToUrl("/problems/declared-status");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe(ProblemJson);
        });
    }

    [Fact]
    public void conditional_writes_declare_the_412_and_428_problems()
    {
        documentsAProblem(OperationType.Put, "/conditional/notes/{id}/strict", "412");
        documentsAProblem(OperationType.Put, "/conditional/notes/{id}/strict", "428");
    }

    [Fact]
    public void the_404_problem_option_declares_a_404_problem()
    {
        documentsAProblem(OperationType.Get, "/missing/problem/widget/{id}", "404");
    }
}
