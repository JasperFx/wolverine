# InvalidOperationStatusEndpointException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidOperationStatusEndpointException` in the `WolverineFx.Http` package.

An HTTP endpoint returns `AcceptedOperation<T>`, and Wolverine.HTTP cannot build the status endpoint that goes with it. The status endpoint is generated while the endpoints are mapped, at startup.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for the same mistakes before 7.2, so an existing `catch (InvalidOperationException)` still catches it.

## Common causes

- **`T` is not a saga or an actor.** Only a saga or an actor has a status to report. Return `AcceptedOperation<T>` for the saga or actor the endpoint starts.
- **A saga that does not implement `IOperationStatus<TResult>`.** That interface says how the saga's state maps to the answers of its status endpoint. An actor reports the progress of its long-running step without it.
- **The status route is taken.** The status endpoint would be `GET {route}/{id}/status`, and that route is already mapped. Give it another route with `[OperationStatusEndpoint("...")]`.
- **The status route cannot be built.** The starting route already has an `{id}` parameter, so the default status route would have it twice; or a status route from `[OperationStatusEndpoint]` has no `{id}` parameter, or has a parameter the starting route does not have.
- **The endpoint has no route.**

## Related

- [Operation Status](/guide/http/operation-status)
- [InvalidWolverineHttpConfigurationException](./invalid-wolverine-http-configuration-exception), for `OperationStatusRetention`

<AiSkillCallout covers="Wolverine.Http.InvalidOperationStatusEndpointException" />
