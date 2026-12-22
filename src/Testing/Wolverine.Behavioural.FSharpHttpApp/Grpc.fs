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

[<ServiceContract; WolverineGrpcService>]
type IGreeterService =
    /// Unary: forwarded to IMessageBus.InvokeAsync<GreetReply>
    abstract Greet: request: GreetRequest * context: CallContext -> Task<GreetReply>

    /// Server streaming: forwarded to IMessageBus.StreamAsync<GreetReply>
    abstract GreetMany: request: GreetManyRequest * context: CallContext -> IAsyncEnumerable<GreetReply>

    /// Client streaming: forwarded to IMessageBus.StreamAsync<GreetRequest, GreetingSummary>
    abstract CollectGreetings: requests: IAsyncEnumerable<GreetRequest> * context: CallContext -> Task<GreetingSummary>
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
