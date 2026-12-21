using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using Alba;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Shouldly;
using Wolverine.Http.Resources;
using Wolverine.Http.Runtime;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-4742. [DeduplicatedWithResponse] on the PostgreSQL message store, with no persistence provider. Only
/// EnableDeduplicatedResponses is on: the feature needs nothing from [Deduplicated].
/// </summary>
public class deduplicated_with_response : IClassFixture<DeduplicatedWithResponseHost>, IAsyncLifetime
{
    internal const string SchemaName = "http_deduplicated_response";

    // GH-6858. One host for the class, and the state each test used to get from a new host reset before each test
    private readonly IAlbaHost theHost;

    public deduplicated_with_response(DeduplicatedWithResponseHost fixture)
    {
        theHost = fixture.Host;
    }

    public async ValueTask InitializeAsync()
    {
        await ((IHost)theHost).ResetResourceState();

        DeduplicatedResponseEndpoints.Reset();

        // Two tests change how a replay is marked
        var defaults = new WolverineHttpOptions();
        var options = theHost.Services.GetRequiredService<WolverineHttpOptions>();
        options.DeduplicatedReplayHeaderName = defaults.DeduplicatedReplayHeaderName;
        options.MarkDeduplicatedReplays = defaults.MarkDeduplicatedReplays;
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_repeat_of_the_same_request_is_answered_with_the_first_response()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("first");

        var first = await postAsync(request, key, 201);
        var repeat = await postAsync(request, key, 201);

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        repeat.Context.Response.Headers.Location.ToString()
            .ShouldBe(first.Context.Response.Headers.Location.ToString());

        first.Context.Response.Headers.ContainsKey("Idempotent-Replayed").ShouldBeFalse();
        repeat.Context.Response.Headers["Idempotent-Replayed"].ToString().ShouldBe("true");

        DeduplicatedResponseEndpoints.Runs("first").ShouldBe(1);
    }

    [Fact]
    public async Task a_replay_is_marked_with_the_configured_header()
    {
        theHost.Services.GetRequiredService<WolverineHttpOptions>().DeduplicatedReplayHeaderName = "X-Replayed";

        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("renamed-" + key);

        var first = await postAsync(request, key, 201);
        var repeat = await postAsync(request, key, 201);

        first.Context.Response.Headers.ContainsKey("X-Replayed").ShouldBeFalse();
        repeat.Context.Response.Headers["X-Replayed"].ToString().ShouldBe("true");
        repeat.Context.Response.Headers.ContainsKey("Idempotent-Replayed").ShouldBeFalse();
    }

