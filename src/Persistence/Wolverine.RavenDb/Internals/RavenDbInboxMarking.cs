using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Raven.Client.Documents.Session;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

/// <summary>
/// GH-6824. What the code generated around a RavenDB handler's commit calls so the incoming envelope is marked
/// Handled in the same <c>SaveChangesAsync()</c> as the handler's own work. Public only for generated code.
/// </summary>
public static class RavenDbInboxMarking
{
    /// <summary>
    /// Put the mark of the incoming envelope into <paramref name="session" /> when it is the session enlisted in the
    /// message context's outbox. Anything else is left for DurableReceiver to mark after the handler completes
    /// </summary>
    public static void QueueInboxMark(MessageContext context, IAsyncDocumentSession session)
    {
        if (context.Transaction is RavenDbEnvelopeTransaction transaction &&
            ReferenceEquals(transaction.Session, session))
        {
            transaction.QueueInboxMark();
        }
    }

    /// <summary>
    /// The session that carried the mark was saved
    /// </summary>
    public static void AfterCommit(MessageContext context)
    {
        if (context.Transaction is RavenDbEnvelopeTransaction transaction)
        {
            transaction.AfterCommit();
        }
    }
}

/// <summary>
/// GH-6824. Ahead of the chain's <see cref="SaveChangesCall" />, outside the try block an <c>OnCommitFailed</c>
/// method wraps around that call
/// </summary>
internal class QueueInboxMarkFrame : SyncFrame
{
    private Variable? _context;
    private Variable? _session;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IAsyncDocumentSession));
        yield return _session;

        _context = chain.TryFindVariable(typeof(MessageContext), VariableSource.NotServices);
        if (_context != null) yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_context != null)
        {
            writer.WriteComment("Mark the incoming envelope Handled in the same RavenDb save as the handler's work");
            writer.Write(
                $"{typeof(RavenDbInboxMarking).FullNameInCode()}.{nameof(RavenDbInboxMarking.QueueInboxMark)}({_context.Usage}, {_session!.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }
}

/// <summary>
/// GH-6824. A saga's commit: the inbox mark, the save of the saga's session, and the Handled status once it is
/// saved
/// </summary>
internal class SagaSaveChangesFrame : AsyncFrame
{
    private Variable? _cancellation;
    private Variable? _context;
    private Variable? _session;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IAsyncDocumentSession));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        _context = chain.TryFindVariable(typeof(MessageContext), VariableSource.NotServices);
        if (_context != null) yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var marking = typeof(RavenDbInboxMarking).FullNameInCode();
        if (_context != null)
        {
            writer.WriteComment("Mark the incoming envelope Handled in the same RavenDb save as the saga");
            writer.Write($"{marking}.{nameof(RavenDbInboxMarking.QueueInboxMark)}({_context.Usage}, {_session!.Usage});");
        }

        writer.WriteComment("Commit all pending changes");
        writer.Write(
            $"await {_session!.Usage}.{nameof(IAsyncDocumentSession.SaveChangesAsync)}({_cancellation!.Usage}).ConfigureAwait(false);");

        if (_context != null)
        {
            writer.Write($"{marking}.{nameof(RavenDbInboxMarking.AfterCommit)}({_context.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }
}
