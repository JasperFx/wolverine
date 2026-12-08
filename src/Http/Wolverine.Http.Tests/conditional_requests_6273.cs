using Alba;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Shouldly;
using Wolverine.Attributes;
using WolverineWebApi;
using WolverineWebApi.Marten;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6273: conditional requests (ETag, If-None-Match, If-Match) outside the Marten streaming endpoints, opted into
// with [ConditionalRequest]
public class conditional_requests_6273 : IntegrationContext
{
    public conditional_requests_6273(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<VersionedNote> storeNoteAsync(int version = 3)
    {
        var note = new VersionedNote { Id = Guid.NewGuid().ToString(), Text = "first", Version = version };
        await using var session = Store.LightweightSession();
        session.Store(note);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return note;
    }

    [Fact]
    public async Task a_read_writes_the_etag_from_the_version()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Get.Url("/conditional/notes/" + note.Id);
            x.StatusCodeShouldBeOk();
            x.Header("ETag").SingleValueShouldEqual("\"3\"");
        });
    }

    #region sample_testing_if_none_match
    [Fact]
    public async Task a_matching_if_none_match_is_a_304()
    {
        var note = await storeNoteAsync();

        var result = await Scenario(x =>
        {
            x.Get.Url("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-None-Match", "\"3\"");
            x.StatusCodeShouldBe(304);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
    }
    #endregion

    [Fact]
    public async Task a_weak_or_listed_if_none_match_also_matches()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Get.Url("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-None-Match", "\"1\", W/\"3\"");
            x.StatusCodeShouldBe(304);
        });
    }

    [Fact]
    public async Task a_stale_if_none_match_gets_the_resource()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Get.Url("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-None-Match", "\"2\"");
            x.StatusCodeShouldBeOk();
            x.Header("ETag").SingleValueShouldEqual("\"3\"");
        });
    }

    [Fact]
    public async Task a_missing_entity_is_still_a_404()
    {
        await Scenario(x =>
        {
            x.Get.Url("/conditional/notes/" + Guid.NewGuid());
            x.WithRequestHeader("If-None-Match", "\"3\"");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task without_the_attribute_there_is_no_etag()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Get.Url($"/conditional/notes/{note.Id}/plain");
            x.WithRequestHeader("If-None-Match", "\"3\"");
            x.StatusCodeShouldBeOk();
            x.Header("ETag").ShouldNotBeWritten();
        });
    }

    #region sample_testing_if_match
    [Fact]
    public async Task a_matching_if_match_lets_the_write_through_and_returns_the_new_etag()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-Match", "\"3\"");
            x.StatusCodeShouldBeOk();
            x.Header("ETag").SingleValueShouldEqual("\"4\"");
        });
    }

    [Fact]
    public async Task a_stale_if_match_is_a_412()
    {
        var note = await storeNoteAsync();

        var result = await Scenario(x =>
        {
            x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-Match", "\"2\"");
            x.StatusCodeShouldBe(412);
            x.ContentTypeShouldBe("application/problem+json");
        });

        // Nothing was written
        await using var session = Store.QuerySession();
        (await session.LoadAsync<VersionedNote>(note.Id, TestContext.Current.CancellationToken))!.Text.ShouldBe("first");
    }
    #endregion

    [Fact]
    public async Task a_star_if_match_matches_an_existing_entity()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
            x.WithRequestHeader("If-Match", "*");
            x.StatusCodeShouldBeOk();
        });
    }

    [Fact]
    public async Task no_if_match_is_not_checked_unless_required()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
            x.StatusCodeShouldBeOk();
        });

        await Scenario(x =>
        {
            x.Put.Json(new EditNote("third")).ToUrl($"/conditional/notes/{note.Id}/strict");
            x.StatusCodeShouldBe(428);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Fact]
    public async Task an_aggregate_version_is_its_etag()
    {
        var result = await Scenario(x =>
        {
            x.Post.Json(new StartOrder(["Socks", "Shoes"])).ToUrl("/orders/create");
        });
        var status = await result.ReadAsJsonAsync<OrderStatus>();
        var id = status!.OrderId;

        await Scenario(x =>
        {
            x.Get.Url($"/conditional/orders/{id}");
            x.Header("ETag").SingleValueShouldEqual("\"1\"");
        });

        await Scenario(x =>
        {
            x.Post.Url($"/conditional/orders/{id}/ship");
            x.WithRequestHeader("If-Match", "\"0\"");
            x.StatusCodeShouldBe(412);
        });

        await Scenario(x =>
        {
            x.Post.Url($"/conditional/orders/{id}/ship");
            x.WithRequestHeader("If-Match", "\"1\"");
            x.StatusCodeShouldBe(204);
        });

        await Scenario(x =>
        {
            x.Get.Url($"/conditional/orders/{id}");
            x.Header("ETag").SingleValueShouldEqual("\"2\"");
        });
    }

    [Fact]
    public async Task a_named_version_member()
    {
        await Scenario(x =>
        {
            x.Get.Url("/conditional/reports/weekly");
            x.Header("ETag").SingleValueShouldEqual("\"42\"");
        });
    }

    [Fact]
    public void reads_document_the_304_and_if_none_match()
    {
        EndpointFor("/conditional/notes/{id}").Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()
            .ShouldContain(x => x.StatusCode == 304);

        var (_, operation) = FindOpenApiDocument(OperationType.Get, "/conditional/notes/{id}");
        operation.Parameters!.ShouldContain(x => x.Name == "If-None-Match" && x.In == ParameterLocation.Header);
    }

    [Fact]
    public void writes_document_the_412_428_and_if_match()
    {
        var produces = EndpointFor("/conditional/notes/{id}/strict").Metadata
            .GetOrderedMetadata<IProducesResponseTypeMetadata>();
        produces.ShouldContain(x => x.StatusCode == 412 && x.Type == typeof(ProblemDetails));
        produces.ShouldContain(x => x.StatusCode == 428 && x.Type == typeof(ProblemDetails));

        var (_, operation) = FindOpenApiDocument(OperationType.Put, "/conditional/notes/{id}/strict");
        operation.Parameters!.ShouldContain(x => x.Name == "If-Match" && x.In == ParameterLocation.Header && x.Required);
    }
}

