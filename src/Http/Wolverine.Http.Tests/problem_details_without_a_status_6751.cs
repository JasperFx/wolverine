using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6751. A ProblemDetails without a Status returned from a Validate (or Before / Load) method answered ASP.NET
///     Core's default of 500, where the docs and the generated OpenAPI document said 400.
/// </summary>
public class problem_details_without_a_status_6751 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(problem_details_without_a_status_6751).Assembly);
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.WithCondition("Not a GH-6751 endpoint",
                type => !type.Name.StartsWith("ProblemStatus6751")))));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    private async Task<ProblemDetails> postAsync(string url, ProblemStatus6751Command command, int expectedStatus)
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(command).ToUrl(url);
            x.StatusCodeShouldBe(expectedStatus);
            x.ContentTypeShouldBe("application/problem+json");
        });

        return (await result.ReadAsJsonAsync<ProblemDetails>())!;
    }

    [Fact]
    public async Task a_problem_without_a_status_from_validate_is_a_400()
    {
        var problem = await postAsync("/gh-6751/validate", new ProblemStatus6751Command(true), 400);

        problem.Status.ShouldBe(400);
        problem.Detail.ShouldBe("Incident is already closed");
    }

    [Fact]
    public async Task no_problem_goes_on_to_the_endpoint()
    {
        await _host.Scenario(x =>
        {
            x.Post.Json(new ProblemStatus6751Command(false)).ToUrl("/gh-6751/validate");
            x.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task a_problem_with_its_own_status_keeps_it()
    {
        var problem = await postAsync("/gh-6751/explicit", new ProblemStatus6751Command(true), 418);
        problem.Status.ShouldBe(418);
    }

    [Fact]
    public async Task a_problem_without_a_status_from_a_method_that_declares_one_uses_the_declared_status()
    {
        var problem = await postAsync("/gh-6751/declared", new ProblemStatus6751Command(true), 409);
        problem.Status.ShouldBe(409);
    }

    [Fact]
    public async Task a_problem_without_a_status_from_a_before_method_is_a_400()
    {
        var problem = await postAsync("/gh-6751/before", new ProblemStatus6751Command(true), 400);
        problem.Status.ShouldBe(400);
    }

    [Fact]
    public async Task a_problem_without_a_status_from_on_exception_is_still_a_500()
    {
        var problem = await postAsync("/gh-6751/on-exception", new ProblemStatus6751Command(true), 500);
        problem.Detail.ShouldBe("It failed");
    }

    [Theory]
    [InlineData("/gh-6751/validate", 400)]
    [InlineData("/gh-6751/declared", 409)]
    public void the_open_api_metadata_describes_the_status_that_is_written(string route, int status)
    {
        var endpoint = _host.Services.GetServices<EndpointDataSource>()
            .SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == route);

        // [ProducesResponseType] on the method lands as the attribute itself, Wolverine's own default as
        // IProducesResponseTypeMetadata
        var described = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(x => (x.StatusCode, x.Type))
            .Concat(endpoint.Metadata.OfType<IApiResponseMetadataProvider>().Select(x => (x.StatusCode, x.Type)));

        described.ShouldContain((status, typeof(ProblemDetails)));
    }
}

public record ProblemStatus6751Command(bool Closed);

public class ProblemStatus6751Failure() : Exception("It failed");

#region sample_problem_details_from_validate_without_a_status

public static class ProblemStatus6751ValidateEndpoint
{
    // No Status: Wolverine answers 400, as the OpenAPI document says
    public static ProblemDetails Validate(ProblemStatus6751Command command)
        => command.Closed
            ? new ProblemDetails { Detail = "Incident is already closed" }
            : WolverineContinue.NoProblems;

    [WolverinePost("/gh-6751/validate")]
    public static void Post(ProblemStatus6751Command command)
    {
    }
}

public static class ProblemStatus6751DeclaredEndpoint
{
    // No Status, but the method declares its problem as a 409, so that is what is written
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public static ProblemDetails Validate(ProblemStatus6751Command command)
        => command.Closed
            ? new ProblemDetails { Detail = "Incident is already closed" }
            : WolverineContinue.NoProblems;

    [WolverinePost("/gh-6751/declared")]
    public static void Post(ProblemStatus6751Command command)
    {
    }
}

#endregion

public static class ProblemStatus6751ExplicitEndpoint
{
    public static ProblemDetails Validate(ProblemStatus6751Command command)
        => command.Closed
            ? new ProblemDetails { Detail = "I'm a teapot", Status = 418 }
            : WolverineContinue.NoProblems;

    [WolverinePost("/gh-6751/explicit")]
    public static void Post(ProblemStatus6751Command command)
    {
    }
}

public static class ProblemStatus6751BeforeEndpoint
{
    public static ProblemDetails Before(ProblemStatus6751Command command)
        => command.Closed
            ? new ProblemDetails { Detail = "Closed" }
            : WolverineContinue.NoProblems;

    [WolverinePost("/gh-6751/before")]
    public static void Post(ProblemStatus6751Command command)
    {
    }
}

public static class ProblemStatus6751OnExceptionEndpoint
{
    public static ProblemDetails OnException(ProblemStatus6751Failure failure)
        => new() { Detail = failure.Message };

    [WolverinePost("/gh-6751/on-exception")]
    public static void Post(ProblemStatus6751Command command) => throw new ProblemStatus6751Failure();
}