    [Fact]
    public async Task with_replay_marking_off_a_replay_is_not_marked()
    {
        theHost.Services.GetRequiredService<WolverineHttpOptions>().MarkDeduplicatedReplays = false;

        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("unmarked-" + key);

        var first = await postAsync(request, key, 201);
        var repeat = await postAsync(request, key, 201);

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        repeat.Context.Response.Headers.ContainsKey("Idempotent-Replayed").ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void a_blank_replay_header_name_is_refused(string? name)
    {
        // Instead of a 500 on every replay
        Should.Throw<ArgumentException>(() => new WolverineHttpOptions().DeduplicatedReplayHeaderName = name!);
    }

    [Fact]
    public async Task a_different_body_under_the_same_key_is_a_422()
    {
        var key = Guid.NewGuid().ToString();

        await postAsync(new DeduplicatedOrder("original"), key, 201);
        var different = await postAsync(new DeduplicatedOrder("changed"), key, 422);

        different.Context.Response.Headers.ContainsKey("Idempotent-Replayed").ShouldBeFalse();
        (await different.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull().Detail
            .ShouldBe(string.Format(ProblemDetailsConstants.IdempotencyKeyReusedDetail, "Idempotency-Key"));

        DeduplicatedResponseEndpoints.Runs("changed").ShouldBe(0);
    }

    [Theory]
    [InlineData(UploadDeduplicatedResponseEndpoints.BufferedUrl)]
    [InlineData(UploadDeduplicatedResponseEndpoints.StreamedUrl)]
    [InlineData(UploadDeduplicatedResponseEndpoints.FileWithFormValueUrl)]
    public async Task a_repeat_of_a_multipart_upload_under_a_new_boundary_is_answered_with_the_first_response(
        string url)
    {
        var key = Guid.NewGuid().ToString();

        var first = await uploadAsync(url, key, "first-boundary", "report.pdf", [1, 2, 3], HttpStatusCode.Created);
        var repeat = await uploadAsync(url, key, "second-boundary", "report.pdf", [1, 2, 3],
            HttpStatusCode.Created);

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        repeat.Context.Response.Headers.Location.ToString()
            .ShouldBe(first.Context.Response.Headers.Location.ToString());

        DeduplicatedResponseEndpoints.Runs("report.pdf").ShouldBe(1);
    }

    [Theory]
    [InlineData(UploadDeduplicatedResponseEndpoints.BufferedUrl, "report.pdf", 4, "Quarterly report")]
    [InlineData(UploadDeduplicatedResponseEndpoints.BufferedUrl, "other.pdf", 3, "Quarterly report")]
    [InlineData(UploadDeduplicatedResponseEndpoints.BufferedUrl, "report.pdf", 3, "Annual report")]
    [InlineData(UploadDeduplicatedResponseEndpoints.StreamedUrl, "report.pdf", 4, "Quarterly report")]
    public async Task a_different_multipart_upload_under_the_same_key_is_a_422(string url, string fileName,
        byte lastByte, string title)
    {
        var key = Guid.NewGuid().ToString();

        await uploadAsync(url, key, "first-boundary", "report.pdf", [1, 2, 3], HttpStatusCode.Created);
        await uploadAsync(url, key, "second-boundary", fileName, [1, 2, lastByte], HttpStatusCode.UnprocessableEntity,
            title);
    }

    [Theory]
    [InlineData(UploadDeduplicatedResponseEndpoints.FormValueUrl)]
    [InlineData(UploadDeduplicatedResponseEndpoints.FormTypeUrl)]
    public async Task a_repeat_of_a_form_post_is_answered_with_the_first_response(string url)
    {
        var key = Guid.NewGuid().ToString();

        Task<IScenarioResult> post(string name, HttpStatusCode status) => theHost.Scenario(x =>
        {
            x.Post.FormData(new Dictionary<string, string> { ["name"] = name }).ToUrl(url);
            x.WithRequestHeader("Idempotency-Key", key);
            x.StatusCodeShouldBe(status);
        });

        var first = await post("form", HttpStatusCode.Created);
        var repeat = await post("form", HttpStatusCode.Created);
        await post("changed", HttpStatusCode.UnprocessableEntity);

        repeat.Context.Response.Headers.Location.ToString()
            .ShouldBe(first.Context.Response.Headers.Location.ToString());

        DeduplicatedResponseEndpoints.Runs("form").ShouldBe(1);
    }

    [Fact]
    public async Task a_different_query_string_under_the_same_key_is_a_422()
    {
        var key = Guid.NewGuid().ToString();

        await postAsync(new DeduplicatedOrder("query"), key, 201, query: "a=1");
        await postAsync(new DeduplicatedOrder("query"), key, 422, query: "a=2");
    }

    [Fact]
    public async Task the_same_key_and_body_on_another_endpoint_is_a_422()
    {
        // The scope leaves the endpoint out, so the claim is shared; the fingerprint still tells them apart.
        var key = Guid.NewGuid().ToString();

        await postAsync(new DeduplicatedOrder("elsewhere"), key, 201);
        await postAsync(new DeduplicatedOrder("elsewhere"), key, 422, url: "/deduplicated-response/elsewhere");
    }

    [Fact]
    public async Task a_missing_key_is_a_400()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("keyless")).ToUrl("/deduplicated-response/orders");
            x.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task a_throw_releases_the_claim_and_the_retry_does_the_work()
    {
        var key = Guid.NewGuid().ToString();

        // How the endpoint's throw reaches the caller is not this test's subject, and it is not even stable
        // across hosts: WebApplication installs the developer exception page when the environment is
        // Development (which CI sets), turning the throw into a 500; with no exception-handling middleware it
        // propagates out of the test server instead. Accept either, then assert the thing that matters.
        await failingPostAsync(new DeduplicatedOrder(DeduplicatedResponseEndpoints.Throw), key);

        // The claim was released, so the retry is allowed to do the work rather than being refused with 409.
        await postAsync(new DeduplicatedOrder("after the throw"), key, 201);
    }

    [Fact]
    public async Task a_400_and_up_answer_releases_the_claim_and_the_retry_does_the_work()
    {
        var key = Guid.NewGuid().ToString();

        await postAsync(new DeduplicatedOrder(DeduplicatedResponseEndpoints.Missing), key, 404);
        await postAsync(new DeduplicatedOrder("after the 404"), key, 201);
    }

    [Fact]
    public async Task a_repeat_while_the_first_request_is_still_running_is_a_409_then_the_replay()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder(DeduplicatedResponseEndpoints.Slow);

        var first = postAsync(request, key, 201);
        await DeduplicatedResponseEndpoints.SlowRequestArrived.WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);

        try
        {
            var refused = await postAsync(request, key, 409);
            refused.Context.Response.Headers.ContainsKey("Idempotent-Replayed").ShouldBeFalse();
            (await refused.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull().Detail
                .ShouldBe(string.Format(ProblemDetailsConstants.IdempotencyKeyInProgressDetail, "Idempotency-Key"));
        }
        finally
        {
            DeduplicatedResponseEndpoints.ReleaseSlowRequest();
        }

        var winner = await first;

        var repeat = await postAsync(request, key, 201);
        (await repeat.ReadAsTextAsync()).ShouldBe(await winner.ReadAsTextAsync());
        DeduplicatedResponseEndpoints.Runs(DeduplicatedResponseEndpoints.Slow).ShouldBe(1);
    }

    [Fact]
    public async Task a_different_request_while_the_first_is_still_running_is_a_422()
    {
        // The fingerprint is stored with the claim, before the answer.
        var key = Guid.NewGuid().ToString();

        var first = postAsync(new DeduplicatedOrder(DeduplicatedResponseEndpoints.Slow), key, 201);
        await DeduplicatedResponseEndpoints.SlowRequestArrived.WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);

        try
        {
            await postAsync(new DeduplicatedOrder("something else"), key, 422);
        }
        finally
        {
            DeduplicatedResponseEndpoints.ReleaseSlowRequest();
        }

