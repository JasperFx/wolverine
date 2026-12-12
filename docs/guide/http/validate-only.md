# Validate-Only Requests <Badge type="tip" text="7.1" />

A validate-only request is the real request with `?validateOnly=true` on the query string. Wolverine runs the checks
for it and stops before the work. A form can check a command on the server before the user submits it, and an AI agent
can try a command before running it. Kubernetes calls this `dryRun`, and Google's API guidelines call it
`validate_only`.

You don't write a second code path for it. A Wolverine endpoint already separates the checking (`Load`, `Validate`
and the validation middleware) from the work (the endpoint method), so Wolverine knows where to stop.

## What Runs

A validate-only request runs:

* authorization, because ASP.NET Core checks it before the endpoint is reached
* the request binding: the body, route, query string and header values
* tenant detection
* the validation middleware: [FluentValidation](/guide/http/fluentvalidation) and [DataAnnotations](/guide/http/validation)
* declarative loading, such as `[Entity]`, `[Aggregate]` or `[ReadAggregate]`, and its 404 when nothing is found
* the endpoint's `Load` and `Validate` methods, and those of its middleware

Then it stops. The endpoint method does not run, and neither does anything after it.

* **Success** is an empty `204 No Content`.
* **A failure** is the same `ProblemDetails` and status code the real request would get, whether it comes from the
  validation middleware, a `Validate` method, binding or a missing entity.
* **Nothing is committed.** The transactional middleware never saves, and the outbox is never flushed, so no messages
  are sent.

A `false` value runs the real request. Any other value is a 400.

## Turning It On

It's off by default. Turn it on for one endpoint, or for every endpoint in a class, with `[ValidateOnly]`:

<!-- snippet: sample_validate_only_endpoint -->
<a id='snippet-sample_validate_only_endpoint'></a>
```cs
public record RenameNote(string Text)
{
    public class RenameNoteValidator : AbstractValidator<RenameNote>
    {
        public RenameNoteValidator()
        {
            RuleFor(x => x.Text).NotEmpty();
        }
    }
}

public record NoteRenamed(string Id, string Text);

public static class RenameNoteEndpoint
{
    // Runs in a validate-only request, after the FluentValidation middleware
    // and the [Entity] load
    public static ProblemDetails Validate(RenameNote command, VersionedNote note)
    {
        if (command.Text == note.Text)
        {
            return new ProblemDetails
            {
                Status = 409,
                Detail = "The note already has that text"
            };
        }

        return WolverineContinue.NoProblems;
    }

    // ?validateOnly=true stops before this method: nothing is stored and
    // NoteRenamed is not sent
    [ValidateOnly]
    [WolverinePost("/validate-only/notes/{id}")]
    public static (VersionedNote, IMartenOp, OutgoingMessages) Post(RenameNote command, [Entity] VersionedNote note)
    {
        note.Text = command.Text;
        note.Version++;

        return (note, MartenOps.Store(note), [new NoteRenamed(note.Id, command.Text)]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ValidateOnlyEndpoints.cs#L12-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_validate_only_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or turn it on for every endpoint:

<!-- snippet: sample_validate_only_on_all_endpoints -->
<a id='snippet-sample_validate_only_on_all_endpoints'></a>
```cs
// Every endpoint takes ?validateOnly=true, except those with a Before
// method or deduplication, which answer it with a 400
opts.ValidateOnlyRequests = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/validate_only_requests_6283.cs#L179-L183' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_validate_only_on_all_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With the application-wide setting on, `[ValidateOnly(Disabled = true)]` turns it off for one endpoint or class. A
`Configure(HttpChain chain)` method or an `IHttpPolicy` can set `chain.ValidateOnly` too.

::: warning
An endpoint that hasn't turned it on ignores the `validateOnly` flag and does the real work. A client can see which
endpoints take the flag in the OpenAPI document.
:::

## `Before` Methods

A `Before` method can do anything, so Wolverine won't run one in a validate-only request unless the endpoint says it's
safe. Wolverine decides by the method's name or `[WolverineBefore]` attribute, never by reading what the method does.
This covers the endpoint's own `Before` methods and the `Before` methods of its middleware types. `Load` and `Validate`
methods are checks by definition, so they always run.

* Under `ValidateOnlyRequests = true`, an endpoint with a `Before` method answers `?validateOnly=true` with a 400
  `ProblemDetails` and doesn't run anything. Wolverine logs the reason at startup.
* An explicit `[ValidateOnly]` on an endpoint with a `Before` method fails at startup.
* `[ValidateOnly(IncludeBeforeMethods = true)]`, or `ValidateOnlyMode.IncludingBeforeMethods`, runs the `Before`
  methods too. Use it only when none of them changes anything.

<!-- snippet: sample_validate_only_with_before_methods -->
<a id='snippet-sample_validate_only_with_before_methods'></a>
```cs
[WolverineIgnore]
public static class BeforeOptedInValidateOnlyEndpoints
{
    // Wolverine can't tell whether a Before method changes something, so the
    // endpoint has to say that it doesn't
    public static void Before(ValidateOnlyCommand command) => ValidateOnlyCounters.Before++;

    [ValidateOnly(IncludeBeforeMethods = true)]
    [WolverinePost("/global-validate-only/before-opted-in")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/validate_only_requests_6283.cs#L363-L379' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_validate_only_with_before_methods' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An endpoint with [deduplication](/guide/http/deduplication) (`[Deduplicated]` or `[DeduplicatedWithResponse]`) refuses
validate-only requests in the same way, because checking would claim the idempotency key.

## OpenAPI

An endpoint that takes validate-only requests documents an optional `validateOnly` boolean query parameter and a `204`
response.

## Testing

<!-- snippet: sample_testing_validate_only_request -->
<a id='snippet-sample_testing_validate_only_request'></a>
```cs
[Fact]
public async Task a_valid_request_is_an_empty_204_and_changes_nothing()
{
    var note = await storeNoteAsync();

    var (tracked, result) = await TrackedHttpCall(x =>
    {
        x.Post.Json(new RenameNote("second")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "true");
        x.StatusCodeShouldBe(204);
    });

    (await result.ReadAsTextAsync()).ShouldBeEmpty();

    // Not committed, and the outbox was not flushed
    (await loadNoteAsync(note.Id)).Text.ShouldBe("first");
    tracked.Sent.MessagesOf<NoteRenamed>().ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/validate_only_requests_6283.cs#L39-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_validate_only_request' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Out of Scope

Wolverine doesn't run the endpoint method and then throw away what it did. That would catch refusals the endpoint
method decides for itself, but it's only safe for pure functions.
