# InvalidApiVersioningException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidApiVersioningException` in the `WolverineFx.Http` package.

An API versioning declaration or option cannot work, with Wolverine's own versioning (`UseApiVersioning()`) or the Asp.Versioning integration (`UseAspVersioning()` in `WolverineFx.Http.AspVersioning`). It is found while the endpoints are mapped, at startup.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for the same mistakes before 7.2, so an existing `catch (InvalidOperationException)` still catches it.

## Common causes

- **`[ApiVersion]` and `[MapToApiVersion]` on the same method.** Use one: `[ApiVersion]` sets the method's versions on its own, `[MapToApiVersion]` picks some of the class's versions.
- **`[ApiVersion]` and `[ApiVersionNeutral]` on the same class or method.** Pick one.
- **`[MapToApiVersion]` without class versions, or with a version the class does not declare.** Declare `[ApiVersion]` on the class first, and map only to versions it lists.
- **Two endpoints on the same verb, route and version.** Give one another version or route.
- **An unversioned endpoint under `UnversionedPolicy.RequireExplicit`.** Give it an `[ApiVersion]`, or mark it `[ApiVersionNeutral]`.
- **`UnversionedPolicy.AssignDefault` with no `DefaultVersion`.** Set one.
- **A `UrlSegmentPrefix` without `{version}`.** Every versioned endpoint would map to the same prefix. Include `{version}`, as in `v{version}`, or set it to null.
- **Asp.Versioning is not configured.** Call `AddApiVersioning()` on the services.
- **Both versioning systems on.** Choose `UseApiVersioning()` or `UseAspVersioning()`.
- **An endpoint that sets `HttpChain.ApiVersion`, `IsApiVersionNeutral`, `SunsetPolicy` or `DeprecationPolicy` under `UseAspVersioning()`**, for example with `HasApiVersion()` or `MarkDeprecated()` in `ConfigureEndpoints()`. Only native versioning reads them. Use the versioning attributes, and `AddApiVersioning(options => options.Policies...)` for sunset and deprecation policies.

## Related

- [API Versioning](/guide/http/versioning)

<AiSkillCallout covers="Wolverine.Http.InvalidApiVersioningException" />