        await first;
    }

    [Fact]
    public async Task a_user_scope_isolates_users()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("per-user");

        var han = await postAsync(request, key, 201, user: "han");
        var leia = await postAsync(request, key, 201, user: "leia");
        var hanAgain = await postAsync(request, key, 201, user: "han");

        (await leia.ReadAsTextAsync()).ShouldNotBe(await han.ReadAsTextAsync());
        (await hanAgain.ReadAsTextAsync()).ShouldBe(await han.ReadAsTextAsync());
        DeduplicatedResponseEndpoints.Runs("per-user").ShouldBe(2);
    }

    [Fact]
    public async Task an_endpoint_scope_isolates_paths()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("per-path");

        await postAsync(request, key, 201, url: "/deduplicated-response/endpoint/one");
        await postAsync(request, key, 201, url: "/deduplicated-response/endpoint/two");
        await postAsync(request, key, 201, url: "/deduplicated-response/endpoint/one");

        DeduplicatedResponseEndpoints.Runs("per-path").ShouldBe(2);
    }

    [Fact]
    public async Task a_window_sets_the_claim_expiry()
    {
        var key = Guid.NewGuid().ToString();

        var before = DateTimeOffset.UtcNow;
        await postAsync(new DeduplicatedOrder("windowed"), key, 201, url: "/deduplicated-response/windowed");

        // Anonymous, User-scoped, and stored hashed.
        var expires = await scalarAsync<DateTimeOffset>(
            $"select expires from {SchemaName}.wolverine_deduplicated_responses where deduplication_id = @id",
            DeduplicatedResponses.StorageIdFor("0:|0:|0:|" + key));
        expires.ShouldBeInRange(before.AddSeconds(55), DateTimeOffset.UtcNow.AddSeconds(65));
    }

    [Fact]
    public async Task a_tenant_scope_needs_tenant_detection()
    {
        // The refusal is raised while the endpoint's handler is GENERATED (ScopeDeduplicationIdFrame cannot
        // find a tenant id variable), so assert it at the codegen surface. Driving it through a request
        // instead makes the test depend on whether the hosting environment installs an exception page: CI
        // runs Development, where this answers 500 and Alba's own assertion fires first.
        var ex = Should.Throw<InvalidHttpDeduplicationException>(() => compile("/deduplicated-response/tenant"));

        ex.Message.ShouldContain("tenant id detection");
    }

    [Fact]
    public async Task the_plain_deduplication_table_is_not_provisioned()
    {
        (await scalarAsync<long>(
                "select count(*) from information_schema.tables where table_schema = @id and table_name = 'wolverine_deduplication'",
                SchemaName))
            .ShouldBe(0);
    }

    [Fact]
    public async Task an_optional_key_left_out_runs_every_time()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("optional")).ToUrl("/deduplicated-response/optional");
            x.StatusCodeShouldBe(201);
        });
        await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("optional")).ToUrl("/deduplicated-response/optional");
            x.StatusCodeShouldBe(201);
        });

        DeduplicatedResponseEndpoints.Runs("optional").ShouldBe(2);
    }

    [Fact]
    public async Task the_key_can_come_from_another_header()
    {
        var key = Guid.NewGuid().ToString();

        async Task<IScenarioResult> post() => await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("other-header")).ToUrl("/deduplicated-response/other-header");
            x.WithRequestHeader("X-Request-Key", key);
            x.StatusCodeShouldBe(201);
        });

        var first = await post();
        var repeat = await post();

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        DeduplicatedResponseEndpoints.Runs("other-header").ShouldBe(1);
    }

    [Fact]
    public async Task a_successful_early_exit_from_middleware_releases_the_claim()
    {
        // Middleware answered 202 before the endpoint ran: nothing was done, so nothing may be held.
        var key = Guid.NewGuid().ToString();

        await postAsync(new DeduplicatedOrder(EarlyExitDeduplicatedResponseEndpoint.Early), key, 202,
            url: "/deduplicated-response/early-exit");
        await postAsync(new DeduplicatedOrder("after the early exit"), key, 201,
            url: "/deduplicated-response/early-exit");
    }

    [Fact]
    public async Task a_missing_resource_answered_with_204_is_replayed()
    {
        var key = Guid.NewGuid().ToString();

        async Task<IScenarioResult> get() => await theHost.Scenario(x =>
        {
            x.Get.Url("/deduplicated-response/maybe");
            x.WithRequestHeader("Idempotency-Key", key);
            x.StatusCodeShouldBe(204);
        });

        await get();
        await get();

        DeduplicatedResponseEndpoints.Runs("maybe").ShouldBe(1);
    }

    [Fact]
    public void a_response_that_is_not_system_text_json_is_refused()
    {
        // Same as a_tenant_scope_needs_tenant_detection: a codegen-time refusal, asserted where it is
        // raised rather than through a request whose surfacing depends on the hosting environment.
        var ex = Should.Throw<InvalidHttpDeduplicationException>(() => compile("/deduplicated-response/text"));

        ex.Message.ShouldContain("System.Text.Json");
    }

    [Fact]
    public void a_result_a_custom_writer_policy_writes_is_refused()
    {
        var ex = Should.Throw<InvalidHttpDeduplicationException>(() => compile("/deduplicated-response/custom-written-result"));

        ex.Message.ShouldContain("System.Text.Json");
    }

    [Fact]
    public async Task a_created_result_is_replayed_with_its_status_body_and_location()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("created-result");

        var first = await postAsync(request, key, 201, url: "/deduplicated-response/created-result");
        var repeat = await postAsync(request, key, 201, url: "/deduplicated-response/created-result");

        var body = await first.ReadAsTextAsync();
        body.ShouldNotBeNullOrEmpty();
        (await repeat.ReadAsTextAsync()).ShouldBe(body);

        var location = first.Context.Response.Headers.Location.ToString();
        location.ShouldStartWith("/deduplicated-response/orders/");
        repeat.Context.Response.Headers.Location.ToString().ShouldBe(location);

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Theory]
    [InlineData("/deduplicated-response/secret-resource")]
    [InlineData("/deduplicated-response/secret-result")]
    public async Task with_store_body_off_the_body_is_not_stored_and_a_repeat_gets_the_status_and_location(string url)
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("secret-" + key);

        var first = await postAsync(request, key, 201, url: url);
        (await first.ReadAsJsonAsync<DeduplicatedSecret>()).ShouldNotBeNull().Secret.ShouldNotBeNullOrEmpty();

        var location = first.Context.Response.Headers.Location.ToString();
        location.ShouldStartWith("/deduplicated-response/orders/");

        var store = (IReplayableDeduplicationStore)theHost.Services.GetRequiredService<IWolverineRuntime>().Storage;
        var anonymousUserScopedId = DeduplicatedResponses.StorageIdFor("0:|0:|0:|" + key);
        var claim = await store.FindAsync(anonymousUserScopedId, TestContext.Current.CancellationToken);

        var stored = claim.ShouldNotBeNull().Response.ShouldNotBeNull();
        stored.StatusCode.ShouldBe(201);
        stored.Location.ShouldBe(location);
        stored.Body.ShouldBeNull();

        var repeat = await postAsync(request, key, 201, url: url);

        (await repeat.ReadAsTextAsync()).ShouldBeEmpty();
        repeat.Context.Response.Headers.Location.ToString().ShouldBe(location);
        repeat.Context.Response.Headers["Idempotent-Replayed"].ToString().ShouldBe("true");

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task an_ok_result_is_replayed_as_its_value_was_written()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("ok-result");

        var first = await postAsync(request, key, 200, url: "/deduplicated-response/ok-result");
        var repeat = await postAsync(request, key, 200, url: "/deduplicated-response/ok-result");

        var body = await first.ReadAsTextAsync();
        body.ShouldContain("\"detail\"");
        (await repeat.ReadAsTextAsync()).ShouldBe(body);
        repeat.Context.Response.ContentType.ShouldBe(first.Context.Response.ContentType);

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task a_result_declared_as_object_is_replayed_as_the_json_it_was_written_as()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("object-result");

        var first = await postAsync(request, key, 200, url: "/deduplicated-response/object-result");
        var repeat = await postAsync(request, key, 200, url: "/deduplicated-response/object-result");

        var body = await first.ReadAsTextAsync();
        body.ShouldContain("\"location\"");
        (await repeat.ReadAsTextAsync()).ShouldBe(body);

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task a_no_content_result_is_replayed_with_no_body()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("no-content-result");

        await postAsync(request, key, 204, url: "/deduplicated-response/no-content-result");
        var repeat = await postAsync(request, key, 204, url: "/deduplicated-response/no-content-result");

        (await repeat.ReadAsTextAsync()).ShouldBeEmpty();
        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task an_accepted_result_is_replayed_with_its_location()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("accepted-result");

        var first = await postAsync(request, key, 202, url: "/deduplicated-response/accepted-result");
        var repeat = await postAsync(request, key, 202, url: "/deduplicated-response/accepted-result");

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        var location = first.Context.Response.Headers.Location.ToString();
        location.ShouldStartWith("/deduplicated-response/orders/");
        repeat.Context.Response.Headers.Location.ToString().ShouldBe(location);

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task the_success_arm_of_a_result_union_is_replayed()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("union-result");

        var first = await postAsync(request, key, 201, url: "/deduplicated-response/union-result");
        var repeat = await postAsync(request, key, 201, url: "/deduplicated-response/union-result");

        (await repeat.ReadAsTextAsync()).ShouldBe(await first.ReadAsTextAsync());
        repeat.Context.Response.Headers.Location.ToString()
            .ShouldBe(first.Context.Response.Headers.Location.ToString());

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task the_failure_arm_of_a_result_union_releases_the_claim()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder(DeduplicatedResponseEndpoints.Absent);

        await postAsync(request, key, 404, url: "/deduplicated-response/union-result");
        await postAsync(request, key, 404, url: "/deduplicated-response/union-result");

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(2);
    }

    [Fact]
    public async Task a_result_that_cannot_be_stored_keeps_the_claim_and_refuses_repeats()
    {
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("text-result");

        var first = await postAsync(request, key, 200, url: "/deduplicated-response/text-result");
        (await first.ReadAsTextAsync()).ShouldBe(request.Name);

        await postAsync(request, key, 409, url: "/deduplicated-response/text-result");

        DeduplicatedResponseEndpoints.Runs(request.Name).ShouldBe(1);
    }

    [Fact]
    public async Task a_replay_does_not_re_send_the_first_requests_cascaded_messages()
    {
        // PostOrder cascades a DeduplicatedOrderPlaced alongside its response. A replay writes the stored
        // body and returns from the claim frame, so it must never reach the endpoint -- and therefore must
        // never cascade a second time. Runs() already proves the endpoint body ran once; this proves nothing
        // was PUBLISHED twice, which is the half a client would actually feel.
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("cascade-once");

        var host = (IHost)theHost;

        var first = await host.TrackActivity()
            .WaitForMessageToBeReceivedAt<DeduplicatedOrderPlaced>(host)
            .ExecuteAndWaitAsync(_ => postAsync(request, key, 201));

        first.Sent.MessagesOf<DeduplicatedOrderPlaced>().Count().ShouldBe(1);

        var replay = await host.TrackActivity().ExecuteAndWaitAsync(_ => postAsync(request, key, 201));
        replay.Sent.MessagesOf<DeduplicatedOrderPlaced>().ShouldBeEmpty();

        // The 422 branch: a different body under the same key is refused on the claim, ahead of everything.
        var refused = await host.TrackActivity()
            .ExecuteAndWaitAsync(_ => postAsync(new DeduplicatedOrder("cascade-changed"), key, 422));
        refused.Sent.MessagesOf<DeduplicatedOrderPlaced>().ShouldBeEmpty();

        DeduplicatedResponseEndpoints.Runs("cascade-once").ShouldBe(1);
        DeduplicatedResponseEndpoints.Runs("cascade-changed").ShouldBe(0);
    }

    [Fact]
    public async Task the_response_is_recorded_before_it_is_written_and_before_messages_flush()
    {
        // Warm the route with a real request, then read the source it was built from.
        await postAsync(new DeduplicatedOrder("warm"), Guid.NewGuid().ToString(), 201);

        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var source = graph.Chains.Single(x => x.RoutePattern!.RawText == "/deduplicated-response/orders")
            .SourceCode.ShouldNotBeNull();

        var claim = source.IndexOf(".TryClaimAsync(", StringComparison.Ordinal);
        var handler = source.IndexOf(
            $"{nameof(DeduplicatedResponseEndpoints)}.{nameof(DeduplicatedResponseEndpoints.PostOrder)}(",
            StringComparison.Ordinal);
        var record = source.IndexOf(".RecordResponseAsync(", StringComparison.Ordinal);
        var write = source.IndexOf("WriteJsonAsync", StringComparison.Ordinal);
        var flush = source.IndexOf("FlushOutgoingMessagesAsync", StringComparison.Ordinal);

        claim.ShouldBeGreaterThan(-1, source);
        claim.ShouldBeLessThan(handler, source);
        handler.ShouldBeLessThan(record, source);
        record.ShouldBeLessThan(write, source);
        record.ShouldBeLessThan(flush, source);

        // Released only while unanswered, before a failure response and in the finally.
        source.ShouldContain(nameof(HttpHandler.ReleaseDeduplicatedResponseBeforeFailureResponse));
        source.ShouldContain(".ReleaseUnansweredAsync(");

        // Nothing from [Deduplicated].
        source.ShouldNotContain("IMessageDeduplicator");
    }

    [Fact]
    public async Task each_keyed_request_counts_one_outcome_against_its_route_template()
    {
        using var outcomes = new DeduplicationOutcomeListener(theHost);
        var key = Guid.NewGuid().ToString();
        const string url = "/deduplicated-response/endpoint/counted";

        await postAsync(new DeduplicatedOrder("counted"), key, 201, url: url);
        await postAsync(new DeduplicatedOrder("counted"), key, 201, url: url);
        await postAsync(new DeduplicatedOrder("changed"), key, 422, url: url);

        outcomes.On("/deduplicated-response/endpoint/{name}").ShouldBe(["claimed", "replayed", "mismatched"]);
        outcomes.All.ShouldAllBe(x => x.Method == "POST");
    }

    [Fact]
    public async Task a_repeat_while_the_first_request_is_still_running_counts_as_in_progress()
    {
        using var outcomes = new DeduplicationOutcomeListener(theHost);
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder(DeduplicatedResponseEndpoints.Slow);

        var first = postAsync(request, key, 201);
        await DeduplicatedResponseEndpoints.SlowRequestArrived.WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);

        try
        {
            await postAsync(request, key, 409);
        }
        finally
        {
            DeduplicatedResponseEndpoints.ReleaseSlowRequest();
        }

        await first;

        outcomes.On("/deduplicated-response/orders").ShouldBe(["in_progress", "claimed"]);
    }

    [Fact]
    public async Task a_request_without_a_key_counts_no_outcome()
    {
        using var outcomes = new DeduplicationOutcomeListener(theHost);

        await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("optional")).ToUrl("/deduplicated-response/optional");
            x.StatusCodeShouldBe(201);
        });

        outcomes.On("/deduplicated-response/optional").ShouldBeEmpty();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new DeduplicatedOrder("optional")).ToUrl("/deduplicated-response/optional");
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(201);
        });

        outcomes.On("/deduplicated-response/optional").ShouldBe(["claimed"]);
    }

    [Fact]
    public async Task a_first_request_that_fails_and_gives_its_claim_back_counts_no_outcome()
    {
        using var outcomes = new DeduplicationOutcomeListener(theHost);

        var answered = Guid.NewGuid().ToString();
        await postAsync(new DeduplicatedOrder(DeduplicatedResponseEndpoints.Missing), answered, 404);
        await postAsync(new DeduplicatedOrder("after the 404"), answered, 201);

        var thrown = Guid.NewGuid().ToString();
        await failingPostAsync(new DeduplicatedOrder(DeduplicatedResponseEndpoints.Throw), thrown);
        await postAsync(new DeduplicatedOrder("after the throw"), thrown, 201);

        outcomes.On("/deduplicated-response/orders").ShouldBe(["claimed", "claimed"]);
    }

    [Fact]
    public async Task a_repeat_of_a_claim_with_no_stored_response_counts_as_in_progress()
    {
        using var outcomes = new DeduplicationOutcomeListener(theHost);
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("counted-text-result");

        await postAsync(request, key, 200, url: "/deduplicated-response/text-result");
        await postAsync(request, key, 409, url: "/deduplicated-response/text-result");

        outcomes.On("/deduplicated-response/text-result").ShouldBe(["claimed", "in_progress"]);
    }

    [Fact]
    public async Task the_outcome_is_an_event_on_the_request_span()
    {
        using var spans = new DeduplicationOutcomeListener.RequestSpans();
        var key = Guid.NewGuid().ToString();
        var request = new DeduplicatedOrder("traced-" + key);

        async Task<string[]> eventsOf(DeduplicatedOrder body, int status)
        {
            var trace = ActivityTraceId.CreateRandom();

            await theHost.Scenario(x =>
            {
                x.Post.Json(body).ToUrl("/deduplicated-response/orders");
                x.WithRequestHeader("Idempotency-Key", key);
                x.WithRequestHeader("traceparent", DeduplicationOutcomeListener.RequestSpans.TraceParent(trace));
                x.StatusCodeShouldBe(status);
            });

            return await spans.DeduplicationEventsIn(trace);
        }

        (await eventsOf(request, 201)).ShouldBe([WolverineTracing.DeduplicationClaimed]);
        (await eventsOf(request, 201)).ShouldBe([WolverineTracing.DeduplicationReplayed]);
        (await eventsOf(new DeduplicatedOrder("other-" + key), 422)).ShouldBe([WolverineTracing.DeduplicationMismatched]);
    }

    /// <summary>
    /// Generates the endpoint's handler, which is where the declaration-time refusals above are raised.
    /// </summary>
    private void compile(string route)
    {
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.Chains.Single(x => x.RoutePattern!.RawText == route);

        chain.As<ICodeFile>().InitializeSynchronously(graph.Rules, graph, theHost.Services);
    }

    /// <summary>
    /// Posts a request the endpoint is expected to FAIL, tolerating either way that failure can reach a
    /// caller: propagated out of the test server, or turned into a 5xx by an exception-handling middleware
    /// (WebApplication installs the developer exception page when the environment is Development, which CI
    /// sets). Asserts only that it did not succeed.
    /// </summary>
    private async Task failingPostAsync(DeduplicatedOrder body, string key,
        string url = "/deduplicated-response/orders")
    {
        try
        {
            var result = await theHost.Scenario(x =>
            {
                x.Post.Json(body).ToUrl(url);
                x.WithRequestHeader("Idempotency-Key", key);
                x.IgnoreStatusCode();
            });

            result.Context.Response.StatusCode.ShouldBeGreaterThanOrEqualTo(500);
        }
        catch (InvalidOperationException)
        {
            // Propagated straight through the test server: no exception page is installed.
        }
    }

    private Task<IScenarioResult> postAsync(DeduplicatedOrder body, string key, int status,
        string url = "/deduplicated-response/orders", string? query = null, string? user = null)
        => theHost.Scenario(x =>
        {
            var send = x.Post.Json(body).ToUrl(url);
            if (query != null) send.QueryString(query.Split('=')[0], query.Split('=')[1]);

            x.WithRequestHeader("Idempotency-Key", key);

            if (user != null)
            {
                x.ConfigureHttpContext(c =>
                    c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "TestAuth")));
            }

            x.StatusCodeShouldBe(status);
        });

    private async Task<IScenarioResult> uploadAsync(string url, string key, string boundary, string fileName,
        byte[] file, HttpStatusCode status, string title = "Quarterly report")
    {
        var content = new MultipartFormDataContent(boundary);
        content.Add(new StringContent(title), "title");
        content.Add(new ByteArrayContent(file), "file", fileName);

        var result = await theHost.Scenario(x =>
        {
            x.Post.MultipartFormData(content).ToUrl(url);
            x.WithRequestHeader("Idempotency-Key", key);
            x.StatusCodeShouldBe(status);
        });

        // The boundary has to reach the endpoint unchanged, or a test of a new boundary proves nothing
        result.Context.Request.ContentType.ShouldNotBeNull().ShouldContain(boundary);

        return result;
    }

    private static async Task<T> scalarAsync<T>(string sql, string id)
    {
        var token = TestContext.Current.CancellationToken;

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(token);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        (await reader.ReadAsync(token)).ShouldBeTrue();

        return await reader.GetFieldValueAsync<T>(0, token);
    }
}

