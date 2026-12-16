using Alba;
using Marten;
using Microsoft.OpenApi;
using Shouldly;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;
using WolverineWebApi;
using WolverineWebApi.Marten;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests.Marten;

/// <summary>
///     GH-6647. An endpoint whose first (or only) return value is one of Wolverine's non-body types --
///     <see cref="EventsToAppend" />, a store's <c>Events</c>, <see cref="OutgoingMessages" />, any
///     <see cref="ISideEffect" />, any storage action -- answers 204 No Content with no response body, exactly
///     as if it were marked <see cref="EmptyResponseAttribute" />, and its OpenAPI operation documents a 204
///     with no content and no 200.
/// </summary>
public class inferred_empty_response_6647 : IntegrationContext
{
    public inferred_empty_response_6647(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<Guid> startOrder()
    {
        var result = await Scenario(x =>
        {
            x.Post.Json(new StartOrder(["Socks", "Shoes", "Shirt"])).ToUrl("/orders/create");
        });

        return (await result.ReadAsJsonAsync<OrderStatus>())!.OrderId;
    }

    private async Task<Order> loadOrder(Guid orderId)
    {
        await using var session = Store.LightweightSession();
        var order = await session.Events.AggregateStreamAsync<Order>(orderId,
            token: TestContext.Current.CancellationToken);
        order.ShouldNotBeNull();
        return order;
    }

    private void assertEmptyResponseDocumented(string path)
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Post, path);
        var responses = operation.Responses!;

