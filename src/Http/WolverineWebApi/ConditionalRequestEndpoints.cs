using Marten;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;
using WolverineWebApi.Marten;

namespace WolverineWebApi;

// GH-6273: ETag, If-None-Match and If-Match outside the Marten streaming endpoints

#region sample_versioned_document_for_conditional_requests
public class VersionedNote
{
    public string Id { get; set; } = null!;
    public string Text { get; set; } = null!;

    // The version member, found by its name. A property marked [Version], or
    // one named Revision, works too, or name it with
    // [ConditionalRequest(VersionMember = "...")]
    public int Version { get; set; }
}
#endregion

public record EditNote(string Text);

public static class ConditionalNoteEndpoints
{
    #region sample_conditional_request_read
    // Writes ETag: "{Version}", and answers a matching If-None-Match with 304
    [ConditionalRequest]
    [WolverineGet("/conditional/notes/{id}")]
    public static VersionedNote Get([Entity] VersionedNote note) => note;
    #endregion

    #region sample_conditional_request_write
    // Compares If-Match with the version of the loaded note before the endpoint
    // runs, and answers a mismatch with 412 Precondition Failed
    [ConditionalRequest]
    [WolverinePut("/conditional/notes/{id}")]
    public static (VersionedNote, IMartenOp) Put(EditNote edit, [Entity] VersionedNote note)
    {
        note.Text = edit.Text;
        note.Version++;
        return (note, MartenOps.Store(note));
    }
    #endregion

    // With RequireIfMatch, a request without If-Match is a 428
    [ConditionalRequest(RequireIfMatch = true)]
    [WolverinePut("/conditional/notes/{id}/strict")]
    public static (VersionedNote, IMartenOp) PutStrictly(EditNote edit, [Entity] VersionedNote note)
        => Put(edit, note);

    // No attribute: nothing changes
    [WolverineGet("/conditional/notes/{id}/plain")]
    public static VersionedNote GetPlain([Entity] VersionedNote note) => note;
}

public static class ConditionalOrderEndpoints
{
    #region sample_conditional_request_on_an_aggregate
    // Marten keeps Order.Version, so the aggregate's version is its ETag
    [ConditionalRequest]
    [WolverineGet("/conditional/orders/{id}")]
    public static Order Get(Guid id, [ReadAggregate] Order order) => order;

    [ConditionalRequest]
    [EmptyResponse]
    [WolverinePost("/conditional/orders/{id}/ship")]
    public static OrderShipped Ship(Guid id, [WriteAggregate] Order order) => new();
    #endregion
}

public class StampedReport
{
    public string Name { get; set; } = null!;
    public long Stamp { get; set; }
}

public static class ConditionalStampEndpoints
{
    // Any member can hold the version when it is named
    [ConditionalRequest(VersionMember = nameof(StampedReport.Stamp))]
    [WolverineGet("/conditional/reports/{name}")]
    public static StampedReport Get(string name) => new() { Name = name, Stamp = 42 };
}
