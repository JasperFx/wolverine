using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Azure.Cosmos;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.CosmosDb.Internals;

internal class TransactionalFrame : Frame
{
    private readonly IChain _chain;
    private Variable? _context;
    private Variable? _cancellation;

    public TransactionalFrame(IChain chain) : base(true)
    {
        _chain = chain;
    }

    public Variable? Container { get; private set; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        // Container is resolved from DI (registered by UseCosmosDbPersistence)
        Container = chain.FindVariable(typeof(Container));
        yield return Container;

        _context = chain.TryFindVariable(typeof(MessageContext), VariableSource.NotServices);

        if (_context != null)
        {
            yield return _context;
        }

        if (_chain.Idempotency != IdempotencyStyle.None)
        {
            _cancellation = chain.FindVariable(typeof(CancellationToken));
            yield return _cancellation;
        }
    }

    // GH-6825: once the container is enlisted, so the check goes through CosmosDbEnvelopeTransaction, which
    // creates the Handled document and deletes it again if the attempt fails. Nothing emitted this, so
    // [Transactional(IdempotencyStyle.Eager)] did nothing on Cosmos DB
    private bool emitsIdempotencyCheck => _chain.Idempotency != IdempotencyStyle.None && _context != null;

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_context != null)
        {
            writer.BlankLine();
            writer.WriteComment("Enlist in CosmosDB outbox transaction");
            writer.Write(
                $"{_context.Usage}.{nameof(MessageContext.EnlistInOutbox)}(new {typeof(CosmosDbEnvelopeTransaction).FullName}({Container!.Usage}, {_context.Usage}));");
        }

        if (emitsIdempotencyCheck)
        {
            writer.BlankLine();
            writer.WriteComment("This message handler is configured for Eager idempotency checks");
            writer.Write(
                $"await {_context!.Usage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation!.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_context != null)
        {
            writer.BlankLine();
            writer.WriteComment("Enlist in CosmosDB outbox transaction");
            // EnlistInOutbox is synchronous (void); the envelope transaction is a public type so the
            // generated F# in a separate assembly can construct it.
            writer.Write(
                $"{_context.FSharpUsage}.{nameof(MessageContext.EnlistInOutbox)}({typeof(CosmosDbEnvelopeTransaction).FSharpName()}({Container!.FSharpUsage}, {_context.FSharpUsage}))");
        }

        if (emitsIdempotencyCheck)
        {
            writer.BlankLine();
            writer.WriteComment("This message handler is configured for Eager idempotency checks");
            writer.Write(
                $"do! {_context!.FSharpUsage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation!.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}
