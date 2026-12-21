using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

internal class TransactionalFrame : Frame
{
    private readonly IChain _chain;
    private Variable? _cancellation;
    private Variable? _context;
    private Variable? _messageContext;
    private bool _createsSession;
    private Variable? _store;

    public TransactionalFrame(IChain chain) : base(true)
    {
        _chain = chain;
    }

    public Variable? Session { get; private set; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        Session = chain.TryFindVariable(typeof(IAsyncDocumentSession), VariableSource.NotServices);
        if (Session == null)
        {
            _createsSession = true;
            Session = new Variable(typeof(IAsyncDocumentSession), this);

            _store = chain.FindVariable(typeof(IDocumentStore));
            yield return _store;
        }
        else if (Session.Creator is BuildAsyncDocumentSession opened)
        {
            // GH-5678. Something ahead of this frame, typically middleware, asked for the session first, so it was
            // opened by the session source rather than here. It is still the session this chain saves, so it is
            // enlisted in the outbox where it is opened, before that middleware runs
            opened.EnlistInOutbox(_chain is SagaChain);
        }

        // Inside of messaging. Not sure how this is gonna work for HTTP yet
        _context = chain.TryFindVariable(typeof(IMessageContext), VariableSource.NotServices);

        if (_context != null)
        {
            yield return _context;
        }

        // GH-6825: the Eager idempotency check is a MessageContext call
        if (_chain.Idempotency != IdempotencyStyle.None)
        {
            _messageContext = chain.TryFindVariable(typeof(MessageContext), VariableSource.NotServices);
            if (_messageContext != null) yield return _messageContext;
        }

        if (Session != null)
        {
            yield return Session;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_createsSession)
        {
            writer.BlankLine();
            writer.WriteComment("Open a new document session ");
            writer.WriteComment("message context to support the outbox functionality");
            writer.Write(
                $"using var {Session!.Usage} = {_store!.Usage}.{nameof(IDocumentStore.OpenAsyncSession)}();");
            writer.Write($"{_context!.Usage}.{nameof(MessageContext.EnlistInOutbox)}(new {typeof(RavenDbEnvelopeTransaction).FullName}({Session!.Usage}, {_context.Usage}));");

            if (_chain is SagaChain)
            {
                writer.WriteComment("Use optimistic concurrency for sagas");
                writer.Write($"{Session!.Usage}.Advanced.UseOptimisticConcurrency = true;");
            }
        }

        // GH-6825: once the session is enlisted, so the check stores its Handled document in the session that
        // saves the handler's work. Nothing emitted this, so [Transactional(IdempotencyStyle.Eager)] did nothing
        if (_chain.Idempotency != IdempotencyStyle.None && _messageContext != null)
        {
            writer.BlankLine();
            writer.WriteComment("This message handler is configured for Eager idempotency checks");
            writer.Write(
                $"await {_messageContext.Usage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation!.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    /// GH-6841. The F# form of <see cref="GenerateCode" />: the session opened with <c>use</c>, enlisted in the outbox,
    /// and the Eager idempotency check awaited with <c>do!</c>
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_createsSession)
        {
            writer.BlankLine();
            writer.WriteComment("Open a new document session, enlisted in the");
            writer.WriteComment("message context to support the outbox functionality");
            RavenDbFSharp.WriteOpenSession(method, writer, Session!, _store!, _context, _chain is SagaChain);
        }

        if (_chain.Idempotency != IdempotencyStyle.None && _messageContext != null)
        {
            writer.BlankLine();
            writer.WriteComment("This message handler is configured for Eager idempotency checks");
            writer.Write(RavenDbFSharp.Await(method,
                $"{_messageContext.FSharpUsage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation!.FSharpUsage})"));
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-6841. What the RavenDb frames share when they render F#
/// </summary>
internal static class RavenDbFSharp
{
    /// <summary>
    /// A Task-returning call awaited inside the generated <c>task { }</c>. When the method body is instead the bare
    /// trailing Task expression (<see cref="AsyncMode.ReturnFromLastNode" />), the call itself is that expression
    /// </summary>
    public static string Await(GeneratedMethod method, string call)
    {
        return method.AsyncMode == AsyncMode.AsyncTask ? $"do! {call}" : call;
    }

    /// <summary>
    /// Opens the session the chain saves, the F# form of <c>using var session = store.OpenAsyncSession();</c>, and
    /// enlists it in the outbox when there is a message context to enlist it in
    /// </summary>
    public static void WriteOpenSession(GeneratedMethod method, ISourceWriter writer, Variable session,
        Variable store, Variable? context, bool useOptimisticConcurrency)
    {
        // `use` disposes the session when the task block completes, as `using var` does in C#. Outside a task block
        // the method returns its Task before that work runs, so the session is left for the scope to dispose
        var binding = method.AsyncMode == AsyncMode.AsyncTask ? "use" : "let";
        writer.Write(
            $"{binding} {session.Usage} = {store.FSharpUsage}.{nameof(IDocumentStore.OpenAsyncSession)}()");

        if (context != null)
        {
            writer.Write(
                $"{context.FSharpUsage}.{nameof(MessageContext.EnlistInOutbox)}({typeof(RavenDbEnvelopeTransaction).FSharpName()}({session.FSharpUsage}, {context.FSharpUsage}))");
        }

        if (useOptimisticConcurrency)
        {
            writer.WriteComment("Use optimistic concurrency for sagas");
            writer.Write($"{session.FSharpUsage}.Advanced.UseOptimisticConcurrency <- true");
        }
    }
}