/// <summary>GH-6858. The host of <see cref="deduplicated_with_response" />, built once for the class</summary>
public class DeduplicatedWithResponseHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString,
                deduplicated_with_response.SchemaName);
            opts.Durability.EnableDeduplicatedResponses = true;
            opts.Durability.DeduplicationWindow = 1.Hours();

            opts.Discovery.DisableConventionalDiscovery();

            // The application assembly is cached process-wide; include this one explicitly.
            opts.Discovery.IncludeAssembly(typeof(deduplicated_with_response).Assembly);

            // The endpoint's cascaded DeduplicatedOrderPlaced needs a routed handler, or it is only ever
            // recorded as NoRoutes and a_replay_does_not_re_send... could not tell a send from a no-op.
            opts.Discovery.IncludeType<DeduplicatedOrderPlacedHandler>();
        });

        builder.Services.AddWolverineHttp();

        // No tenant id detection, deliberately -- see a_tenant_scope_needs_tenant_detection.
        Host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.AddResourceWriterPolicy<CustomAnswerWriterPolicy>();
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a [DeduplicatedWithResponse] test endpoint",
                    type => type != typeof(DeduplicatedResponseEndpoints) && type != typeof(EarlyExitDeduplicatedResponseEndpoint)
                            && type != typeof(MissingResourceDeduplicatedEndpoint)
                            && type != typeof(UploadDeduplicatedResponseEndpoints)));
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
    }
}

