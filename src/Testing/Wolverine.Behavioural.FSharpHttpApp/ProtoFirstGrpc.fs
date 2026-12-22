namespace WolverineBehaviouralFSharpHttpApp

open System
open System.Collections.Generic
open System.Linq
open System.ServiceModel
open System.Threading
open System.Threading.Tasks
open Grpc.Core
open ProtoBuf
open ProtoBuf.Grpc
open Wolverine
open Wolverine.Attributes
open Wolverine.Grpc
open WolverineBehaviouralFSharpGrpcProtos

// GH-6895. A proto-first gRPC service and a hand-written one in an F# application. Grpc.Tools writes the base classes and
// messages of a .proto file as C# only, so inventory.proto lives in a small C# project
// (Wolverine.Behavioural.FSharpGrpcProtos) that this app references. Everything else is F#: the stub, the handlers, and
// the wrapper Wolverine generates around the stub, written as F# by `codegen write --language fsharp`

// begin-snippet: sample_fsharp_proto_first_grpc_service
/// The proto-first stub: abstract, over the base class Grpc.Tools generated in the C# project. Wolverine generates the
/// subclass that overrides each RPC and forwards it to the message bus
[<AbstractClass; WolverineGrpcService>]
type InventoryGrpcStub() =
    inherit Inventory.InventoryBase()

/// Unary: IMessageBus.InvokeAsync<StockReply>. The reply carries the tenant detected from the call's metadata
type CheckStockHandler =
    static member Handle(request: StockRequest, envelope: Envelope) : StockReply =
        StockReply(Sku = request.Sku, OnHand = 7, Tenant = (if isNull envelope.TenantId then "none" else envelope.TenantId))

/// Server streaming: IMessageBus.StreamAsync<StockReply>, written to the response stream
type WatchStockHandler =
    static member Handle(request: WatchRequest) : IAsyncEnumerable<StockReply> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in 1 .. request.Count -> StockReply(Sku = request.Sku, OnHand = i) })

/// Client streaming: the request stream as an IAsyncEnumerable<ItemRequest>, IMessageBus.StreamAsync<ItemRequest, CountReply>
type CountItemsHandler =
    static member Handle(requests: IAsyncEnumerable<ItemRequest>, cancellation: CancellationToken) : Task<CountReply> =
        task {
            let! all = AsyncEnumerable.ToListAsync(requests, cancellation)
            return CountReply(Count = all.Count, Skus = (all |> Seq.map (fun x -> x.Sku) |> String.concat ","))
        }

/// Bidirectional streaming: each request in turn through IMessageBus.StreamAsync<StockReply>
type ExchangeHandler =
    static member Handle(request: ExchangeRequest) : IAsyncEnumerable<StockReply> =
        AsyncEnumerable.ToAsyncEnumerable(
            seq {
                StockReply(Sku = $"{request.Sku}-in", OnHand = 1)
                StockReply(Sku = $"{request.Sku}-out", OnHand = 0)
            })
// end-snippet

/// A second proto-first service, every call of which is deduplicated on its idempotency-key metadata
[<AbstractClass; WolverineGrpcService; Deduplicated>]
type LedgerGrpcStub() =
    inherit Ledger.LedgerBase()

type PostEntryHandler =
    static member Handle(request: PostRequest) : PostReply =
        HttpSink.record $"posted {request.Entry}"
        PostReply(Entry = request.Entry)

// begin-snippet: sample_fsharp_hand_written_grpc_service
[<CLIMutable; ProtoContract>]
type QuoteRequest = { [<ProtoMember(1)>] Item: string }

[<CLIMutable; ProtoContract>]
type QuoteManyRequest =
    { [<ProtoMember(1)>] Item: string
      [<ProtoMember(2)>] Count: int }

[<CLIMutable; ProtoContract>]
type QuoteReply =
    { [<ProtoMember(1)>] Item: string
      [<ProtoMember(2)>] Price: int
      [<ProtoMember(3)>] Tenant: string }

[<CLIMutable; ProtoContract>]
type OrderRequest = { [<ProtoMember(1)>] Item: string }

[<CLIMutable; ProtoContract>]
type OrderReply = { [<ProtoMember(1)>] Item: string }

/// A [ServiceContract] with no [WolverineGrpcService] of its own: the class below implements it by hand
[<ServiceContract>]
type IPricingService =
    abstract Quote: request: QuoteRequest * context: CallContext -> Task<QuoteReply>

    abstract QuoteMany: request: QuoteManyRequest * context: CallContext -> IAsyncEnumerable<QuoteReply>

    /// A second call with the same idempotency-key is refused with AlreadyExists
    [<Deduplicated>]
    abstract Order: request: OrderRequest * context: CallContext -> Task<OrderReply>

/// The hand-written service. Wolverine generates a wrapper that implements the same contract, runs the Validate hook
/// and the tenant detection, and delegates each call to this class, resolved from the request's services
type PricingGrpcService(messageContext: IMessageContext) =
    /// Refuses a Quote before the service runs; a null Status? lets it through
    static member Validate(request: QuoteRequest) : Nullable<Status> =
        if String.IsNullOrWhiteSpace request.Item then
            Nullable(Status(StatusCode.InvalidArgument, "An item is required"))
        else
            Nullable()

    interface IPricingService with
        member _.Quote(request, _context) =
            let tenant = if isNull messageContext.TenantId then "none" else messageContext.TenantId
            Task.FromResult { Item = request.Item; Price = 42; Tenant = tenant }

        member _.QuoteMany(request, _context) =
            AsyncEnumerable.ToAsyncEnumerable(
                seq { for i in 1 .. request.Count -> { Item = request.Item; Price = i; Tenant = "" } })

        member _.Order(request, _context) =
            HttpSink.record $"ordered {request.Item}"
            Task.FromResult { OrderReply.Item = request.Item }
// end-snippet
