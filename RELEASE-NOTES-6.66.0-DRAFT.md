Wolverine 6.66.0 is a 6.x maintenance release off the `6.0` branch. Every change below is a backport of a fix or feature from main (7.0), and the two new behaviours are **opt-in**, so nothing changes unless you ask for it.

## New opt-in settings

- **`WolverineHttpOptions.RejectNullRequestBodies`** (#5978, GH-5976): a non-nullable request body sent as the JSON literal `null` gets a 400 ProblemDetails, the same response an empty body gets, as in minimal APIs and MVC. Off by default on 6.x; on by default in 7.0.
- **`opts.EntityDefaults.CheckExpectedVersionAfterMissingAggregate`** (#5993, GH-5983): an HTTP endpoint using the aggregate handler workflow with an expected version answers 404 (or what `OnMissing` asks for) for a missing stream, whatever version the request sent, instead of a concurrency failure. Message handlers are unchanged. Off by default on 6.x; the 7.0 behaviour.

## Fixes

- **Inline RabbitMQ listeners no longer run a retried message twice** (#5995, from #5980 by @santiag00). When an inline listener's handler failed and its retry was scheduled in the durable inbox, the original delivery stayed unacknowledged and was redelivered when the listener closed.
- **The 409 conflict mapping reaches endpoints that `AutoApplyTransactions` makes transactional** (#5998, GH-5985). `MapConcurrencyFailuresToConflict()`, `MapMartenConcurrencyFailuresToConflict()` and `MapPolecatConcurrencyFailuresToConflict()` missed them, so a concurrency failure answered 500 while the OpenAPI document advertised a 409.
- **The validation middleware validates the `[FromBody]` member of an `[AsParameters]` type** (#5972, GH-5970, from @uniquelau).
- **An absent optional request body skips the validation middleware** instead of failing with a 500 (#5975 and #5992, GH-5973, from @uniquelau).
- **HTTP outbox code generation for RavenDB and Cosmos DB** with middleware that takes the concrete `MessageContext` (#5990, from #5967 by @danielwinkler).
- **F# code generation** for array and collection query string values, and for sagas created on a missing id (#5988, from #5960 by @thechucklingatom).
- **gRPC status codes for persistence failures** (#5993): `ConcurrencyException` maps to `Aborted`, `ExistingStreamIdCollisionException` to `AlreadyExists`, and `RequiredDataMissingException` to `NotFound`, instead of `Internal`.
- Handler outcomes are no longer counted twice in circuit breakers (#5961).