public record DeduplicatedOrder(string Name);

public record DeduplicatedOrderCreated(Guid Id) : CreationResponse($"/deduplicated-response/orders/{Id}");

public record DeduplicatedOrderPlaced(Guid Id);

public record DeduplicatedSecret(Guid Id, string Secret);

public record DeduplicatedSecretCreated(Guid Id, string Secret)
    : CreationResponse($"/deduplicated-response/orders/{Id}");

// Gives the cascaded DeduplicatedOrderPlaced somewhere to go, so a tracked session can actually count it
// (a message with no routes is only ever recorded as NoRoutes, never as sent). Body is irrelevant.
public class DeduplicatedOrderPlacedHandler
{
    public void Handle(DeduplicatedOrderPlaced _)
    {
    }
}

public static class DeduplicatedResponseEndpoints
{
    public const string Throw = "throw";
    public const string Missing = "missing";
    public const string Slow = "slow";
    public const string Absent = "absent";

    private static readonly Dictionary<string, int> _runs = new();
    private static TaskCompletionSource _slowArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource _slowReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task SlowRequestArrived => _slowArrived.Task;

    public static void ReleaseSlowRequest() => _slowReleased.TrySetResult();

    public static void Reset()
    {
        lock (_runs) _runs.Clear();
        _slowArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _slowReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static int Runs(string name)
    {
        lock (_runs) return _runs.GetValueOrDefault(name);
    }

    internal static void Count(string name)
    {
        lock (_runs) _runs[name] = _runs.GetValueOrDefault(name) + 1;
    }

    private static DeduplicatedOrderCreated run(DeduplicatedOrder request)
    {
        Count(request.Name);
        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }

    public static ProblemDetails Validate(DeduplicatedOrder request)
        => request.Name == Missing
            ? new ProblemDetails { Detail = "No such thing", Status = 404 }
            : WolverineContinue.NoProblems;

    // The cascaded message makes the chain flush, to check the order against.
    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/orders")]
    public static async Task<(DeduplicatedOrderCreated, DeduplicatedOrderPlaced)> PostOrder(DeduplicatedOrder request)
    {
        if (request.Name == Throw) throw new InvalidOperationException("The endpoint failed");

        if (request.Name == Slow)
        {
            _slowArrived.TrySetResult();
            await _slowReleased.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var created = run(request);
        return (created, new DeduplicatedOrderPlaced(created.Id));
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/elsewhere")]
    public static DeduplicatedOrderCreated PostElsewhere(DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.Endpoint)]
    [WolverinePost("/deduplicated-response/endpoint/{name}")]
    public static DeduplicatedOrderCreated PostEndpoint(string name, DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.User, WindowInSeconds = 60)]
    [WolverinePost("/deduplicated-response/windowed")]
    public static DeduplicatedOrderCreated PostWindowed(DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.Tenant)]
    [WolverinePost("/deduplicated-response/tenant")]
    public static DeduplicatedOrderCreated PostTenant(DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.User, Required = false)]
    [WolverinePost("/deduplicated-response/optional")]
    public static DeduplicatedOrderCreated PostOptional(DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.User, Key = "X-Request-Key")]
    [WolverinePost("/deduplicated-response/other-header")]
    public static DeduplicatedOrderCreated PostOtherHeader(DeduplicatedOrder request) => run(request);

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/text")]
    public static string PostText(DeduplicatedOrder request) => request.Name;

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/created-result")]
    public static Created<DeduplicatedOrderCreated> PostCreatedResult(DeduplicatedOrder request)
    {
        var created = run(request);
        return TypedResults.Created($"/deduplicated-response/orders/{created.Id}", created);
    }

    [DeduplicatedWithResponse(DeduplicationScope.User, StoreBody = false)]
    [WolverinePost("/deduplicated-response/secret-resource")]
    public static DeduplicatedSecretCreated PostSecretResource(DeduplicatedOrder request)
        => new(run(request).Id, Guid.NewGuid().ToString());

    #region sample_deduplicated_with_response_without_storing_the_body
    // The secret is in the first response and is never stored. A repeat gets the 201 and Location, with no body
    [DeduplicatedWithResponse(DeduplicationScope.User, StoreBody = false)]
    [WolverinePost("/deduplicated-response/secret-result")]
    public static Created<DeduplicatedSecret> PostSecretResult(DeduplicatedOrder request)
    {
        var created = run(request);
        return TypedResults.Created($"/deduplicated-response/orders/{created.Id}",
            new DeduplicatedSecret(created.Id, Guid.NewGuid().ToString()));
    }
    #endregion

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/ok-result")]
    public static Ok<DeduplicatedAnswer> PostOkResult(DeduplicatedOrder request)
    {
        Count(request.Name);
        return TypedResults.Ok<DeduplicatedAnswer>(new DetailedDeduplicatedAnswer(request.Name, Guid.NewGuid().ToString()));
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/custom-written-result")]
    public static Ok<CustomWrittenAnswer> PostCustomWrittenResult(DeduplicatedOrder request)
        => TypedResults.Ok(new CustomWrittenAnswer(request.Name));

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/object-result")]
    public static object PostObjectResult(DeduplicatedOrder request)
    {
        var created = run(request);
        return TypedResults.Created($"/deduplicated-response/orders/{created.Id}", created);
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/no-content-result")]
    public static NoContent PostNoContentResult(DeduplicatedOrder request)
    {
        Count(request.Name);
        return TypedResults.NoContent();
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/accepted-result")]
    public static Accepted<DeduplicatedOrderCreated> PostAcceptedResult(DeduplicatedOrder request)
    {
        var created = run(request);
        return TypedResults.Accepted($"/deduplicated-response/orders/{created.Id}", created);
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/union-result")]
    public static Results<Created<DeduplicatedOrderCreated>, NotFound> PostUnionResult(DeduplicatedOrder request)
    {
        if (request.Name == Absent)
        {
            Count(request.Name);
            return TypedResults.NotFound();
        }

        var created = run(request);
        return TypedResults.Created($"/deduplicated-response/orders/{created.Id}", created);
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/text-result")]
    public static IResult PostTextResult(DeduplicatedOrder request)
    {
        Count(request.Name);
        return TypedResults.Text(request.Name);
    }
}

public record DeduplicatedAnswer(string Name);

public record CustomWrittenAnswer(string Name);

// Takes over Ok<CustomWrittenAnswer> ahead of the built-in result writer, writing it as plain text
public class CustomAnswerWriterPolicy : IResourceWriterPolicy
{
    public bool TryApply(HttpChain chain)
    {
        if (chain.ResourceType != typeof(Ok<CustomWrittenAnswer>)) return false;

        var call = new MethodCall(typeof(CustomAnswerWriterPolicy), nameof(Write));
        call.Arguments[0] = chain.ResourceVariable ?? chain.Method.Creates.First();
        chain.Postprocessors.Add(call);
        return true;
    }

    public static Task Write(Ok<CustomWrittenAnswer> result, HttpContext context)
        => context.Response.WriteAsync(result.Value!.Name);
}

public record DetailedDeduplicatedAnswer(string Name, string Detail) : DeduplicatedAnswer(Name);

// Its own class: the Validate middleware above needs a body.
public static class MissingResourceDeduplicatedEndpoint
{
    [DeduplicatedWithResponse(DeduplicationScope.User), NoContentIfMissing]
    [WolverineGet("/deduplicated-response/maybe")]
    public static DeduplicatedOrderCreated? Get()
    {
        DeduplicatedResponseEndpoints.Count("maybe");
        return null;
    }
}

public static class UploadDeduplicatedResponseEndpoints
{
    public const string BufferedUrl = "/deduplicated-response/upload";
    public const string StreamedUrl = "/deduplicated-response/upload/stream";
    public const string FileWithFormValueUrl = "/deduplicated-response/upload/titled";
    public const string FormValueUrl = "/deduplicated-response/form/value";
    public const string FormTypeUrl = "/deduplicated-response/form/type";

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost(BufferedUrl)]
    public static DeduplicatedOrderCreated Post(IFormFile file)
    {
        DeduplicatedResponseEndpoints.Count(file.FileName);
        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost(StreamedUrl)]
    public static async Task<DeduplicatedOrderCreated> PostStream(MultipartReader reader,
        CancellationToken cancellation)
    {
        while (await reader.ReadNextSectionAsync(cancellation) is { } section)
        {
            if (ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) &&
                disposition.IsFileDisposition())
            {
                DeduplicatedResponseEndpoints.Count(disposition.FileName.Value!);
            }
        }

        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost(FileWithFormValueUrl)]
    public static DeduplicatedOrderCreated PostTitled(IFormFile file, [FromForm] string title)
    {
        DeduplicatedResponseEndpoints.Count(file.FileName);
        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost(FormValueUrl)]
    public static DeduplicatedOrderCreated PostFormValue([FromForm] string name)
    {
        DeduplicatedResponseEndpoints.Count(name);
        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost(FormTypeUrl)]
    public static DeduplicatedOrderCreated PostFormType([FromForm] DeduplicatedFormBody body)
    {
        DeduplicatedResponseEndpoints.Count(body.Name);
        return new DeduplicatedOrderCreated(Guid.NewGuid());
    }
}

public class DeduplicatedFormBody
{
    public string Name { get; set; } = string.Empty;
}

public static class EarlyExitDeduplicatedResponseEndpoint
{
    public const string Early = "early";

    public static IResult Before(DeduplicatedOrder request)
        => request.Name == Early ? Results.Accepted() : WolverineContinue.Result();

    [DeduplicatedWithResponse(DeduplicationScope.User)]
    [WolverinePost("/deduplicated-response/early-exit")]
    public static DeduplicatedOrderCreated Post(DeduplicatedOrder request) => new(Guid.NewGuid());
}
