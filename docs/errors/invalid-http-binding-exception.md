# InvalidHttpBindingException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidHttpBindingException` in the `WolverineFx.Http` package.

How an HTTP endpoint reads its request cannot work: its route values, query string, form, headers, claims, cookies or body. Wolverine.HTTP finds this while it builds the endpoint or generates its code, which is at startup in most applications, so the endpoint never serves a request. The message names the endpoint, the parameter or member, and what to change.

It derives from `InvalidOperationException`, which Wolverine.HTTP threw for the same mistakes before 7.2, so an existing `catch (InvalidOperationException)` still catches it. A bound type with more than one public constructor threw `ArgumentOutOfRangeException` before 7.2.

## Common causes

- **A request body on a method that carries none.** A GET, HEAD, DELETE or OPTIONS endpoint that takes a request body, a form, a file or `[AcceptsContentType]`. ASP.NET Core would drop it from route matching and answer every request with 404. Map it to POST, PUT or PATCH, or bind the values from the route or query string.
- **The body read twice.** A `MultipartReader`, or a `[RawBody]` `Stream` or `PipeReader`, beside a JSON body, a form or a file. The body can be read once. Read everything from the stream, or bind the raw body as `byte[]`, `ReadOnlyMemory<byte>` or `string` to read it beside a JSON body.
- **One key bound as two types.** The same query string key, form key or raw body bound as two different types by the endpoint and its middleware. Bind it once, as one type.
- **A named route value that is not in the route.** `[FromRoute(Name = "orderId")]` on a parameter or an `[AsParameters]` member, and the route has no `{orderId}`. Fix the name or the route.
- **An `[AsParameters]` type Wolverine cannot build.** It has more than one public constructor, more than one `[FromBody]` member, or both `[FromForm]` and `[FromBody]` members. Give it one constructor and one way to read the body.
- **An unsupported type.** `[RawBody]` on something other than `string`, `byte[]`, `ReadOnlyMemory<byte>`, `Stream` or `PipeReader`, or `[FromClaim]`/`[FromCookie]` on a type that cannot be parsed from a string.
- **A `[Reads]` method with the wrong shape.** It must be public and static, take a single `HttpContext`, and return the request type (or a `Task` or `ValueTask` of it).
- **`ValueSource.Method` with no matching method.** A loading attribute that reads its value from a method needs a public static method of that name and return type on the endpoint class.

## Related

- [Parameter Binding](/guide/http/parameter-binding)
- [AsParameters](/guide/http/as-parameters)
- [Raw Request Body](/guide/http/raw-body)
- [Content Negotiation](/guide/http/conneg)

<AiSkillCallout covers="Wolverine.Http.InvalidHttpBindingException" />
