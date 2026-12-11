# Sample Projects

The full set of Critter Stack sample applications lives in the
[CritterStackSamples](https://github.com/JasperFx/CritterStackSamples) repository, where each sample has its own
solution, tests and a README that walks through it. The Wolverine samples that used to be in the Wolverine codebase
moved there:

| Project | Description |
|---|---|
| [Quickstart](https://github.com/JasperFx/CritterStackSamples/tree/main/Quickstart) | The sample application in the quick start tutorial |
| [CQRSWithMarten](https://github.com/JasperFx/CritterStackSamples/tree/main/CQRSWithMarten) | Shows off the event sourcing integration between [Marten](https://martendb.io) and Wolverine |
| [InMemoryMediator](https://github.com/JasperFx/CritterStackSamples/tree/main/InMemoryMediator) | Wolverine with EF Core and Sql Server as a mediator inside an ASP.Net Core service, and as an in memory "command bus" for asynchronous processing (the old `CommandBus` sample is part of it now) |
| [OptimizedArtifactWorkflowSample](https://github.com/JasperFx/CritterStackSamples/tree/main/OptimizedArtifactWorkflowSample) | Using Wolverine's optimized workflow for pre-generating handler types |
| [OrderSagaSample](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderSagaSample) | Stateful sagas with Marten |
| [WebApiWithMarten](https://github.com/JasperFx/CritterStackSamples/tree/main/WebApiWithMarten) | Using Marten with Wolverine for ASP.Net Core web services |
| [EFCoreSample](https://github.com/JasperFx/CritterStackSamples/tree/main/EFCoreSample) | EF Core, Sql Server, and Wolverine.Http to integrate the Wolverine inbox/outbox |
| [Middleware](https://github.com/JasperFx/CritterStackSamples/tree/main/Middleware) | Building middleware for Wolverine handlers |
| [PingPong](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPong) | A classic "ping/pong" sample of sending messages between two Wolverine processes using the TCP transport |
| [PingPongWithRabbitMq](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithRabbitMq) | Another "ping/pong" sample, but this time using Rabbit MQ |
| [TodoWebService](https://github.com/JasperFx/CritterStackSamples/tree/main/TodoWebService) | Using Marten, Wolverine, and Wolverine.Http to build a simple ASP.Net Core service |
| [MultiTenantedTodoService](https://github.com/JasperFx/CritterStackSamples/tree/main/MultiTenantedTodoService) | Same as above, but this time with separate databases for each tenant |
| [IncidentService](https://github.com/JasperFx/CritterStackSamples/tree/main/IncidentService) | Use the full "Critter Stack" to build a CQRS architcture with event sourcing |
| [OrderManagement](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderManagement) | Distributed order-management sample with a retail client, orders service, and shared message contracts |
| [WolverineChat](https://github.com/JasperFx/CritterStackSamples/tree/main/WolverineChat) | Small SignalR chat application used by the SignalR transport documentation -- runs without any Docker dependencies |
| [PingPongWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpc) | Code-first **unary** gRPC -- walkthrough: [gRPC Samples / PingPongWithGrpc](/guide/grpc/samples#pingpongwithgrpc) |
| [PingPongWithGrpcStreaming](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpcStreaming) | Code-first **server streaming** gRPC -- walkthrough: [gRPC Samples / PingPongWithGrpcStreaming](/guide/grpc/samples#pingpongwithgrpcstreaming) |
| [GreeterCodeFirstGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterCodeFirstGrpc) | Code-first **generated implementation** gRPC -- `[ServiceContract]` interface registered with `IncludeCodeFirstContract<T>()`, no service class written, no Wolverine reference from the contracts project -- walkthrough: [gRPC Samples / GreeterCodeFirstGrpc](/guide/grpc/samples#greetercodefirstgrpc) |
| [GreeterProtoFirstGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterProtoFirstGrpc) | **Proto-first** gRPC (unary + server/client streaming + exception mapping) -- walkthrough: [gRPC Samples / GreeterProtoFirstGrpc](/guide/grpc/samples#greeterprotofirstgrpc) |
| [RacerWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/RacerWithGrpc) | Code-first **bidirectional streaming** gRPC -- walkthrough: [gRPC Samples / RacerWithGrpc](/guide/grpc/samples#racerwithgrpc) |
| [GreeterWithGrpcErrors](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterWithGrpcErrors) | Code-first gRPC with **rich error details** (FluentValidation → `BadRequest`, domain exceptions → `PreconditionFailure`) -- walkthrough: [gRPC Samples / GreeterWithGrpcErrors](/guide/grpc/samples#greeterwithgrpcerrors) |
| [ProgressTrackerWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/ProgressTrackerWithGrpc) | Code-first **server streaming + mid-stream cancellation** gRPC (generated implementation) -- walkthrough: [gRPC Samples / ProgressTrackerWithGrpc](/guide/grpc/samples#progresstrackerwithgrpc) |
| [OrderChainWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderChainWithGrpc) | Two Wolverine gRPC services chained via `AddWolverineGrpcClient<T>()` -- proves envelope-header propagation and typed-exception round-trip across a hop with no user plumbing. Walkthrough: [gRPC Samples / OrderChainWithGrpc](/guide/grpc/samples#orderchainwithgrpc) |
| [SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) | Sagas for the classic long running workflows (money transfer, trip booking with an undo stack, order approval, a billing subscription with [replacing timeouts](/guide/durability/sagas#replacing-earlier-timeouts)), written as Bobcat specifications |
| [EventSourcedSagas](https://github.com/JasperFx/CritterStackSamples/tree/main/EventSourcedSagas) | [Event-sourced sagas](/guide/durability/event-sourced-sagas) on Marten, Polecat and Fisher, written as Bobcat specifications |
| [SagaFaults](https://github.com/JasperFx/CritterStackSamples/tree/main/SagaFaults) | An order saga across two services that [hears about failed steps](/guide/durability/sagas#hearing-about-failed-steps) through `Fault<T>`, then [compensates](/guide/durability/sagas#compensating-failed-steps) them, and records its message history |
| [ProcessManagerViaHandlers](https://github.com/JasperFx/CritterStackSamples/tree/main/ProcessManagerViaHandlers) | The [process manager pattern](/guide/durability/marten/process-manager-via-handlers) built from plain handlers and Marten, with no saga base class |
| [FaultEventsAndEncryption](https://github.com/JasperFx/CritterStackSamples/tree/main/FaultEventsAndEncryption) | The configuration for publishing `Fault<T>` events when a message fails and for [message encryption](/guide/runtime/encryption), including how the two pair up (the old `FaultEventsDemo` and `EncryptionDemo` samples together) |
| [ConjoinedMultiTenantedEfCore](https://github.com/JasperFx/CritterStackSamples/tree/main/ConjoinedMultiTenantedEfCore) | Wolverine-managed conjoined EF Core multi-tenancy: many tenants in one database |
| [AspireWithRabbitMq](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithRabbitMq), [AspireWithKafka](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithKafka), [AspireWithLocalStack](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithLocalStack), [AspireWithPubsub](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithPubsub), [AspireWithPulsar](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithPulsar) | Wolverine services orchestrated with [.NET Aspire](/guide/aspire), one per broker (RabbitMQ, Kafka, LocalStack for SQS/SNS, the GCP Pub/Sub emulator, Pulsar). AspireWithRabbitMq also holds the hand-written service defaults project that used to be `AspireServiceDefaults` |

These samples are still in the Wolverine codebase:

| Project | Description |
|---|---|
| [ChaosSender](https://github.com/JasperFx/wolverine/tree/main/src/Samples/ChaosSender) | Exercises Wolverine's error-handling and durability under simulated faults, using Marten integration and RabbitMQ |
| [Diagnostics](https://github.com/JasperFx/wolverine/tree/main/src/Samples/Diagnostics) | Multi-project sample demonstrating Wolverine's CLI diagnostics (`describe`, `describe-routing`, codegen preview) |
| [KitchenSink](https://github.com/JasperFx/wolverine/tree/main/src/Samples/KitchenSink) | Split-service sample (email + issue services + shared contracts) showing Marten + RabbitMQ across multiple processes |
| [Bobcat](https://github.com/JasperFx/wolverine/tree/main/src/Samples/Bobcat) | A collection of "Critter Stack" applications with their specifications written with [Bobcat](/guide/testing-with-bobcat) |
| [GeneratedClientSample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/GeneratedClientSample) | A Wolverine.Http API with a client generated from its OpenAPI document, tested through Alba. Walkthrough: [Generated Clients](/guide/http/generated-clients) <!-- Jeremy to review --> |
| [TestHarness](https://github.com/JasperFx/wolverine/tree/main/src/Samples/TestHarness) | Testing a Wolverine.Http endpoint with Alba, with fakes swapped into the application's IoC container |
| [WolverineFSharpSample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/WolverineFSharpSample), [WolverineMartenFSharpSample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/WolverineMartenFSharpSample), [WolverineMartenAggregateFSharpSample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/WolverineMartenAggregateFSharpSample), [WolverineCosmosFSharpSample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/WolverineCosmosFSharpSample) | Wolverine applications written in [F#](/tutorials/fsharp): plain handlers, Marten documents, Marten event-sourced aggregates, and Cosmos DB with middleware |
