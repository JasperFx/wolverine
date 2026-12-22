using System.Data.Common;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.RDBMS.Transactions;

/// <summary>
/// GH-6819. Applies a <see cref="SqlTransactionScope" /> to a message handler chain: the begin frame first in the
/// middleware, the commit frame among the postprocessors.
/// </summary>
internal static class SqlTransactions
{
    public const string Tag = "SqlTransaction";

    /// <summary>
    /// The connection and transaction types the chain's handlers ask for
    /// </summary>
    public static Type[] RequestedTypes(IChain chain)
    {
        return chain.HandlerCalls()
            .Concat(chain.Middleware.OfType<MethodCall>())
            .SelectMany(x => x.Method.GetParameters())
            .Select(x => x.ParameterType)
            .Where(IsSqlType)
            .Distinct()
            .ToArray();
    }

    public static bool IsSqlType(Type type)
    {
        return type.CanBeCastTo<DbConnection>() || type.CanBeCastTo<DbTransaction>();
    }

    public static void Apply(HandlerChain chain)
    {
        if (chain.Tags.ContainsKey(Tag)) return;
        chain.Tags.Add(Tag, true);

        chain.Middleware.Insert(0, new BeginSqlTransaction(chain, RequestedTypes(chain)));
        chain.Postprocessors.Add(new CommitSqlTransaction());
        chain.IsTransactional = true;
    }
}

/// <summary>
/// GH-6819. Opens the <see cref="SqlTransactionScope" /> and hands the handler the connection and transaction types
/// it asked for. Implements <see cref="IFlushesMessages" /> because <see cref="CommitSqlTransaction" /> sends the
/// outgoing messages after the commit.
/// </summary>
internal class BeginSqlTransaction : AsyncFrame, IFlushesMessages
{
    private readonly IChain _chain;
    private readonly List<Variable> _typed = [];
    private Variable _context = null!;
    private Variable _cancellation = null!;

    public BeginSqlTransaction(IChain chain, IEnumerable<Type> requestedTypes)
    {
        _chain = chain;
        Scope = new Variable(typeof(SqlTransactionScope), "sqlTransactionScope", this);

        foreach (var type in requestedTypes)
        {
            _typed.Add(new Variable(type, this));
        }
    }

    public Variable Scope { get; }

    // The eager idempotency check has to run inside this transaction. A chain made transactional here no longer gets
    // it from AutoApplyIdempotencyOnNonTransactionalHandlers(), but one that already carries the call keeps it
    private bool emitsIdempotencyCheck =>
        _chain.Idempotency is IdempotencyStyle.Eager or IdempotencyStyle.Optimistic &&
        !_chain.Middleware.OfType<MethodCall>().Any(x => x.Method.Name == nameof(MessageContext.AssertEagerIdempotencyAsync));

    private string accessorFor(Variable variable)
    {
        return variable.VariableType.CanBeCastTo<DbConnection>()
            ? nameof(SqlTransactionScope.ConnectionAs)
            : nameof(SqlTransactionScope.TransactionAs);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.BlankLine();
        writer.WriteComment("GH-6819: the handler's SQL, the inbox mark and the outgoing messages in one transaction");
        writer.Write(
            $"await using var {Scope.Usage} = await {typeof(SqlTransactionScope).FullNameInCode()}.{nameof(SqlTransactionScope.BeginAsync)}({_context.Usage}, {_cancellation.Usage}).ConfigureAwait(false);");

        foreach (var variable in _typed)
        {
            writer.Write(
                $"var {variable.Usage} = {Scope.Usage}.{accessorFor(variable)}<{variable.VariableType.FullNameInCode()}>();");
        }

        if (emitsIdempotencyCheck)
        {
            writer.Write(
                $"await {_context.Usage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation.Usage}).ConfigureAwait(false);");
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.BlankLine();
        writer.WriteComment("GH-6819: the handler's SQL, the inbox mark and the outgoing messages in one transaction");
        writer.Write(
            $"use! {Scope.Usage} = {typeof(SqlTransactionScope).FSharpName()}.{nameof(SqlTransactionScope.BeginAsync)}({_context.FSharpUsage}, {_cancellation.FSharpUsage})");

        foreach (var variable in _typed)
        {
            writer.Write(
                $"let {variable.Usage} = {Scope.Usage}.{accessorFor(variable)}<{variable.VariableType.FSharpName()}>()");
        }

        if (emitsIdempotencyCheck)
        {
            writer.Write(
                $"do! {_context.FSharpUsage}.{nameof(MessageContext.AssertEagerIdempotencyAsync)}({_cancellation.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}

/// <summary>
/// GH-6819. Commits the <see cref="SqlTransactionScope" /> after the handler and its cascading messages
/// </summary>
internal class CommitSqlTransaction : AsyncFrame, ICommitFrame
{
    private Variable _scope = null!;
    private Variable _cancellation = null!;

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"await {_scope.Usage}.{nameof(SqlTransactionScope.CommitAsync)}({_cancellation.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"do! {_scope.Usage}.{nameof(SqlTransactionScope.CommitAsync)}({_cancellation.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _scope = chain.FindVariable(typeof(SqlTransactionScope));
        yield return _scope;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}
