using System.ServiceModel;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Grpc;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace Wolverine.Grpc.Tests.Deduplication;

/// <summary>
///     GH-6759 and GH-6760. A unary call whose handler ran and committed its work, but gave no response, reached the
///     caller as grpc-dotnet's <c>Cancelled: No message returned from method.</c>, and so did a repeat a
///     <c>[Deduplicated]</c> handler discarded. A client that retries a cancelled call does the work again. A missing
///     saga reached the caller as <c>Internal</c>.
/// </summary>
[Collection(GrpcDeduplicationTestsCollection.Name)]
public class grpc_calls_without_a_response_6759 : IAsyncLifetime
{
    private DeduplicationGrpcHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        NoResponseHandler.Handled = 0;
        DeduplicatedOrderHandler.Placed.Clear();

        _host = await DeduplicationGrpcHost.StartAsync(opts =>
        {
            opts.Discovery.IncludeType(typeof(NoResponseHandler));
            opts.Discovery.IncludeType(typeof(DeduplicatedOrderHandler));
            opts.Discovery.IncludeType(typeof(GrpcShippingSaga));
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task a_handler_that_gives_no_response_answers_internal_not_cancelled()
    {
        var client = _host.CreateClient<INoResponseService>();

        var exception = await Should.ThrowAsync<RpcException>(() =>
            client.Take(new NoResponseRequest { Text = "hello" }));

        exception.StatusCode.ShouldBe(StatusCode.Internal);
        exception.Status.Detail.ShouldContain(nameof(NoResponseRequest));
        exception.Status.Detail.ShouldContain(nameof(NoResponseReply));

        // The handler ran, which is why a Cancelled the client might retry was wrong
        NoResponseHandler.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task a_repeat_a_deduplicated_handler_discards_answers_already_exists()
    {
        var client = _host.CreateClient<INoResponseService>();

        var reply = await client.Place(new DeduplicatedOrderRequest { Key = "order-1" });
        reply.Key.ShouldBe("order-1");

        var exception = await Should.ThrowAsync<RpcException>(() =>
            client.Place(new DeduplicatedOrderRequest { Key = "order-1" }));

        exception.StatusCode.ShouldBe(StatusCode.AlreadyExists);
        exception.Status.Detail.ShouldContain("duplicate");

        DeduplicatedOrderHandler.Placed.ShouldBe(["order-1"]);
    }

    [Fact]
    public async Task a_new_key_after_a_discarded_repeat_still_gets_its_response()
    {
        var client = _host.CreateClient<INoResponseService>();

        await client.Place(new DeduplicatedOrderRequest { Key = "order-2" });
        await Should.ThrowAsync<RpcException>(() => client.Place(new DeduplicatedOrderRequest { Key = "order-2" }));

        var reply = await client.Place(new DeduplicatedOrderRequest { Key = "order-3" });
        reply.Key.ShouldBe("order-3");
    }

    [Fact]
    public async Task a_call_for_a_saga_that_does_not_exist_answers_not_found()
    {
        var client = _host.CreateClient<INoResponseService>();

        var exception = await Should.ThrowAsync<RpcException>(() =>
            client.Ship(new ShipGrpcOrder { OrderId = "none" }));

        exception.StatusCode.ShouldBe(StatusCode.NotFound);
        exception.Status.Detail.ShouldContain("none");
    }
}

[ServiceContract]
[WolverineGrpcService]
public interface INoResponseService
{
    Task<NoResponseReply> Take(NoResponseRequest request, CallContext context = default);

    Task<DeduplicatedOrderReply> Place(DeduplicatedOrderRequest request, CallContext context = default);

    Task<GrpcOrderShipped> Ship(ShipGrpcOrder request, CallContext context = default);
}

[ProtoContract]
public class NoResponseRequest
{
    [ProtoMember(1)] public string Text { get; set; } = "";
}

[ProtoContract]
public class NoResponseReply;

public static class NoResponseHandler
{
    public static int Handled;

    // Succeeds, and gives no NoResponseReply
    public static void Handle(NoResponseRequest request) => Interlocked.Increment(ref Handled);
}

[ProtoContract]
public class DeduplicatedOrderRequest
{
    [ProtoMember(1)] public string Key { get; set; } = "";
}

[ProtoContract]
public class DeduplicatedOrderReply
{
    [ProtoMember(1)] public string Key { get; set; } = "";
}

public static class DeduplicatedOrderHandler
{
    public static readonly List<string> Placed = [];

    // Deduplicated on the handler, not on the gRPC method: a repeat is discarded and InvokeAsync<T>() returns null
    [Deduplicated(ValueSource.InputMember, nameof(DeduplicatedOrderRequest.Key))]
    public static DeduplicatedOrderReply Handle(DeduplicatedOrderRequest request)
    {
        lock (Placed)
        {
            Placed.Add(request.Key);
        }

        return new DeduplicatedOrderReply { Key = request.Key };
    }
}

[ProtoContract]
public class ShipGrpcOrder
{
    [SagaIdentity, ProtoMember(1)] public string OrderId { get; set; } = "";
}

[ProtoContract]
public class GrpcOrderShipped;

public record StartGrpcShipping(string OrderId);

public class GrpcShippingSaga : Saga
{
    public string? Id { get; set; }

    public static GrpcShippingSaga Start(StartGrpcShipping command) => new() { Id = command.OrderId };

    public GrpcOrderShipped Handle(ShipGrpcOrder command) => new();
}
