# Error Handling

Wolverine's gRPC adapter has two layers of error conversion:

1. A **default mapping table** (always on) that translates common .NET exceptions to the matching
   gRPC `StatusCode`, following [Google AIP-193](https://google.aip.dev/193). This is the gRPC
   counterpart to Wolverine's default HTTP error behaviour
2. An **opt-in `google.rpc.Status` pipeline** for structured, field-level detail payloads, the
   gRPC counterpart to HTTP's [`ProblemDetails`](../http/problemdetails) /
   `ValidationProblemDetails`

Both layers coexist: the rich-details pipeline runs first, and anything it doesn't handle falls
through to the default table.

## Default mapping (AIP-193)

`WolverineGrpcExceptionInterceptor` is registered automatically by `AddWolverineGrpc` and applies to
both code-first and proto-first services. It intercepts unary, server-streaming,
client-streaming and bidirectional streaming <Badge type="tip" text="7.5" /> RPCs. It translates
ordinary .NET exceptions thrown by handlers into `RpcException` with the status code from the
table below. In a stream, the client can have received items before the status, which always comes last.
Before 7.5, a bidirectional stream answered `Unknown` for every exception but an `RpcException`. See
[Overriding the default table](#overriding-the-default-table) if the defaults don't match your domain model.

| Exception                     | gRPC Status Code        |
|-------------------------------|-------------------------|
| `OperationCanceledException`  | `Cancelled`             |
| `TimeoutException`            | `DeadlineExceeded`      |
| `ActorAskRefusedException` (an [actor ask](/guide/durability/actors#over-http-and-grpc) refused: the actor is paused or parked) | `FailedPrecondition` <Badge type="tip" text="7.5" /> |
| `ActorAskFailedException` (the asked actor's handler failed; the detail is a fixed message and the failure is logged at `Error`, see [actor asks](/guide/durability/actors#over-http-and-grpc)) | `Internal` <Badge type="tip" text="7.5" /> |
| `IndeterminateSagaStateIdException` | `InvalidArgument` (see [Sagas](./sagas#saga-identity-must-ride-on-the-message)) |
| `JasperFx.ConcurrencyException` (& `StreamLockedException`) | `Aborted` <Badge type="tip" text="7.0" /> |
| `JasperFx.Events.ExistingStreamIdCollisionException` | `AlreadyExists` <Badge type="tip" text="7.0" /> |
| `RequiredDataMissingException` (an `OnMissing.ThrowException` entity or aggregate) | `NotFound` <Badge type="tip" text="7.0" /> |
| `UnknownSagaException` (a message for a saga or an actor that does not exist) | `NotFound` <Badge type="tip" text="7.3" /> |
| `ArgumentException` (& subclasses) | `InvalidArgument`  |
| `KeyNotFoundException`        | `NotFound`              |
| `FileNotFoundException`       | `NotFound`              |
| `DirectoryNotFoundException`  | `NotFound`              |
| `UnauthorizedAccessException` | `PermissionDenied`      |
| `InvalidOperationException`   | `FailedPrecondition`    |
| `NotImplementedException`     | `Unimplemented`         |
| `NotSupportedException`       | `Unimplemented`         |
| `RpcException`                | *(preserved as-is)*     |
| *anything else*               | `Internal`              |

A handler can just throw `KeyNotFoundException` and the gRPC client receives an `RpcException` with
`StatusCode.NotFound`, with no translation code in every service method:

```csharp
public static OrderReply Handle(GetOrder request, IOrderStore store)
{
    var order = store.Find(request.OrderId)
        ?? throw new KeyNotFoundException($"Order {request.OrderId}");  // → NotFound
    return new OrderReply { /* ... */ };
}
```

Throwing `RpcException` directly remains the escape hatch for status codes or trailers not in
either table.

### A call that gets no response <Badge type="tip" text="7.3" />

A generated service method returns whatever `IMessageBus.InvokeAsync<TResponse>()` gives it, and that is `null` when
the handler ran but never produced a `TResponse`. That's easy to run into with an event-sourced saga or actor, whose
return values are events rather than the response, or with a handler that returns nothing at all. The gRPC server
library answers a `null` with `Cancelled`, and a client that retries a cancelled call would do the work again, so the
interceptor answers it instead:

| What happened | gRPC Status Code |
|---|---|
| A `[Deduplicated]` handler behind the method discarded the request as a repeat | `AlreadyExists` |
| Anything else that ended in a `null` response | `Internal`, with a message naming the request and response types |

Both happen *after* the handler had its chance to do the work, so neither is a call a client should simply retry. The
fix for the `Internal` case is in the handler: return the response type, or add it to an `OutgoingMessages` for an
aggregate or saga handler. This applies to code-first and proto-first services alike, and to a hand-written service
method that returns `Bus.InvokeAsync<T>()`.

::: tip
`[Deduplicated]` on the *gRPC method* claims the [idempotency key](./deduplication) before the call reaches the bus.
`[Deduplicated]` on the *handler* behind the method only lets the caller know the request was a repeat. It cannot
replay the first call's response, as the [idempotency docs](/guide/durability/idempotency#scope-and-limitations)
explain.
:::

<!-- Jeremy to review -->
The status message is the exception's message. Wolverine's own exceptions end their message with a
`See https://wolverinefx.io/errors/...` line that points to the [error reference](/errors/). That line is left out of
the gRPC status message, including the message of a [rich error status](#rich-error-details-opt-in)
<Badge type="tip" text="7.0" />, so a client gets the message alone while the exception and every log line keep the
link. Wolverine.HTTP does the same for the `Detail` of the `ProblemDetails` it writes.

## Overriding the default table

Call `MapException<TException>(StatusCode)` on `WolverineGrpcOptions` inside `AddWolverineGrpc` to
register application-specific overrides. User-registered mappings are checked after the opt-in
`google.rpc.Status` rich-error pipeline and before the built-in AIP-193 table, so they always win
over the defaults:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // Map a custom domain exception that the default table doesn't know about
    grpc.MapException<OrderNotFoundException>(StatusCode.NotFound);

    // Override a default: treat TimeoutException as ResourceExhausted instead of DeadlineExceeded
    grpc.MapException<TimeoutException>(StatusCode.ResourceExhausted);
});
```

Inheritance is respected: a mapping for a base class also matches derived types unless a more
specific mapping is registered. When multiple registrations target the same exception type, the
last one wins.

For structured, field-level error payloads (validation failures, `google.rpc.Status` details), see
the [Rich error details](#rich-error-details-opt-in) section below.

## Rich error details (opt-in)

The default mapping table produces a single `StatusCode` and a message string. That's enough for
"something went wrong," but not for a client that needs to show per-field validation errors or
read a machine-readable reason code. For that, Wolverine has an opt-in
[AIP-193 `google.rpc.Status`](https://google.aip.dev/193) pipeline that packs structured detail
payloads into the `grpc-status-details-bin` trailer.

This is the gRPC counterpart to [`ProblemDetails`](../http/problemdetails) on the HTTP side.
The same handler can produce a `ValidationProblemDetails` response over HTTP and a
`google.rpc.BadRequest` payload over gRPC, both driven by the same Wolverine middleware and the
same handler code.

### Turning it on

Two extension methods turn the pipeline on:

```csharp
builder.Host.UseWolverine(opts =>
{
    // Exceptions thrown by handlers bubble into the gRPC interceptor.
    opts.UseFluentValidation();

    // Opt in to google.rpc.Status + grpc-status-details-bin. Idempotent.
    opts.UseGrpcRichErrorDetails();

    // Bridge package: translates FluentValidation.ValidationException →
    // google.rpc.BadRequest with one FieldViolation per failure.
    opts.UseFluentValidationGrpcErrorDetails();
});
```

`UseGrpcRichErrorDetails()` is safe to call on its own: with no adapters registered, the validation
provider does nothing and the interceptor falls through to the default table.
`UseFluentValidationGrpcErrorDetails()` ships in a separate package
(`WolverineFx.FluentValidation.Grpc`), so hosts that don't use FluentValidation never pull in the
dependency.

### Validation failures → `BadRequest`

With the pipeline on, a handler that throws `FluentValidation.ValidationException` (typically via
`UseFluentValidation()`'s middleware) surfaces on the client as:

- `RpcException.StatusCode` = `InvalidArgument`
- `grpc-status-details-bin` trailer containing
  `google.rpc.Status { Code = 3, Details = [ BadRequest { FieldViolations = [...] } ] }`

There's one `FieldViolation` per failure, with `Field` from the validator's property name and
`Description` from the failure message. The mapping follows the same idea as HTTP's
`ValidationProblemDetails`.

### Domain exceptions → custom details

For your own domain exceptions, use `MapException<TException>(...)` on the configuration builder:

```csharp
opts.UseGrpcRichErrorDetails(cfg =>
{
    cfg.MapException<GreetingForbiddenException>(
        StatusCode.FailedPrecondition,
        (ex, _) => new[]
        {
            new PreconditionFailure
            {
                Violations =
                {
                    new PreconditionFailure.Types.Violation
                    {
                        Type = "policy.banned_name",
                        Subject = ex.Subject,
                        Description = ex.Reason
                    }
                }
            }
        });
});
```

The factory runs per-request and gets the live `ServerCallContext`, so it can read headers, peer
info, or anything else it needs. The first match wins, so add multiple `MapException` entries from
the most specific to the least specific.

### Custom providers

When a mapping needs more than the exception, such as a service or a decision of its own, implement
`IGrpcStatusDetailsProvider` and register it via `AddProvider<T>()`:

```csharp
public sealed class CompliancePolicyProvider : IGrpcStatusDetailsProvider
{
    public Status? BuildStatus(Exception exception, ServerCallContext context)
    {
        if (exception is not CompliancePolicyViolation violation) return null;

        // The provider is a singleton, so a scoped service comes from the current call
        var policies = context.GetHttpContext().RequestServices.GetRequiredService<ITenantPolicyLookup>();
        var policy = policies.For(context);
        return new Status
        {
            Code = (int)StatusCode.PermissionDenied,
            Message = "Blocked by compliance policy",
            Details = { Any.Pack(new ErrorInfo { Reason = violation.Rule, Domain = policy.Domain }) }
        };
    }
}

opts.UseGrpcRichErrorDetails(cfg => cfg.AddProvider<CompliancePolicyProvider>());
```

**The provider is registered as a singleton**, so its constructor can only take singletons. With a scoped service in the
constructor, the application fails at startup in Development, and in Production every call shares one instance of that
service. Return `null` from `BuildStatus` to skip, and the next provider in the chain gets its turn.

### Opt-in catch-all `ErrorInfo`

If every failure should carry a machine-readable reason, and you can do without the status codes of the default
table, enable `DefaultErrorInfoProvider` as the last provider in the chain:

```csharp
opts.UseGrpcRichErrorDetails(cfg => cfg.EnableDefaultErrorInfo());
```

Every exception that no other provider handles becomes `Code.Internal` with a single
`ErrorInfo { Reason = exception.GetType().Name, Domain = "wolverine.grpc" }`. There are no stack
traces and no exception messages. The payload is opaque on purpose, so you can turn it on in
production without leaking internals.

::: warning
**This turns off the default table and `grpc.MapException()`**, because the providers run before both. A
`KeyNotFoundException` then arrives as `Internal` instead of `NotFound`, and so does an exception type you mapped with
`grpc.MapException()`. Exceptions you mapped inside `UseGrpcRichErrorDetails(cfg => ...)` keep their status, and so does an
`RpcException` you throw yourself. A call that the caller cancelled still ends as `Cancelled`.
:::

### Reading rich details on the client

Rich details live inside `RpcException`'s trailers. The `Grpc.StatusProto` package's
`GetRpcStatus()` extension pulls out the `google.rpc.Status`, and `Any.Unpack<T>()` gives you each
detail message:

```csharp
catch (RpcException ex)
{
    var richStatus = ex.GetRpcStatus();
    if (richStatus is null) { /* default mapping, no rich details attached */ return; }

    foreach (var detail in richStatus.Details)
    {
        if (detail.Is(BadRequest.Descriptor))
        {
            var badRequest = detail.Unpack<BadRequest>();
            foreach (var v in badRequest.FieldViolations)
                Console.WriteLine($"{v.Field}: {v.Description}");
        }
        else if (detail.Is(PreconditionFailure.Descriptor))
        {
            var precondition = detail.Unpack<PreconditionFailure>();
            // ...
        }
    }
}
```

The [GreeterWithGrpcErrors](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterWithGrpcErrors)
sample shows both paths end to end.

::: warning
The `grpc-status-details-bin` trailer counts towards the limit that a client sets for the size of response headers. A .NET
client allows 64 KB by default, and other clients and proxies may allow less. **Over the limit the client loses the status
code too**, not only the details: a .NET client then reports `Unavailable`. Keep payloads small: one detail message per
status, short reason codes, and refer the client to a separate RPC for deep diagnostics when it needs more.
:::
