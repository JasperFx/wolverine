using System.Text;
using Alba;
using Marten;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

// GH-6277: PATCH with JSON Merge Patch (MergePatch<T>, in Wolverine.Http) and JSON Patch (JsonPatchDocument<T>, in
// WolverineFx.Http.JsonPatch), combined with [Entity] and [ConditionalRequest]
public class patch_requests_6277 : IntegrationContext
{
    public patch_requests_6277(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<Contact> storeContactAsync()
    {
        var contact = new Contact
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Han",
            Email = "han@example.com",
            Age = 35,
            Address = new Address { Street = "1 Main", City = "Austin" },
            Version = 1
        };

        await using var session = Store.LightweightSession();
        session.Store(contact);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return contact;
    }

    private async Task<Contact> loadAsync(string id)
    {
        await using var session = Store.QuerySession();
        return (await session.LoadAsync<Contact>(id, TestContext.Current.CancellationToken))!;
    }

    private static void sendBody(Scenario x, string json, string contentType)
    {
        x.ConfigureHttpContext(c =>
        {
            c.Request.ContentType = contentType;
            c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        });
    }

    #region sample_testing_a_merge_patch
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
    #endregion

    [Fact]
    public async Task merge_patch_as_plain_json_works_too()
    {
        var contact = await storeContactAsync();

        await Scenario(x =>
        {
            x.Patch.Url("/contacts/" + contact.Id);
            sendBody(x, """{ "name": "Leia" }""", "application/json");
            x.StatusCodeShouldBeOk();
        });

        (await loadAsync(contact.Id)).Name.ShouldBe("Leia");
    }

    [Fact]
    public async Task a_merge_patch_that_cannot_be_applied_is_a_422()
    {
        var contact = await storeContactAsync();

        var result = await Scenario(x =>
        {
            x.Patch.Url("/contacts/" + contact.Id);
            sendBody(x, """{ "age": null, "nickname": "Solo" }""", "application/merge-patch+json");
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Detail!.ShouldContain("'age' cannot be null");
        problem.Detail!.ShouldContain("'nickname' is not a member");

        (await loadAsync(contact.Id)).Version.ShouldBe(1);
    }

    [Fact]
    public async Task a_stale_if_match_stops_the_patch_with_a_412()
    {
        var contact = await storeContactAsync();

        await Scenario(x =>
        {
            x.WithRequestHeader("If-Match", "\"7\"");
            x.Patch.Url("/contacts/" + contact.Id);
            sendBody(x, """{ "age": 36 }""", "application/merge-patch+json");
            x.StatusCodeShouldBe(412);
        });

        (await loadAsync(contact.Id)).Age.ShouldBe(35);
    }

    [Fact]
    public async Task a_missing_entity_is_a_404()
    {
        await Scenario(x =>
        {
            x.Patch.Url("/contacts/" + Guid.NewGuid());
            sendBody(x, """{ "age": 36 }""", "application/merge-patch+json");
            x.StatusCodeShouldBe(404);
        });
    }

    [Theory]
    [InlineData("""{ "name": "x" }""", "email not sent")]
    [InlineData("""{ "email": null }""", "email cleared")]
    [InlineData("""{ "email": "a@b.c" }""", "email set to a@b.c")]
    public async Task absent_and_null_are_different(string json, string expected)
    {
        await Scenario(x =>
        {
            x.Post.Url("/contacts/merge-patch/describe");
            sendBody(x, json, "application/merge-patch+json");
            x.ContentShouldBe(expected);
        });
    }

    #region sample_testing_a_json_patch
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
    #endregion

    [Fact]
    public async Task a_json_patch_that_cannot_be_applied_is_a_422()
    {
        var contact = await storeContactAsync();

        await Scenario(x =>
        {
            x.Patch.Url($"/contacts/{contact.Id}/json-patch");
            sendBody(x, """[ { "op": "replace", "path": "/nickname", "value": "Solo" } ]""",
                "application/json-patch+json");
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Theory]
    [InlineData("/contacts/{id}", "application/merge-patch+json")]
    [InlineData("/contacts/{id}/json-patch", "application/json-patch+json")]
    public void the_patch_media_type_is_in_the_accepts_metadata(string route, string contentType)
    {
        var accepts = EndpointFor(route).Metadata.GetMetadata<IAcceptsMetadata>();
        accepts!.ContentTypes.ShouldContain(contentType);
        accepts.ContentTypes.ShouldContain("application/json");
    }
}
