using System.Text.Json.Serialization;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Runtime.Serialization;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6566. In Static mode with reflection-based System.Text.Json off -- a Native AOT publish -- an endpoint whose
///     body type is missing from the application's JSON context used to fail on its first request, in the native binary
///     only. Wolverine.Http knows every body and response type at startup, so the application refuses to start instead
///     and names them. A JIT test host can be in neither mode, so the check is turned on with the testing hook.
/// </summary>
public class json_type_info_startup_check_6566
{
    private static async Task<IAlbaHost> startAsync(bool assert = true)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(json_type_info_startup_check_6566).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.AssertJsonTypeInfoInAnyModeForTesting = true;
            opts.AssertAllJsonTypeInfoExists = assert;
        });

        builder.Services.AddWolverineHttp();

        // What a Native AOT application has: its own source generated context and no reflection behind it. It names
        // the response type and forgets the request body
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Clear();
            o.SerializerOptions.TypeInfoResolverChain.Add(Gh6566JsonContext.Default);
        });

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6566 endpoint", type => type != typeof(Gh6566Endpoint)))));
    }

    [Fact]
    public async Task an_endpoint_whose_body_type_has_no_json_type_info_fails_at_startup_naming_it()
    {
        var ex = await Should.ThrowAsync<Exception>(() => startAsync());

        var missing = ex as MissingJsonTypeInfoException ?? ex.InnerException as MissingJsonTypeInfoException;
        missing.ShouldNotBeNull(ex.ToString());

        missing.Missing.ShouldContain(x => x.Type == typeof(Gh6566PlaceOrder));
        missing.Message.ShouldContain("the request body of POST /gh6566/orders");
        missing.Message.ShouldContain("ConfigureHttpJsonOptions");

        // The response type is in the context
        missing.Missing.ShouldNotContain(x => x.Type == typeof(Gh6566Receipt));
    }

    [Fact]
    public async Task the_check_can_be_turned_off()
    {
        await using var host = await startAsync(assert: false);
    }
}

public record Gh6566PlaceOrder(string Customer);

public record Gh6566Receipt(string Customer);

public static class Gh6566Endpoint
{
    [WolverinePost("/gh6566/orders")]
    public static Gh6566Receipt Post(Gh6566PlaceOrder command) => new(command.Customer);
}

[JsonSerializable(typeof(Gh6566Receipt))]
internal partial class Gh6566JsonContext : JsonSerializerContext;
