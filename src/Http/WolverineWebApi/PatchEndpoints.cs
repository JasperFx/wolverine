using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Http.JsonPatch;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace WolverineWebApi;

// GH-6277: PATCH with JSON Merge Patch (RFC 7386) and JSON Patch (RFC 6902)

public class Contact
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Email { get; set; }
    public int Age { get; set; }
    public Address? Address { get; set; }
    public int Version { get; set; }
}

public class Address
{
    public string? Street { get; set; }
    public string? City { get; set; }
}

#region sample_merge_patch_endpoint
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
#endregion

public static class MergePatchPresenceEndpoint
{
    #region sample_merge_patch_absent_versus_null
    [WolverinePost("/contacts/merge-patch/describe")]
    public static string Describe(MergePatch<Contact> patch)
    {
        // Absent and null are different things
        if (!patch.TryGet(x => x.Email, out var email)) return "email not sent";
        return email == null ? "email cleared" : $"email set to {email}";
    }
    #endregion
}

#region sample_json_patch_endpoint
public static class JsonPatchContactEndpoint
{
    public static ProblemDetails Validate(JsonPatchDocument<Contact> patch, [Entity] Contact contact)
        => patch.ApplyToOrProblem(contact);

    [WolverinePatch("/contacts/{id}/json-patch")]
    public static (Contact, IMartenOp) Patch(JsonPatchDocument<Contact> patch, [Entity] Contact contact)
        => (contact, MartenOps.Store(contact));
}
#endregion
