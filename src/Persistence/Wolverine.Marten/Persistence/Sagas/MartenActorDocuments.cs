using Marten;
using Marten.Internal.Sessions;
using Weasel.Storage;

namespace Wolverine.Marten.Persistence.Sagas;

/// <summary>
///     GH-7110. Called by the generated handler code of actor types stored as Marten documents. Not meant for application
///     code
/// </summary>
public static class MartenActorDocuments
{
    /// <summary>
    ///     Save an actor as <paramref name="revision" />, the one after the revision this copy of it was loaded or last
    ///     saved at. The commit fails with a <see cref="JasperFx.ConcurrencyException" /> when the document was changed
    ///     since, and also when it is gone.
    ///     <para>
    ///         That is the difference with <c>IDocumentSession.UpdateRevision()</c>, which inserts a document that is not
    ///         there: an actor another node had completed came back. <c>IDocumentSession.Update()</c> does not insert, but
    ///         checks no revision
    ///     </para>
    /// </summary>
    public static void Update<T>(IDocumentSession session, T actor, long revision) where T : notnull
    {
        var marten = (QuerySession)session;
        var storage = marten.StorageFor<T>();
        storage.Store(marten, actor, revision);

        var update = storage.Update(actor, marten, session.TenantId);
        if (update is IRevisionedOperation revisioned) revisioned.Revision = revision;

        session.QueueOperation(update);
    }
}
