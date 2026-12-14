using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Resources;
#if NET11_0_OR_GREATER
using Alba;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;
#endif

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6413: an application that registers its own oneOf filter for Swashbuckle or NSwag says so with
///     WolverineHttpOptions.UnionOneOfFiltersRegistered, which lifts the startup refusal for that generator
/// </summary>
public class union_one_of_filters_6413
{
    [Fact]
    public void the_option_leaves_out_the_generator_it_names()
    {
        var services = new ServiceCollection();
        services.AddSwaggerGen();
        using var provider = services.BuildServiceProvider();
        var registered = OpenApiGeneratorDetection.Registered(provider).ShouldNotBeNull();

        OpenApiGeneratorDetection.WithoutUnionOneOf(registered, OpenApiGenerators.Swashbuckle).ShouldBeNull();
        OpenApiGeneratorDetection.WithoutUnionOneOf(registered, OpenApiGenerators.Swashbuckle | OpenApiGenerators.NSwag)
            .ShouldBeNull();

        // Naming a different generator lifts nothing
        OpenApiGeneratorDetection.WithoutUnionOneOf(registered, OpenApiGenerators.NSwag).ShouldBe("Swashbuckle");
    }

    [Fact]
    public void off_by_default()
    {
        new WolverineHttpOptions().UnionOneOfFiltersRegistered.ShouldBe(OpenApiGenerators.None);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task with_the_filter_and_the_option_the_application_starts_and_describes_one_of()
    {
        await using var host = await CompatHost.For(
            configureServices: services =>
            {
                #region sample_registering_the_swashbuckle_union_one_of_filter
                services.AddEndpointsApiExplorer();
                services.AddSwaggerGen(x => x.OperationFilter<UnionOneOfOperationFilter>());
                #endregion
            },
            configureHttp: opts =>
            {
                #region sample_union_one_of_filters_registered
                // The filter above describes the shared status codes, so Wolverine
                // no longer refuses such a union while Swashbuckle is registered
                opts.UnionOneOfFiltersRegistered = OpenApiGenerators.Swashbuckle;
                #endregion
            },
            configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));

        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths["/union/seat/{kind}"].Operations![HttpMethod.Post];
        var schema = operation.Responses!["409"].Content!["application/json"].Schema!;

        schema.OneOf.ShouldNotBeNull();
        schema.OneOf!.Count.ShouldBe(2);
    }

    [Fact]
    public async Task the_option_alone_without_the_filter_still_starts_but_names_the_generator_it_lifts()
    {
        // The option is the application's word that it registered the filter; Wolverine does not look for it
        await using var host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddEndpointsApiExplorer();
                services.AddSwaggerGen();
            },
            configureHttp: opts => opts.UnionOneOfFiltersRegistered = OpenApiGenerators.Swashbuckle,
            configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));

        host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
            .ShouldContain(x => x.UnionCasesSharingAStatusCode().ContainsKey(409));
    }
#endif
}
