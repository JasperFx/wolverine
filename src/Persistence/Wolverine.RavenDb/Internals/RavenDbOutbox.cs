using Raven.Client.Documents.Session;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

public class RavenDbOutbox : MessageContext, IRavenDbOutbox
{
    public RavenDbOutbox(IWolverineRuntime runtime, IAsyncDocumentSession session) : base(runtime)
    {
        Enroll(session);
    }

    public void Enroll(IAsyncDocumentSession session)
    {
        Session = session;
        Transaction = new RavenDbEnvelopeTransaction(session, this);
    }

    /// <summary>
    /// Commit the session unit of work and flush out any outgoing outbox'd messages
    /// </summary>
    /// <param name="cancellation"></param>
    public async Task SaveChangesAsync(CancellationToken cancellation = default)
    {
        try
        {
            await Session.SaveChangesAsync(cancellation);
        }
        catch (Exception)
        {
            // GH-7098: the session may have been saved all the same, with its outgoing messages. If so, they are recovered
            CommitFailures.RememberUnconfirmedMessages(this);
            throw;
        }

        // An explicit flush from user code, so MultiFlushMode governs it (GH-5886)
        await FlushOutgoingMessagesAsync();
    }

    public IAsyncDocumentSession Session { get; private set; } = null!;
}