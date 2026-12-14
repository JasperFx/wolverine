using System.Text.Json.Serialization;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Serialization;

/// <summary>
///     GH-6566. In Static mode with reflection-based System.Text.Json off -- a Native AOT publish -- a message type
///     missing from the application's JSON context used to fail at runtime, on the first message that needed it.
///     Wolverine knows every message type and its route at startup, so it refuses to start instead and names them all.
///     A JIT test host can be in neither mode, so these tests turn the check on with the testing hook; the mode rules
///     are covered on their own below.
/// </summary>
public class json_type_info_startup_check_6566
{
    private static IHostBuilder appWithAContextMissingOneType(Action<WolverineOptions>? configure = null)
    {
        var port = PortFinder.GetAvailablePort();

        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(JsonCheckHandler));
                opts.AssertJsonTypeInfoInAnyModeForTesting = true;

                // The application's source generated context names one of the two messages it sends over TCP
                opts.UseSystemTextJsonForSerialization(JsonCheckContext.Default);
                opts.PublishMessage<JsonCheckDeclared>().ToPort(port);
                opts.PublishMessage<JsonCheckUndeclared>().ToPort(port);

                configure?.Invoke(opts);
            });
    }

    [Fact]
    public async Task an_app_missing_a_message_type_in_its_context_fails_at_startup_naming_it()
    {
        using var host = appWithAContextMissingOneType().Build();

        var ex = await Should.ThrowAsync<MissingJsonTypeInfoException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        ex.Missing.Select(x => x.Type).ShouldBe([typeof(JsonCheckUndeclared)]);
        ex.Message.ShouldContain(typeof(JsonCheckUndeclared).FullName!);
        ex.Message.ShouldContain("tcp://");
        ex.Message.ShouldContain(nameof(WolverineOptions.AssertAllJsonTypeInfoExists));

        // Declared in the context, and only ever handled in memory: neither needs anything
        ex.Message.ShouldNotContain(typeof(JsonCheckDeclared).FullName!);
        ex.Message.ShouldNotContain(typeof(JsonCheckLocalOnly).FullName!);
    }

    [Fact]
    public async Task the_check_can_be_turned_off()
    {
        using var host = appWithAContextMissingOneType(opts => opts.AssertAllJsonTypeInfoExists = false).Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_app_whose_context_names_every_type_starts()
    {
        var port = PortFinder.GetAvailablePort();
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(JsonCheckHandler));
                opts.AssertJsonTypeInfoInAnyModeForTesting = true;
                opts.UseSystemTextJsonForSerialization(JsonCheckContext.Default);
                opts.PublishMessage<JsonCheckDeclared>().ToPort(port);
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true, TypeLoadMode.Static, false, false, true)]
    [InlineData(false, TypeLoadMode.Static, false, false, false)]
    [InlineData(true, TypeLoadMode.Dynamic, false, false, false)]
    [InlineData(true, TypeLoadMode.Auto, false, false, false)]
    [InlineData(true, TypeLoadMode.Static, true, false, false)]
    [InlineData(true, TypeLoadMode.Static, false, true, false)]
    public void the_check_runs_only_in_static_mode_with_reflection_off(bool enabled, TypeLoadMode mode,
        bool reflectionEnabled, bool withinCodegen, bool expected)
    {
        JsonTypeInfoAssertion.Applies(enabled, mode, reflectionEnabled, withinCodegen).ShouldBe(expected);
    }

    [Fact]
    public void the_check_is_on_by_default()
    {
        new WolverineOptions().AssertAllJsonTypeInfoExists.ShouldBeTrue();
    }
}

public record JsonCheckDeclared(string Name);

public record JsonCheckUndeclared(string Name);

public record JsonCheckLocalOnly(string Name);

public static class JsonCheckHandler
{
    public static void Handle(JsonCheckDeclared message)
    {
    }

    public static void Handle(JsonCheckUndeclared message)
    {
    }

    public static void Handle(JsonCheckLocalOnly message)
    {
    }
}

[JsonSerializable(typeof(JsonCheckDeclared))]
internal partial class JsonCheckContext : JsonSerializerContext;
