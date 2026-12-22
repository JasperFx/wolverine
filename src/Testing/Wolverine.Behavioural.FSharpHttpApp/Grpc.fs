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
open Wolverine.Grpc

// GH-6887. A code-first gRPC service written in F#: the contract and its messages, and the Wolverine handlers behind
// them. Wolverine generates the class that implements the contract, written as F# by `codegen write --language fsharp`.
// [<CLIMutable>] gives protobuf-net the parameterless constructor and settable properties it serializes through

// begin-snippet: sample_fsharp_code_first_grpc_contract
[<CLIMutable; ProtoContract>]
type GreetRequest = { [<ProtoMember(1)>] Name: string }

[<CLIMutable; ProtoContract>]
type GreetManyRequest =
    { [<ProtoMember(1)>] Name: string
      [<ProtoMember(2)>] Count: int }

[<CLIMutable; ProtoContract>]
type GreetReply = { [<ProtoMember(1)>] Message: string }

[<CLIMutable; ProtoContract>]
type GreetingSummary =
    { [<ProtoMember(1)>] Count: int
      [<ProtoMember(2)>] Names: string }

/// GH-6893: asks the service which tenant the call was made for
[<CLIMutable; ProtoContract>]
type WhoAmIRequest = { [<ProtoMember(1)>] Caller: string }

[<CLIMutable; ProtoContract>]
type WhoAmIReply = { [<ProtoMember(1)>] Tenant: string }

/// GH-6893: a call guarded by [Deduplicated], claimed on the idempotency-key request metadata
[<CLIMutable; ProtoContract>]
type ReserveSeatRequest = { [<ProtoMember(1)>] Seat: string }

[<CLIMutable; ProtoContract>]
type ReserveSeatReply = { [<ProtoMember(1)>] Seat: string }

[<ServiceContract; WolverineGrpcService>]
type IGreeterService =
    /// Unary: forwarded to IMessageBus.InvokeAsync<GreetReply>
    abstract Greet: request: GreetRequest * context: CallContext -> Task<GreetReply>

    /// Server streaming: forwarded to IMessageBus.StreamAsync<GreetReply>
    abstract GreetMany: request: GreetManyRequest * context: CallContext -> IAsyncEnumerable<GreetReply>

    /// Client streaming: forwarded to IMessageBus.StreamAsync<GreetRequest, GreetingSummary>
    abstract CollectGreetings: requests: IAsyncEnumerable<GreetRequest> * context: CallContext -> Task<GreetingSummary>

    /// GH-6893: the tenant Wolverine detected from the call's metadata, which it puts on the message it invokes
    abstract WhoAmI: request: WhoAmIRequest * context: CallContext -> Task<WhoAmIReply>

    /// GH-6893: a second call with the same idempotency-key is refused with AlreadyExists
    [<Wolverine.Attributes.Deduplicated>]
    abstract ReserveSeat: request: ReserveSeatRequest * context: CallContext -> Task<ReserveSeatReply>
// end-snippet

// begin-snippet: sample_fsharp_grpc_handlers
type GreetHandler =
    /// Refuses the call with this status before the handler runs; a null Status? lets it through
    static member Validate(request: GreetRequest) : Nullable<Status> =
        if String.IsNullOrWhiteSpace request.Name then
            Nullable(Status(StatusCode.InvalidArgument, "A name is required"))
        else
            Nullable()

    static member Handle(request: GreetRequest) : GreetReply = { Message = $"Hello, {request.Name}" }

type GreetManyHandler =
    static member Handle(request: GreetManyRequest) : IAsyncEnumerable<GreetReply> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in 1 .. request.Count -> { Message = $"Hello {i}, {request.Name}" } })

type CollectGreetingsHandler =
    static member Handle(requests: IAsyncEnumerable<GreetRequest>, cancellation: CancellationToken) : Task<GreetingSummary> =
        task {
            let! all = AsyncEnumerable.ToListAsync(requests, cancellation)
            return { Count = all.Count; Names = all |> Seq.map (fun x -> x.Name) |> String.concat "," }
        }
// end-snippet

/// GH-6893: answers with the tenant id the generated F# detected and set on the bus
type WhoAmIHandler =
    static member Handle(request: WhoAmIRequest, envelope: Wolverine.Envelope) : WhoAmIReply =
        { Tenant = if isNull envelope.TenantId then "none" else envelope.TenantId }

/// GH-6893
type ReserveSeatHandler =
    static member Handle(request: ReserveSeatRequest) : ReserveSeatReply =
        HttpSink.record $"reserved {request.Seat}"
        { Seat = request.Seat }

/// GH-6893: the claims behind [Deduplicated], kept in memory. A durable message store supplies one in an application
type InMemoryDeduplicator() =
    let claimed = HashSet<string>()

    interface Wolverine.Persistence.IMessageDeduplicator with
        member _.TryClaimAsync(deduplicationId: string, _marker: Type, _cancellation: CancellationToken) =
            lock claimed (fun () -> ValueTask<bool>(claimed.Add deduplicationId))

        member _.ReleaseAsync(deduplicationId: string, _marker: Type, _cancellation: CancellationToken) =
            lock claimed (fun () -> claimed.Remove deduplicationId |> ignore)
            ValueTask.CompletedTask
