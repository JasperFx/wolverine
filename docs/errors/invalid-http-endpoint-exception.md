# InvalidHttpEndpointException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidHttpEndpointException` in the `WolverineFx.Http` package.

An HTTP endpoint's attributes, or its attributes and its response, cannot work together. Wolverine.HTTP finds this while it builds the endpoint or generates its code, which is at startup in most applications. The message names the endpoint and the attribute to change.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for the same mistakes before 7.2, so an existing `catch (InvalidOperationException)` still catches it.

## Common causes

- **Two answers to a missing resource.** `[ProblemDetailsIfMissing]` or `[NoContentIfMissing]` on the same member as `[NotFoundIfMissing]`. Keep the one you meant.
- **`[NoContentIfMissing]` on an endpoint that changes something.** An empty 204 is only meaningful on GET and QUERY. Remove it, or, when it is on the class, move it to the GET and QUERY methods or mark this one `[NotFoundIfMissing]`.
- **`[ShortCircuit]` on an endpoint that needs antiforgery validation.** A short-circuited endpoint runs before the antiforgery middleware. Form and file upload endpoints need it by default. Remove `[ShortCircuit]`, or turn off antiforgery for that endpoint when something else protects it.
- **`[ConditionalRequest]` with no version.** The response, or the entity or aggregate the endpoint loads, has no `[Version]` member, and none named `Version` or `Revision`. Name the member with `[ConditionalRequest(VersionMember = "...")]`.
- **Page sizes that cannot work.** A default page size, or a maximum, below 1, or a default larger than the maximum, from `[Paging]`, the chain or `WolverineHttpOptions.Paging`.
- **`[ValidateOnly]` the endpoint cannot honour.** The message says why, for example a `Before` method Wolverine cannot tell is safe to run without the request. Opt in with `[ValidateOnly(IncludeBeforeMethods = true)]` only if every `Before` method changes nothing.
- **`[StreamResponse]` misuse.** It needs an `IAsyncEnumerable<T>` response. `SseItem<T>` is only written as Server-Sent Events. `KeepAliveSeconds` must not be negative and only applies to Server-Sent Events.

## Related

- [Endpoints](/guide/http/endpoints)
- [Conditional Requests](/guide/http/conditional-requests)
- [Paging](/guide/http/paging)
- [Validate-Only Requests](/guide/http/validate-only)
- [Streaming and Server-Sent Events](/guide/http/streaming)
- [Antiforgery](/guide/http/antiforgery)
- [InvalidUnionResponseException](./invalid-union-response-exception)

<AiSkillCallout covers="Wolverine.Http.InvalidHttpEndpointException" />
