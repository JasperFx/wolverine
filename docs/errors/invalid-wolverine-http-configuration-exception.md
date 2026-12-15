# InvalidWolverineHttpConfigurationException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidWolverineHttpConfigurationException` in the `WolverineFx.Http` package.

The application's Wolverine.HTTP wiring is incomplete or contradictory. It is about the application, not one endpoint, and it is found at startup or when a command generates code.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for the same mistakes before 7.2, so an existing `catch (InvalidOperationException)` still catches it.

## Common causes

- **`AddWolverineHttp()` was not called.** `MapWolverineEndpoints()` needs `builder.Services.AddWolverineHttp()`.
- **Newtonsoft.Json without its package.** `JsonUsage.NewtonsoftJson` is selected, but no Newtonsoft code generation is registered. Install `WolverineFx.Http.Newtonsoft` and call `opts.UseNewtonsoftJsonForSerialization()` inside `MapWolverineEndpoints()`.
- **No authorization decision.** The endpoints that `MapWolverineDurabilityEndpoints()` and `MapWolverinePushReceiver()` map need one. Call `RequireAuthorization("policy")` on their options, or `AllowAnonymous()` if something in front of the application already protects them.
- **Code generated before the endpoints were built.** `codegen write` or another JasperFx command reached code generation before `MapWolverineEndpoints()` had built every endpoint, which would leave the generated Native AOT roots incomplete. Call `MapWolverineEndpoints()` before `RunJasperFxCommands()`.
- **A `WolverineHttpOptions.OperationStatusRetention` of zero or less.** Use a positive period, or null to delete a completed saga right away.

## Related

- [Wolverine.HTTP](/guide/http/)
- [JSON](/guide/http/json)
- [WolverineRequiredException](./wolverine-required-exception)

<AiSkillCallout covers="Wolverine.Http.InvalidWolverineHttpConfigurationException" />
