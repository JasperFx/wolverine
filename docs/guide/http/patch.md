# PATCH and Partial Updates <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

A `PATCH` endpoint changes part of a resource. Wolverine.HTTP understands both standard formats for that:

* **JSON Merge Patch** ([RFC 7386](https://www.rfc-editor.org/rfc/rfc7386), `application/merge-patch+json`): a JSON
  object with the members to change. `MergePatch<T>` is in Wolverine.HTTP itself.
* **JSON Patch** ([RFC 6902](https://www.rfc-editor.org/rfc/rfc6902), `application/json-patch+json`): a list of
  operations. `JsonPatchDocument<T>` comes from ASP.NET Core's `Microsoft.AspNetCore.JsonPatch.SystemTextJson`, which
  the separate `WolverineFx.Http.JsonPatch` package brings in.

Both combine with `[Entity]` and the aggregate attributes: load, apply the patch, validate, store. And both pair with
[conditional requests](./conditional-requests), so `If-Match` stops a patch built from a stale copy.

## JSON Merge Patch

<!-- Jeremy to review -->

Take a `MergePatch<T>` as the request body. The endpoint accepts `application/merge-patch+json` and plain
`application/json`:

<!-- snippet: sample_merge_patch_endpoint -->
<a id='snippet-sample_merge_patch_endpoint'></a>
```cs
public static class MergePatchContactEndpoint
{
    // Load, apply the patch, validate, store. A patch that cannot be applied
    // stops the request with a 422 ProblemDetails before the endpoint runs
    public static ProblemDetails Validate(MergePatch<Contact> patch, [Entity] Contact contact)
        => patch.ApplyToOrProblem(contact);

    [ConditionalRequest] // If-Match against Contact.Version, 412 on a mismatch
    [WolverinePatch("/contacts/{id}")]
    public static (Contact, IMartenOp) Patch(MergePatch<Contact> patch, [Entity] Contact contact)
    {
        contact.Version++;
        return (contact, MartenOps.Store(contact));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/PatchEndpoints.cs#L28-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_merge_patch_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ApplyTo(target)` applies the patch in place, as RFC 7386 describes: every member the patch sends is set, `null`
clears it, a nested object is merged member by member into the current value, and every member the patch leaves out is
left alone. Members are matched by their JSON names, so the application's naming policy and `[JsonPropertyName]`
apply. Because the entity is changed in place rather than replaced, it works with EF Core's change tracking as well as
with the document stores. `ApplyToOrProblem(target)` does the same and turns a patch that cannot be applied -- an
unknown or read-only member, `null` for a non-nullable value, a value of the wrong type -- into a 422 `ProblemDetails`,
which stops the request when it is returned from a `Validate` or `Before` method. <!-- Jeremy to review --> `ApplyTo()`
throws a `MergePatchException` for such a patch instead, with every problem in its `Errors`, and without a handler of
your own that is a 500, so prefer `ApplyToOrProblem()` for anything a client sends.

<!-- Jeremy to review -->
The OpenAPI description of a `MergePatch<T>` or `JsonPatchDocument<T>` endpoint with a `ProblemDetails` continuation
declares that 422 as `application/problem+json`, next to the 400 every `ProblemDetails` continuation gets, so a
generated client reads the problem body. See [ProblemDetails](./problemdetails).

<!-- snippet: sample_testing_a_merge_patch -->
<a id='snippet-sample_testing_a_merge_patch'></a>
```cs
[Fact]
public async Task merge_patch_changes_only_what_it_sends()
{
    var contact = await storeContactAsync();

    await Scenario(x =>
    {
        x.WithRequestHeader("If-Match", "\"1\"");
        x.Patch.Url("/contacts/" + contact.Id);
        sendBody(x, """{ "age": 36, "email": null, "address": { "city": "Dallas" } }""",
            "application/merge-patch+json");
        x.StatusCodeShouldBeOk();
    });

    var patched = await loadAsync(contact.Id);
    patched.Name.ShouldBe("Han");            // absent: untouched
    patched.Age.ShouldBe(36);                // sent: set
    patched.Email.ShouldBeNull();            // null: cleared
    patched.Address!.City.ShouldBe("Dallas"); // nested: merged
    patched.Address.Street.ShouldBe("1 Main");
    patched.Version.ShouldBe(2);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/patch_requests_6277.cs#L52-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_merge_patch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A member the request did not send and a member it sent as `null` are different things, and `Has()` / `TryGet()` tell
them apart:

<!-- snippet: sample_merge_patch_absent_versus_null -->
<a id='snippet-sample_merge_patch_absent_versus_null'></a>
```cs
[WolverinePost("/contacts/merge-patch/describe")]
public static string Describe(MergePatch<Contact> patch)
{
    // Absent and null are different things
    if (!patch.TryGet(x => x.Email, out var email)) return "email not sent";
    return email == null ? "email cleared" : $"email set to {email}";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/PatchEndpoints.cs#L48-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_merge_patch_absent_versus_null' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## JSON Patch

<!-- Jeremy to review -->

Add the `WolverineFx.Http.JsonPatch` package:

```bash
dotnet add package WolverineFx.Http.JsonPatch
```

Then opt in when you map the endpoints:

<!-- snippet: sample_use_json_patch -->
<a id='snippet-sample_use_json_patch'></a>
```cs
// GH-6277: JsonPatchDocument<T> request bodies, from WolverineFx.Http.JsonPatch
opts.UseJsonPatch();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Program.cs#L331-L334' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_json_patch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every endpoint whose request body is a `JsonPatchDocument<T>` then accepts `application/json-patch+json` (and
`application/json`), and the OpenAPI description says so. `ApplyToOrProblem()` applies the operations and turns any
failure into a 422 `ProblemDetails`:

<!-- snippet: sample_json_patch_endpoint -->
<a id='snippet-sample_json_patch_endpoint'></a>
```cs
public static class JsonPatchContactEndpoint
{
    public static ProblemDetails Validate(JsonPatchDocument<Contact> patch, [Entity] Contact contact)
        => patch.ApplyToOrProblem(contact);

    [WolverinePatch("/contacts/{id}/json-patch")]
    public static (Contact, IMartenOp) Patch(JsonPatchDocument<Contact> patch, [Entity] Contact contact)
        => (contact, MartenOps.Store(contact));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/PatchEndpoints.cs#L59-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_patch_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_testing_a_json_patch -->
<a id='snippet-sample_testing_a_json_patch'></a>
```cs
[Fact]
public async Task json_patch_applies_its_operations()
{
    var contact = await storeContactAsync();

    await Scenario(x =>
    {
        x.Patch.Url($"/contacts/{contact.Id}/json-patch");
        sendBody(x, """
                    [
                      { "op": "replace", "path": "/name", "value": "Leia" },
                      { "op": "remove", "path": "/email" }
                    ]
                    """, "application/json-patch+json");
        x.StatusCodeShouldBeOk();
    });

    var patched = await loadAsync(contact.Id);
    patched.Name.ShouldBe("Leia");
    patched.Email.ShouldBeNull();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/patch_requests_6277.cs#L153-L175' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_json_patch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Without `UseJsonPatch()`, an endpoint taking `JsonPatchDocument<T>` only accepts `application/json`, so a request sent
as `application/json-patch+json` gets a 415 from routing.
:::
