# InvalidUnionResponseException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidUnionResponseException` in the `WolverineFx.Http` package.

An HTTP endpoint returns a C# union that Wolverine.HTTP cannot write as its response, or that the application's OpenAPI generator cannot describe. It is found while the endpoint is built, at startup in most applications.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for most of these before 7.2, so an existing `catch (InvalidOperationException)` still catches it. A nested union and a union under Newtonsoft.Json threw `NotSupportedException` before 7.2.

## Common causes

- **A case that is itself a union.** List the inner union's cases on the outer union instead.
- **Cases that share a status code and cannot.** Only cases written as JSON can share a status code, not a `string` or a `ProblemDetails`. Give the case types different `[ProducesResponseType]` status codes.
- **Cases that share a status code under Swashbuckle or NSwag.** Microsoft.AspNetCore.OpenApi (`AddOpenApi()`) describes several bodies for one status code as `oneOf` by itself. For Swashbuckle or NSwag, copy the `oneOf` filter from the guide, register it, and set `WolverineHttpOptions.UnionOneOfFiltersRegistered`. Or give each case its own status code.
- **Newtonsoft.Json.** A union response is only written with System.Text.Json. Return another type from that endpoint, or use System.Text.Json for HTTP serialization.

## Related

- [Returning a Union](/guide/http/endpoints#returning-a-union)
- [InvalidHttpEndpointException](./invalid-http-endpoint-exception)

<AiSkillCallout covers="Wolverine.Http.InvalidUnionResponseException" />
