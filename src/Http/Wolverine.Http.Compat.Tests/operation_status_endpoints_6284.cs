using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6284: an endpoint that returns AcceptedOperation answers 202 with a Location at a status endpoint Wolverine
///     generates, which reports the saga's status from its storage (here the in-memory saga storage)
/// </summary>
public class operation_status_endpoints_6284 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await CompatHost.For(
        configureServices: services =>
        {
            services.AddAuthentication(HeaderUserAuthentication.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, HeaderUserAuthentication>(HeaderUserAuthentication.SchemeName, _ => { });
            services.AddAuthorization();
            services.AddEndpointsApiExplorer();
#if NET11_0_OR_GREATER
            services.AddOpenApi();
#endif
        },
        configureApp: app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
#if NET11_0_OR_GREATER
            app.MapOpenApi();
#endif
        },
        configureWolverine: opts => opts.Discovery.IncludeType<ReportJob>());

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static string newId() => Guid.NewGuid().ToString("N");

    private async Task<string> startAsync(string url, string id, int pages = 3, string? user = null)
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new StartReport(id, pages)).ToUrl(url);
            if (user != null) x.WithRequestHeader("X-User", user);
            x.StatusCodeShouldBe(202);
        });

        var location = result.Context.Response.Headers.Location.ToString();

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        body.RootElement.GetProperty("id").GetString().ShouldBe(id);
        body.RootElement.GetProperty("url").GetString().ShouldBe(location);

        return location;
    }

    private async Task<JsonElement> statusOfAsync(string location, int expectedStatusCode = 200, string? user = null)
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            if (user != null) x.WithRequestHeader("X-User", user);
            x.StatusCodeShouldBe(expectedStatusCode);
        });

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        return body.RootElement.Clone();
    }

    [Fact]
    public async Task the_starting_endpoint_answers_202_with_the_location_of_the_status_endpoint()
    {
        var id = newId();
        var location = await startAsync("/reports", id);

        location.ShouldBe($"/reports/{id}/status");
    }

    [Fact]
    public async Task a_running_saga_is_200_with_its_status_and_a_retry_after()
    {
        var id = newId();
        var location = await startAsync("/reports", id);

        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(200);
            x.Header("Retry-After").SingleValueShouldEqual("5");
        });

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        body.RootElement.GetProperty("status").GetString().ShouldBe("Running");
        body.RootElement.GetProperty("result").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task a_completed_saga_is_200_with_its_result_inline()
    {
        var id = newId();
        var location = await startAsync("/reports", id, pages: 12);

        (await statusOfAsync(location)).GetProperty("status").GetString().ShouldBe("Running");

        await _host.InvokeMessageAndWaitAsync(new FinishReport(id));

        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(200);
        });

        result.Context.Response.Headers.ContainsKey("Retry-After").ShouldBeFalse();

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        body.RootElement.GetProperty("status").GetString().ShouldBe("Completed");
        body.RootElement.GetProperty("result").GetProperty("pages").GetInt32().ShouldBe(12);
    }

    [Fact]
    public async Task a_failed_saga_is_its_problem_details()
    {
        var id = newId();
        var location = await startAsync("/reports", id);

        await _host.InvokeMessageAndWaitAsync(new FailReport(id, "The printer is on fire"));

        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Title.ShouldBe("The report could not be built");
        problem.Detail.ShouldBe("The printer is on fire");
    }

    [Fact]
    public async Task an_unknown_id_is_a_404()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url($"/reports/{newId()}/status");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task the_endpoint_can_choose_the_status_route_and_retry_after()
    {
        var id = newId();
        var location = await startAsync("/customers/c-42/reports", id);

        // The customer comes from the starting request's route
        location.ShouldBe($"/customers/c-42/report-status/{id}");

        await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(200);
            x.Header("Retry-After").SingleValueShouldEqual("30");
        });

        // And the default route was not mapped for it
        await _host.Scenario(x =>
        {
            x.Get.Url($"/customers/c-42/reports/{id}/status");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task the_status_endpoint_takes_the_authorization_of_the_starting_endpoint()
    {
        _host.Chain("/secure/reports/{id}/status").Endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .ShouldNotBeEmpty();
        _host.Chain("/reports/{id}/status").Endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .ShouldBeEmpty();

        var id = newId();
        var location = await startAsync("/secure/reports", id, user: "han");

        await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(401);
        });

        (await statusOfAsync(location, user: "han")).GetProperty("status").GetString().ShouldBe("Running");
    }

    [Fact]
    public void the_api_description_has_both_endpoints()
    {
        var descriptions = _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items).ToArray();

        var start = descriptions.Single(x => x.RelativePath == "reports" && x.HttpMethod == "POST");
        start.SupportedResponseTypes.Single(x => x.StatusCode == 202).Type.ShouldBe(typeof(AcceptedOperation<ReportJob>));

        var status = descriptions.Single(x => x.RelativePath == "reports/{id}/status" && x.HttpMethod == "GET");
        status.SupportedResponseTypes.Single(x => x.StatusCode == 200).Type
            .ShouldBe(typeof(OperationStatusResponse<ReportResult>));
        status.SupportedResponseTypes.Select(x => x.StatusCode).ShouldContain(404);
        status.SupportedResponseTypes.Single(x => x.StatusCode == 500).Type.ShouldBe(typeof(ProblemDetails));
    }

    [Fact]
    public void the_status_chain_knows_its_starting_endpoint()
    {
        var start = _host.Chain("/reports");
        start.OperationStatusChain.ShouldNotBeNull().RoutePattern!.RawText.ShouldBe("/reports/{id}/status");
        start.OperationStatusChain.OperationStatusOf.ShouldBeSameAs(start);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task the_openapi_document_links_the_202_to_the_status_operation()
    {
        var result = await _host.Scenario(x => x.Get.Url("/openapi/v1.json"));
        using var document = JsonDocument.Parse(await result.ReadAsTextAsync());
        var paths = document.RootElement.GetProperty("paths");

        var statusOperation = paths.GetProperty("/reports/{id}/status").GetProperty("get");
        var statusResponses = statusOperation.GetProperty("responses");
        statusResponses.TryGetProperty("200", out _).ShouldBeTrue();
        statusResponses.TryGetProperty("404", out _).ShouldBeTrue();
        statusResponses.TryGetProperty("500", out _).ShouldBeTrue();

        var link = paths.GetProperty("/reports").GetProperty("post").GetProperty("responses").GetProperty("202")
            .GetProperty("links").GetProperty("status");

        link.GetProperty("operationId").GetString().ShouldBe(statusOperation.GetProperty("operationId").GetString());
        link.GetProperty("parameters").GetProperty("id").GetString().ShouldBe("$response.body#/id");

        var customerLink = paths.GetProperty("/customers/{customerId}/reports").GetProperty("post")
            .GetProperty("responses").GetProperty("202").GetProperty("links").GetProperty("status");
        customerLink.GetProperty("parameters").GetProperty("customerId").GetString()
            .ShouldBe("$request.path.customerId");
    }
#endif
}

/// <summary>GH-6284: what Wolverine refuses at startup, with a message that says what to do</summary>
public class operation_status_endpoint_refusals_6284
{
    private static async Task<Exception> refusalOf(Type endpointType)
    {
        return await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await CompatHost.For(
                configureHttp: opts => opts.CustomizeHttpEndpointDiscovery(q =>
                    q.Includes.WithCondition("The refused endpoint", t => t == endpointType)),
                configureWolverine: opts => opts.Discovery.IncludeType<ReportJob>());
        });
    }

    [Fact]
    public async Task a_saga_that_does_not_report_its_status()
    {
        var refusal = await refusalOf(typeof(SagaWithNoStatusEndpoint));
        refusal.ToString().ShouldContain("does not implement IOperationStatus<TResult>");
    }

    [Fact]
    public async Task a_status_route_without_an_id()
    {
        var refusal = await refusalOf(typeof(StatusRouteWithoutIdEndpoint));
        refusal.ToString().ShouldContain("must have an '{id}' parameter");
    }

    [Fact]
    public async Task a_starting_route_that_already_has_an_id()
    {
        var refusal = await refusalOf(typeof(RouteWithIdAlreadyEndpoint));
        refusal.ToString().ShouldContain("already has an '{id}' parameter");
    }
}