        responses.Keys.ShouldContain("204");
        responses.Keys.ShouldNotContain("200");
        (responses["204"].Content?.Count ?? 0).ShouldBe(0);
    }

    [Theory]
    [InlineData("/empty-inferred/events-to-append")]
    [InlineData("/empty-inferred/marten-events")]
    [InlineData("/empty-inferred/events-and-messages")]
    [InlineData("/empty-inferred/outgoing")]
    [InlineData("/empty-inferred/side-effect")]
    [InlineData("/empty-inferred/storage-action")]
    [InlineData("/empty-inferred/marten-op")]
    [InlineData("/empty-inferred/explicit")]
    public void the_chain_has_no_response_body(string path)
    {
        var chain = HttpChains.ChainFor("POST", path);
        chain.ShouldNotBeNull();

        chain.NoContent.ShouldBeTrue();
        chain.ResourceType.ShouldBe(typeof(void));
    }

    [Theory]
    [InlineData("/empty-inferred/events-to-append")]
    [InlineData("/empty-inferred/marten-events")]
    [InlineData("/empty-inferred/events-and-messages")]
    [InlineData("/empty-inferred/outgoing")]
    [InlineData("/empty-inferred/side-effect")]
    [InlineData("/empty-inferred/storage-action")]
    [InlineData("/empty-inferred/marten-op")]
    [InlineData("/empty-inferred/explicit")]
    public void open_api_documents_204_with_no_body(string path)
    {
        assertEmptyResponseDocumented(path);
    }

    [Theory]
    [InlineData("/empty-inferred/events-to-append")]
    [InlineData("/empty-inferred/marten-events")]
    [InlineData("/empty-inferred/events-and-messages")]
    public void open_api_matches_the_explicit_empty_response_endpoint(string path)
    {
        // Same [WriteModel]/[WriteAggregate] shape, same responses: inferring the empty response documents
        // exactly what [EmptyResponse] documents
        var (_, explicitOperation) = FindOpenApiDocument(OperationType.Post, "/empty-inferred/explicit");
        var (_, inferred) = FindOpenApiDocument(OperationType.Post, path);

        inferred.Responses!.Keys.OrderBy(x => x)
            .ShouldBe(explicitOperation.Responses!.Keys.OrderBy(x => x));
    }

    [Fact]
    public async Task events_to_append_answers_204_and_appends_the_events()
    {
        var orderId = await startOrder();

        var result = await Scenario(x =>
        {
            x.Post.Json(new MarkItemsReadyInferred(orderId, ["Socks", "Shoes"])).ToUrl("/empty-inferred/events-to-append");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        var order = await loadOrder(orderId);
        order.Items["Socks"].Ready.ShouldBeTrue();
        order.Items["Shoes"].Ready.ShouldBeTrue();
        order.Items["Shirt"].Ready.ShouldBeFalse();
    }

    [Fact]
    public async Task marten_events_answers_204_and_appends_the_events()
    {
        var orderId = await startOrder();

        var result = await Scenario(x =>
        {
            x.Post.Json(new MarkItemsReadyWithMartenEvents(orderId, ["Shirt"])).ToUrl("/empty-inferred/marten-events");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        var order = await loadOrder(orderId);
        order.Items["Shirt"].Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task events_then_messages_answers_204_appends_and_cascades()
    {
        var orderId = await startOrder();

        var (tracked, result) = await TrackedHttpCall(x =>
        {
            x.Post.Json(new MarkItemsReadyAndNotify(orderId, ["Shoes"])).ToUrl("/empty-inferred/events-and-messages");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
        tracked.Sent.SingleMessage<HttpMessage1>().Name.ShouldBe("ready");

        var order = await loadOrder(orderId);
        order.Items["Shoes"].Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task outgoing_messages_answers_204_and_cascades_the_messages()
    {
        var (tracked, result) = await TrackedHttpCall(x =>
        {
            x.Post.Json(new SendInferredOutgoing("inferred")).ToUrl("/empty-inferred/outgoing");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
        tracked.Sent.SingleMessage<HttpMessage1>().Name.ShouldBe("inferred");
    }

    [Fact]
    public async Task a_side_effect_answers_204_and_runs()
    {
        var name = Guid.NewGuid().ToString();

        var result = await Scenario(x =>
        {
            x.Post.Json(new RunInferredSideEffect(name)).ToUrl("/empty-inferred/side-effect");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
        RecordingSideEffect.Executed.ShouldContain(name);
    }

    [Fact]
    public async Task a_storage_action_answers_204_and_stores_the_entity()
    {
        var id = Guid.NewGuid();

        var result = await Scenario(x =>
        {
            x.Post.Json(new InsertInferredEmptyDoc(id, "inserted")).ToUrl("/empty-inferred/storage-action");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        await using var session = Store.LightweightSession();
        (await session.LoadAsync<InferredEmptyDoc>(id, TestContext.Current.CancellationToken))!
            .Name.ShouldBe("inserted");
    }

    [Fact]
    public async Task a_marten_op_answers_204_and_stores_the_document()
    {
        var id = Guid.NewGuid();

        var result = await Scenario(x =>
        {
            x.Post.Json(new StoreInferredEmptyDoc(id, "stored")).ToUrl("/empty-inferred/marten-op");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        await using var session = Store.LightweightSession();
        (await session.LoadAsync<InferredEmptyDoc>(id, TestContext.Current.CancellationToken))!
            .Name.ShouldBe("stored");
    }

    [Fact]
    public async Task explicit_empty_response_still_answers_204()
    {
        var orderId = await startOrder();

        var result = await Scenario(x =>
        {
            x.Post.Json(new MarkItemsReadyExplicitly(orderId, ["Socks"])).ToUrl("/empty-inferred/explicit");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        var order = await loadOrder(orderId);
        order.Items["Socks"].Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task a_body_first_is_still_the_response_and_the_events_are_still_appended()
    {
        var orderId = await startOrder();

        var result = await Scenario(x =>
        {
            x.Post.Json(new MarkItemsReadyWithBody(orderId, ["Shirt"])).ToUrl("/empty-inferred/body-first");
            x.StatusCodeShouldBe(200);
        });

        (await result.ReadAsJsonAsync<OrderStatus>())!.OrderId.ShouldBe(orderId);

        var order = await loadOrder(orderId);
        order.Items["Shirt"].Ready.ShouldBeTrue();

        var chain = HttpChains.ChainFor("POST", "/empty-inferred/body-first");
        chain!.NoContent.ShouldBeFalse();
        chain.ResourceType.ShouldBe(typeof(OrderStatus));

        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/empty-inferred/body-first");
        operation.Responses!.Keys.ShouldContain("200");
        operation.Responses.Keys.ShouldNotContain("204");
        operation.Responses["200"].Content!.Keys.ShouldContain("application/json");
    }
}
