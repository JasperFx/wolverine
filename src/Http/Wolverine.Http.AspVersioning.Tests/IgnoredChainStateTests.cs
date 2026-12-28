using Asp.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Http.ApiVersioning;

namespace Wolverine.Http.AspVersioning.Tests;

// ---------- Fixture handlers ----------

internal class ChainStateHandler
{
    [WolverineGet("/chain-state")]
    public string Get() => "chain-state";
}

[ApiVersion("1.0")]
internal class AttributeVersionedChainStateHandler
{
    [WolverineGet("/chain-state/attributes")]
    public string Get() => "chain-state";
}

[ApiVersion("1.0")]
[ApiVersion("2.0")]
internal class MappedChainStateHandler
{
    [MapToApiVersion("1.0")]
    [WolverineGet("/chain-state/mapped")]
    public string Get() => "chain-state";
}

[AdvertiseApiVersions("1.0")]
internal class AdvertisedChainStateHandler
{
    [WolverineGet("/chain-state/advertised")]
    public string Get() => "chain-state";
}

// ---------- Tests ----------

/// <summary>
/// The versioning properties of <see cref="HttpChain"/> belong to Wolverine's native versioning. The bridge
/// builds from attributes only, so an endpoint that sets one of them gets a warning at startup rather than being
/// silently served without it. A warning and not an exception, so an application that starts today still starts.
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
    public void warns_about_an_endpoint_with_native_versioning_state(string property, Action<HttpChain> configure)
    {
        var chain = VersioningHarness.ChainFor<ChainStateHandler>(x => x.Get());
        configure(chain);

        var logs = new WarningLog();
        new AspVersioningPolicy(logs).Apply([chain], new JasperFx.CodeGeneration.GenerationRules(),
            VersioningHarness.Parent.Container);

        chain.BuildEndpoint(RouteWarmup.Lazy);

        var warning = logs.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain($"HttpChain.{property}");
        warning.ShouldContain(nameof(ChainStateHandler));
    }

    [Fact]
    public void does_not_warn_about_an_endpoint_versioned_with_attributes_only()
    {
        var chain = VersioningHarness.ChainFor<AttributeVersionedChainStateHandler>(x => x.Get());

        var logs = new WarningLog();
        new AspVersioningPolicy(logs).Apply([chain], new JasperFx.CodeGeneration.GenerationRules(),
            VersioningHarness.Parent.Container);

        chain.BuildEndpoint(RouteWarmup.Lazy);

        logs.Warnings.ShouldBeEmpty();
    }

    // Asp.Versioning reports the version, but the endpoint is mapped to the versions of its attributes only
    [Theory]
    [InlineData(false, "`HasApiVersion()`", "supported")]
    [InlineData(true, "`HasDeprecatedApiVersion()`", "deprecated")]
    public void warns_about_a_fluent_version_the_endpoint_does_not_serve(bool deprecated, string method, string role)
    {
        var chain = VersioningHarness.ChainFor<AttributeVersionedChainStateHandler>(x => x.Get());

        var warning = warningsFor(chain, x => _ = deprecated ? x.HasDeprecatedApiVersion(2.0) : x.HasApiVersion(2.0))
            .ShouldHaveSingleItem();

        warning.ShouldContain(nameof(AttributeVersionedChainStateHandler));
        warning.ShouldContain(method);
        warning.ShouldContain("2.0");
        warning.ShouldContain(role);
    }

    [Fact]
    public void does_not_warn_about_a_fluent_version_the_endpoint_serves()
    {
        warningsFor(VersioningHarness.ChainFor<AttributeVersionedChainStateHandler>(x => x.Get()),
            chain => chain.HasApiVersion(1.0)).ShouldBeEmpty();

        warningsFor(VersioningHarness.ChainFor<AttributeVersionedChainStateHandler>(x => x.Get()),
            chain => chain.HasApiVersion(2.0).MapToApiVersion(2.0)).ShouldBeEmpty();

        // Nothing maps an endpoint that only advertises versions, so it serves the ones it is given
        warningsFor(VersioningHarness.ChainFor<AdvertisedChainStateHandler>(x => x.Get()),
            chain => chain.HasApiVersion(2.0)).ShouldBeEmpty();
    }

    [Fact]
    public void does_not_warn_about_a_class_version_the_method_is_not_mapped_to()
    {
        warningsFor(VersioningHarness.ChainFor<MappedChainStateHandler>(x => x.Get()), _ => { }).ShouldBeEmpty();
    }

    // The endpoint is configured after the policy runs, as by a ConfigureEndpoints() registered after it
    private IReadOnlyList<string> warningsFor(HttpChain chain, Action<HttpChain> configure)
    {
        var logs = new WarningLog();
        new AspVersioningPolicy(logs).Apply([chain], new JasperFx.CodeGeneration.GenerationRules(),
            VersioningHarness.Parent.Container);

        configure(chain);
        chain.BuildEndpoint(RouteWarmup.Lazy);

        return logs.Warnings;
    }

    // ConfigureEndpoints() is itself a policy and policies run in registration order, so a check made while
    // the bridge's own policy runs would miss state set by a later one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task warns_at_startup_wherever_ConfigureEndpoints_is_registered(bool configureFirst)
    {
        var logs = new WarningLog();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.AddProvider(logs);
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(GetType().Assembly);
        });
        builder.Services.AddWolverineHttp();
        builder.Services.AddApiVersioning();
        await using var app = builder.Build();

        // The application still starts
        app.MapWolverineEndpoints(opts =>
        {
            if (configureFirst) opts.ConfigureEndpoints(chain => chain.MarkDeprecated());
            opts.UseAspVersioning();
            if (!configureFirst) opts.ConfigureEndpoints(chain => chain.MarkDeprecated());
        });

        // One warning per endpoint the ConfigureEndpoints() call marked deprecated
        logs.Warnings.ShouldNotBeEmpty();
        logs.Warnings.ShouldAllBe(x => x.Contains("HttpChain.DeprecationPolicy"));
    }
}

// Captures the warnings logged through it, as a logger or as a logging provider
internal sealed class WarningLog : ILogger, ILoggerProvider
{
    private readonly List<string> _warnings = [];

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_warnings) return _warnings.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel != LogLevel.Warning) return;
        lock (_warnings) _warnings.Add(formatter(state, exception));
    }

    public void Dispose()
    {
    }
}
