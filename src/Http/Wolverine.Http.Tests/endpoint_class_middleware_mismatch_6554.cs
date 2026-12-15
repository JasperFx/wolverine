using Alba;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Middleware;

namespace Wolverine.Http.Tests;

// GH-6554, the HTTP half: a Load/Before/Validate method on an endpoint class applies to every endpoint in that class.
// When it cannot be applied to one of them, the error names the method and the endpoint it does not fit, and says to
// use one endpoint per class, instead of a bare UnResolvableVariableException naming only the generated method.
public class endpoint_class_middleware_mismatch_6554
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(endpoint_class_middleware_mismatch_6554).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
            });
        }));
    }

    [Fact]
    public async Task a_load_method_that_does_not_fit_a_sibling_endpoint_names_the_method_and_the_endpoint()
    {
        HandlerClassMiddlewareMismatchException? ex = null;
        string message;

        try
        {
            await using var host = await startHostAsync(typeof(MismatchedFolioEndpoints));
            var result = await host.Scenario(x =>
            {
                x.Get.Url("/gh-6554/folios/summary");
                x.StatusCodeShouldBe(500);
            });
            message = await result.ReadAsTextAsync();
        }
        catch (HandlerClassMiddlewareMismatchException e)
        {
            ex = e;
            message = e.Message;
        }

        message.ShouldContain("MismatchedFolioEndpoints.Load(SettleGh6554Folio)");
        message.ShouldContain("MismatchedFolioEndpoints.GetSummary()");
        message.ShouldContain("applies to every handler and endpoint in that class");
        message.ShouldContain("one handler or endpoint per class");

        if (ex != null)
        {
            ex.MiddlewareMethod.Name.ShouldBe(nameof(MismatchedFolioEndpoints.Load));
            ex.HandlerType.ShouldBe(typeof(MismatchedFolioEndpoints));
        }
    }

    [Fact]
    public async Task one_endpoint_per_class_works()
    {
        await using var host = await startHostAsync(typeof(SettleGh6554FolioEndpoint));

        await host.Scenario(x =>
        {
            x.Post.Json(new SettleGh6554Folio("F-1")).ToUrl("/gh-6554/folios/settle");
            x.StatusCodeShouldBe(204);
        });
    }
}

public record SettleGh6554Folio(string FolioId);

public record Gh6554Folio(string FolioId);

// [WolverineIgnore]d so other hosts scanning this assembly never build it; the tests above opt it back in
[WolverineIgnore]
public static class MismatchedFolioEndpoints
{
    // Written for Post(SettleGh6554Folio), but applied to every endpoint in this class
    public static Gh6554Folio Load(SettleGh6554Folio command) => new(command.FolioId);

    [WolverinePost("/gh-6554/folios/settle-mismatched")]
    [EmptyResponse]
    public static void Post(SettleGh6554Folio command, Gh6554Folio folio)
    {
    }

    [WolverineGet("/gh-6554/folios/summary")]
    public static string GetSummary() => "summary";
}

[WolverineIgnore]
public static class SettleGh6554FolioEndpoint
{
    public static Gh6554Folio Load(SettleGh6554Folio command) => new(command.FolioId);

    [WolverinePost("/gh-6554/folios/settle")]
    [EmptyResponse]
    public static void Post(SettleGh6554Folio command, Gh6554Folio folio)
    {
    }
}
