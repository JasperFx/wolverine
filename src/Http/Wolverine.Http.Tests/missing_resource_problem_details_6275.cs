using System.ComponentModel.DataAnnotations;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine.Attributes;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

// GH-6275: a ProblemDetails body with the 404 for a missing resource, on every declarative loading path. Opt-in: the
// endpoints without [ProblemDetailsIfMissing] keep their empty 404.
public class missing_resource_problem_details_6275 : IntegrationContext
{
    public missing_resource_problem_details_6275(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<ProblemDetails> problemFrom(string url)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url(url);
            x.StatusCodeShouldBe(404);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(404);
        return problem;
    }

    [Fact]
    public async Task a_null_response_body()
    {
        var problem = await problemFrom("/missing/problem/widget/3");
        problem.Detail.ShouldBe("Required MissingWidget was not found");
    }

    [Fact]
    public async Task a_null_string_response()
    {
        var problem = await problemFrom("/missing/problem/text");
        problem.Detail.ShouldBe("Required string was not found");
    }

    [Fact]
    public async Task an_entity_load_that_finds_nothing_names_the_identity()
    {
        var id = Guid.NewGuid().ToString();
        var problem = await problemFrom("/missing/problem/todo/" + id);
        problem.Detail.ShouldBe($"Unknown Todo2 with identity {id}");
    }

    [Fact]
    public async Task an_aggregate_that_does_not_exist()
    {
        var id = Guid.NewGuid();
        var problem = await problemFrom("/missing/problem/order/" + id);
        problem.Detail.ShouldBe($"Unknown Order with identity {id}");
    }

    [Fact]
    public async Task a_required_parameter_that_is_null()
    {
        var problem = await problemFrom("/missing/problem/required/5");
        problem.Detail.ShouldBe("Required MissingWidget was not found");
    }

    [Fact]
    public async Task not_found_if_missing_opts_one_endpoint_back_out()
    {
        await Scenario(x =>
        {
            x.Get.Url("/missing/problem/empty/3");
            x.StatusCodeShouldBe(404);
            x.ContentShouldBe("");
        });
    }

    [Fact]
    public async Task without_the_attribute_a_null_body_is_still_an_empty_404()
    {
        await Scenario(x =>
        {
            x.Get.Url("/missing/empty/widget/3");
            x.StatusCodeShouldBe(404);
            x.ContentShouldBe("");
        });
    }

    [Fact]
    public async Task no_content_if_missing_still_wins_for_a_null_body()
    {
        await Scenario(x =>
        {
            x.Get.Url("/missing/problem/no-content");
            x.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task an_explicit_on_missing_on_the_load_keeps_its_own_answer()
    {
        await Scenario(x =>
        {
            x.Get.Url("/missing/problem/todo-400/" + Guid.NewGuid());
            x.StatusCodeShouldBe(400);
        });
    }

    [Theory]
    [InlineData("/missing/problem/widget/{id}")]
    [InlineData("/missing/problem/todo/{id}")]
    [InlineData("/missing/problem/order/{id}")]
    [InlineData("/missing/problem/required/{id}")]
    [InlineData("/missing/problem/text")]
    public void the_404_is_documented_with_the_problem_schema(string route)
    {
        var produces = EndpointFor(route).Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()
            .Where(x => x.StatusCode == 404).ToArray();

        produces.ShouldContain(x => x.Type == typeof(ProblemDetails) && x.ContentTypes.Contains("application/problem+json"));
        produces.ShouldNotContain(x => x.Type == null || x.Type == typeof(void));
    }

    [Fact]
    public void the_opted_out_endpoint_documents_an_empty_404()
    {
        var produces = EndpointFor("/missing/problem/empty/{id}").Metadata
            .GetOrderedMetadata<IProducesResponseTypeMetadata>().Where(x => x.StatusCode == 404).ToArray();

        produces.ShouldNotBeEmpty();
        produces.ShouldNotContain(x => x.Type == typeof(ProblemDetails));
    }
}

// The application wide switch and the hook that shapes the problem, on a host of their own so that they do not change
// the shared application's endpoints
public class missing_resource_problem_details_globally_6275 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(missing_resource_problem_details_globally_6275).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6275 endpoints",
                    t => t != typeof(GloballyMissingEndpoints) && t != typeof(GloballyMissingRequiredEndpoint));
                q.Includes.WithCondition("The GH-6275 endpoints",
                    t => t == typeof(GloballyMissingEndpoints) || t == typeof(GloballyMissingRequiredEndpoint));
            });

            #region sample_missing_resource_body_problem_details
            // Every missing resource answered with a 404 carries a ProblemDetails body
            opts.MissingResourceBody = MissingResourceBody.ProblemDetails;

            // Optionally, shape that problem
            opts.CustomizeMissingResourceProblem(missing =>
            {
                missing.Problem.Title = $"No such {missing.ResourceType.Name}";
                missing.Problem.Type = "https://example.com/problems/not-found";
                if (missing.Identity != null)
                {
                    missing.Problem.Extensions["id"] = missing.Identity;
                }
            });
            #endregion
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task a_null_body_is_a_shaped_problem()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/missing/global/widget");
            x.StatusCodeShouldBe(404);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Title.ShouldBe("No such GlobalWidget");
        problem.Type.ShouldBe("https://example.com/problems/not-found");
        problem.Detail.ShouldBe("Required GlobalWidget was not found");
    }

    [Fact]
    public async Task a_required_parameter_is_a_shaped_problem()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/missing/global/required/4");
            x.StatusCodeShouldBe(404);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Title.ShouldBe("No such GlobalWidget");
    }

    [Fact]
    public async Task not_found_if_missing_opts_out_of_the_application_default()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/missing/global/empty");
            x.StatusCodeShouldBe(404);
            x.ContentShouldBe("");
        });
    }

    [Fact]
    public async Task a_post_with_a_null_body_is_a_problem_too()
    {
        // The application default reaches every HTTP method, unlike OnMissingResponseBody.NoContent204, because a
        // problem body still says "not found"
        await _host.Scenario(x =>
        {
            x.Post.Json(new GlobalWidget(1, "x")).ToUrl("/missing/global/widget");
            x.StatusCodeShouldBe(404);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }
}

public record GlobalWidget(int Id, string Name);

[WolverineIgnore]
public static class GloballyMissingEndpoints
{
    [WolverineGet("/missing/global/widget")]
    public static GlobalWidget? Get() => null;

    [WolverinePost("/missing/global/widget")]
    public static GlobalWidget? Post(GlobalWidget widget) => null;

    [NotFoundIfMissing]
    [WolverineGet("/missing/global/empty")]
    public static GlobalWidget? GetEmpty() => null;
}

[WolverineIgnore]
public static class GloballyMissingRequiredEndpoint
{
    public static GlobalWidget? Load(int id) => null;

    [WolverineGet("/missing/global/required/{id}")]
    public static string GetRequired([Required] GlobalWidget widget) => widget.Name;
}