// The application wide switch, and the startup failure for an explicit [ConditionalRequest] with no version member
public class conditional_requests_globally_6273
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType, bool onAllEndpoints)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(conditional_requests_globally_6273).Assembly;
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

            if (onAllEndpoints)
            {
                #region sample_conditional_requests_on_all_endpoints
                // Every endpoint whose resource, entity or aggregate has a version member
                opts.ConditionalRequestsOnAllEndpoints = true;
                #endregion
            }
        }));
    }

    [Fact]
    public async Task every_versioned_resource_gets_an_etag()
    {
        await using var host = await startHostAsync(typeof(GlobalConditionalEndpoints), true);

        await host.Scenario(x =>
        {
            x.Get.Url("/global-conditional/versioned");
            x.Header("ETag").SingleValueShouldEqual("\"7\"");
        });

        await host.Scenario(x =>
        {
            x.Get.Url("/global-conditional/versioned");
            x.WithRequestHeader("If-None-Match", "\"7\"");
            x.StatusCodeShouldBe(304);
        });

        // No version member, nothing happens
        await host.Scenario(x =>
        {
            x.Get.Url("/global-conditional/plain");
            x.Header("ETag").ShouldNotBeWritten();
        });
    }

    [Fact]
    public async Task off_by_default()
    {
        await using var host = await startHostAsync(typeof(GlobalConditionalEndpoints), false);

        await host.Scenario(x =>
        {
            x.Get.Url("/global-conditional/versioned");
            x.WithRequestHeader("If-None-Match", "\"7\"");
            x.StatusCodeShouldBeOk();
            x.Header("ETag").ShouldNotBeWritten();
        });
    }

    [Fact]
    public async Task an_explicit_attribute_without_a_version_member_fails_at_startup()
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await startHostAsync(typeof(UnversionedConditionalEndpoint), false);
        });

        var message = ex.ToString();
        message.ShouldContain("[ConditionalRequest]");
        message.ShouldContain("no version member");
    }
}

public record VersionedThing(string Name, int Version);
public record UnversionedThing(string Name);

[WolverineIgnore]
public static class GlobalConditionalEndpoints
{
    [WolverineGet("/global-conditional/versioned")]
    public static VersionedThing GetVersioned() => new("thing", 7);

    [WolverineGet("/global-conditional/plain")]
    public static UnversionedThing GetPlain() => new("thing");
}

[WolverineIgnore]
public static class UnversionedConditionalEndpoint
{
    [ConditionalRequest]
    [WolverineGet("/global-conditional/unversioned")]
    public static UnversionedThing Get() => new("thing");
}
