Wolverine 6.68.0 is a maintenance release off the 6.x line, built on JasperFx 2 / Marten 9 for .NET 9 and .NET 10. It brings one opt-in addition and a set of fixes, most of them reported by the community.

## New

- **RabbitMQ:** `KeepOriginalMessage` makes dead letter queue copies keep the message exactly as it was received (#6269, thanks @oskardudycz).

## Fixes

### Code generation

- A required deduplication id on a Separated handler chain whose signature has generic types no longer produces "Newline in constant" (#6317, #6319, thanks @uniquelau).
- **Wolverine.Http:** query, form and header names that aren't C# identifiers, such as `filter[name]` or `user[name]`, or that contain a quote, a backslash or a backtick, now generate code that compiles (#6320, #6326, thanks @uniquelau).
- **Wolverine.Http:** `IFormFile` arguments are read by their `[FromForm(Name)]` name, and binding names that are C# keywords, or that clash with other locals, no longer break compilation (#6322, #6330, thanks @uniquelau).

### Messaging and persistence

- **NATS:** when there is no `reply-uri` header, the native reply subject is kept as `ReplyUri` (#6301, #6311, thanks @GrareSen).
- **NATS:** `RepliesWith<T>()` answers requesters that are not Wolverine (#6302, #6312, thanks @GrareSen).
- **EF Core sagas:** `PersistHandledAsync()` no longer blocks on the saga's own transaction until the command timeout (#6304, #6313, thanks @ignacyszreter).
- **SQL Server, EF Core eager idempotency:** `InvokeAsync()` is no longer treated as a duplicate. Handled rows now get a `received_at`, and a storage failure in the eager check is no longer read as a duplicate (#6306, #6315).
- **CosmosDb and RavenDb:** the eager idempotency check now detects a duplicate (#6316, #6325).

## Behaviour change

- A `[FromForm(Name = "x")] T[]` argument now reads the form field `x`, as scalar and `List<T>` arguments already did. It no longer reads the parameter's own name. A client that posts the parameter's name to work around the old behaviour will stop binding (#6326).
