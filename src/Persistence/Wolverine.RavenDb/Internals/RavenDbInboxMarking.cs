using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions.Documents.Patching;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

/// <summary>
/// GH-6824. What the code generated around a RavenDB handler's commit calls so the incoming envelope is marked
/// Handled in the same <c>SaveChangesAsync()</c> as the handler's own work. Public only for generated code.
/// </summary>
public static class RavenDbInboxMarking
{
    /// <summary>
    /// GH-6829. What the inbox mark's patch script throws when another execution already marked the envelope Handled
    /// </summary>
    public const string HandledElsewhereMarker = "Wolverine.RavenDb:envelope-handled-elsewhere";

    /// <summary>
    /// GH-6829. The commit of a handler's or saga's session. When the inbox mark it carries finds the envelope already
    /// Handled by another execution, RavenDB refuses the whole batch, so the handler's work is rolled back, and the
    /// message is discarded as the duplicate it is: the same as PostgreSQL's handled-elsewhere fence (GH-5423). Code
    /// generated before 7.3 saves the session directly; the batch is still refused, but the message is retried and
    /// dead-lettered rather than discarded
    /// </summary>
    public static async Task SaveChangesAsync(IAsyncDocumentSession session, MessageContext context,
        CancellationToken cancellation)
    {
        try
        {
            await session.SaveChangesAsync(cancellation).ConfigureAwait(false);
        }
        catch (JavaScriptException e) when (context.Envelope != null &&
                                             e.Message.Contains(HandledElsewhereMarker, StringComparison.Ordinal))
        {
            throw new DuplicateIncomingEnvelopeException(context.Envelope);
        }

        AfterCommit(context);
    }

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
/// GH-6824. Ahead of the chain's <see cref="SaveChangesFrame" />, outside the try block an <c>OnCommitFailed</c>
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

    /// <summary>GH-6841. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_context != null)
        {
            writer.WriteComment("Mark the incoming envelope Handled in the same RavenDb save as the handler's work");
            writer.Write(SaveChangesFrame.FSharpQueueInboxMark(_context, _session!));
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-6824. A saga's commit: the inbox mark, the save of the saga's session, and the Handled status once it is
/// saved
/// </summary>
internal class SagaSaveChangesFrame : AsyncFrame
{
    /// <summary>
    ///     GH-6952. The actor this commit saves, when the saga is an actor: its change vector is kept with the copy its
    ///     slot holds in memory
    /// </summary>
    public Variable? Actor { get; init; }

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

        if (Actor != null) yield return Actor;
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
        if (Actor != null)
        {
            // GH-6952. The actor's next message may run against this copy, saved by a session that never loaded it
            writer.WriteComment("Commit, and keep the actor's change vector with the copy its slot holds in memory");
            writer.Write(
                $"await {typeof(RavenDbActorMemory).FullNameInCode()}.{nameof(RavenDbActorMemory.SaveChangesAsync)}({_session!.Usage}, {(_context == null ? "null" : _context.Usage)}, {Actor.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }
        else
        {
            SaveChangesFrame.WriteSave(writer, _session!, _context, _cancellation!);
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6841. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_context != null)
        {
            writer.WriteComment("Mark the incoming envelope Handled in the same RavenDb save as the saga");
            writer.Write(SaveChangesFrame.FSharpQueueInboxMark(_context, _session!));
        }

        writer.WriteComment("Commit all pending changes");
        if (Actor != null)
        {
            writer.Write(
                $"do! {typeof(RavenDbActorMemory).FSharpName()}.{nameof(RavenDbActorMemory.SaveChangesAsync)}({_session!.FSharpUsage}, {(_context == null ? "null" : _context.FSharpUsage)}, {Actor.FSharpUsage}, {_cancellation!.FSharpUsage})");
        }
        else
        {
            SaveChangesFrame.WriteFSharpSave(method, writer, _session!, _context, _cancellation!);
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-6829. The commit of a handler's session, through <see cref="RavenDbInboxMarking.SaveChangesAsync" /> so a refused
/// inbox mark discards the message instead of failing it
/// </summary>
internal sealed class SaveChangesFrame : AsyncFrame, ICommitFrame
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
        writer.WriteComment("Commit any outstanding RavenDb changes");
        WriteSave(writer, _session!, _context, _cancellation!);
        Next?.GenerateCode(method, writer);
    }

    internal static void WriteSave(ISourceWriter writer, Variable session, Variable? context, Variable cancellation)
    {
        if (context == null)
        {
            writer.Write(
                $"await {session.Usage}.{nameof(IAsyncDocumentSession.SaveChangesAsync)}({cancellation.Usage}).ConfigureAwait(false);");
            return;
        }

        writer.Write(
            $"await {typeof(RavenDbInboxMarking).FullNameInCode()}.{nameof(RavenDbInboxMarking.SaveChangesAsync)}({session.Usage}, {context.Usage}, {cancellation.Usage}).ConfigureAwait(false);");
    }

    /// <summary>GH-6841. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Commit any outstanding RavenDb changes");
        WriteFSharpSave(method, writer, _session!, _context, _cancellation!);
        Next?.GenerateFSharpCode(method, writer);
    }

    /// <summary>
    /// GH-6841. The F# form of <see cref="WriteSave" />, through the same handled-elsewhere fence
    /// (<see cref="RavenDbInboxMarking.SaveChangesAsync" />) when there is a message context
    /// </summary>
    internal static void WriteFSharpSave(GeneratedMethod method, ISourceWriter writer, Variable session,
        Variable? context, Variable cancellation)
    {
        var call = context == null
            ? $"{session.FSharpUsage}.{nameof(IAsyncDocumentSession.SaveChangesAsync)}({cancellation.FSharpUsage})"
            : $"{typeof(RavenDbInboxMarking).FSharpName()}.{nameof(RavenDbInboxMarking.SaveChangesAsync)}({session.FSharpUsage}, {context.FSharpUsage}, {cancellation.FSharpUsage})";

        writer.Write(RavenDbFSharp.Await(method, call));
    }

    internal static string FSharpQueueInboxMark(Variable context, Variable session)
    {
        return
            $"{typeof(RavenDbInboxMarking).FSharpName()}.{nameof(RavenDbInboxMarking.QueueInboxMark)}({context.FSharpUsage}, {session.FSharpUsage})";
    }
}
