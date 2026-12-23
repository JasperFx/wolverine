using Asp.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.ApiVersioning;

namespace Wolverine.Http.AspVersioning.Tests;

// ---------- Fixture handlers ----------

internal class ChainStateHandler
{
    [WolverineGet("/chain-state")]
    public string Get() => "chain-state";
}

// ---------- Tests ----------

/// <summary>
/// The versioning properties of <see cref="HttpChain"/> belong to Wolverine's native versioning. The bridge
/// builds from attributes only, so an endpoint that sets one of them is refused rather than silently served
/// without it.
/// </summary>
public class IgnoredChainStateTests : HostlessAspVersioningContext
{
    public IgnoredChainStateTests(HostlessAspVersioningFixture fixture) : base(fixture) { }

    public static TheoryData<string, Action<HttpChain>> NativeVersioningState =>
        new()
        {
            { nameof(HttpChain.ApiVersion), chain => chain.HasApiVersion(new ApiVersion(1, 0)) },
            { nameof(HttpChain.IsApiVersionNeutral), chain => chain.IsApiVersionNeutral = true },
            { nameof(HttpChain.SunsetPolicy), chain => chain.SunsetPolicy = new SunsetPolicy() },
            { nameof(HttpChain.DeprecationPolicy), chain => chain.DeprecationPolicy = new DeprecationPolicy() },
        };

    [Theory]
    [MemberData(nameof(NativeVersioningState), DisableDiscoveryEnumeration = true)]
    public void refuses_an_endpoint_with_native_versioning_state(string property, Action<HttpChain> configure)
    {
        var chain = VersioningHarness.ChainFor<ChainStateHandler>(x => x.Get());
        configure(chain);

        VersioningHarness.Apply(chain);

        var ex = Should.Throw<InvalidApiVersioningException>(() => chain.BuildEndpoint(RouteWarmup.Lazy));
        ex.Message.ShouldContain($"HttpChain.{property}");
        ex.Message.ShouldContain(nameof(ChainStateHandler));
    }

    // ConfigureEndpoints() is itself a policy and policies run in registration order, so a check made while
    // the bridge's own policy runs would miss state set by a later one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task refuses_it_at_startup_wherever_ConfigureEndpoints_is_registered(bool configureFirst)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(GetType().Assembly);
        });
        builder.Services.AddWolverineHttp();
        builder.Services.AddApiVersioning();
        await using var app = builder.Build();

        Should.Throw<InvalidApiVersioningException>(() =>
            app.MapWolverineEndpoints(opts =>
            {
                if (configureFirst) opts.ConfigureEndpoints(chain => chain.MarkDeprecated());
                opts.UseAspVersioning();
                if (!configureFirst) opts.ConfigureEndpoints(chain => chain.MarkDeprecated());
            })
        );
    }
}
