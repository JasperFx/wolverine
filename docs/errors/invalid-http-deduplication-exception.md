# InvalidHttpDeduplicationException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidHttpDeduplicationException` in the `WolverineFx.Http` package.

`[DeduplicatedWithResponse]` is declared on an HTTP endpoint where it cannot work, or `WolverineHttpOptions.DeduplicateWithResponse()` applies it to one. It is found while the endpoint is built or its code is generated, at startup in most applications. A replayed response is a security boundary, so Wolverine refuses rather than guess.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for most of these before 7.2, so an existing `catch (InvalidOperationException)` still catches it. "Nothing to replay" and "written another way" threw `NotSupportedException` before 7.2.

## Common causes

- **No scope, or `DeduplicationScope.None`.** A stored response is replayed to anyone who presents the same key and request. Use `DeduplicationScope.User`, or `Tenant | User`, on the attribute or in `DeduplicateWithResponse()`.
- **Tenant scope with no tenant.** The endpoint asks for `DeduplicationScope.Tenant` and has no tenant id detection. Configure `WolverineHttpOptions.TenantId`, or drop `Tenant` from the scope.
- **Both `[Deduplicated]` and `[DeduplicatedWithResponse]`.** Use one.
- **Nothing to replay.** The endpoint returns no resource. Use `[Deduplicated]` instead.
- **A response written another way.** The stored response is replayed as its status, System.Text.Json body and `Location`. Return `Ok`, `Created`, `Accepted`, `NoContent`, `StatusCode` or `Empty` results, or a resource written as JSON.
- **A negative `WindowInSeconds`.** Use zero for the host-wide window, or a positive number.
- **The claim cannot be taken inside the transaction.** With `WolverineHttpOptions.ThrowWhenClaimInTransactionFallsBack`, an endpoint that asks for `ClaimInTransaction = true`, or inherits `DefaultClaimInTransaction`, and cannot have it is refused instead of falling back to claim-and-release. The message gives the reason.

## Related

- [Deduplication](/guide/http/deduplication)
- [MissingDeduplicationIdException](./missing-deduplication-id-exception)

<AiSkillCallout covers="Wolverine.Http.InvalidHttpDeduplicationException" />
