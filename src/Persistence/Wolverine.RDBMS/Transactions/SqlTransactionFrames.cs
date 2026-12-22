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
/// GH-6819. Applies a <see cref="SqlTransactionScope" /> to a message handler chain or, since GH-6886, an HTTP endpoint
/// chain: the begin frame first in the middleware, the commit frame among the postprocessors.
/// </summary>
internal static class SqlTransactions
{
    public const string Tag = "SqlTransaction";

    /// <summary>
    /// The connection and transaction types the chain asks for: its handler or endpoint method, its middleware
    /// (including the <c>Before</c> a <c>Finally</c> wraps), its postprocessors and the dependencies a side effect
    /// declared
    /// </summary>
    public static Type[] RequestedTypes(IChain chain)
    {
        var parameterTypes = MethodCalls(chain)
            .SelectMany(x => x.Method.GetParameters())
            .Select(x => x.ParameterType);

        var dependencyTypes = chain is IHasDependencyTypes declared ? declared.DependencyTypes : [];

        return parameterTypes
            .Concat(dependencyTypes)
            .Where(IsSqlType)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Every method call the chain will generate before its commit, unwrapping middleware with <c>Finally</c> methods
    /// </summary>
    public static IEnumerable<MethodCall> MethodCalls(IChain chain)
    {
        foreach (var call in chain.HandlerCalls()) yield return call;

        foreach (var frame in chain.Middleware.Concat(chain.Postprocessors))
        {
            foreach (var call in unwrap(frame)) yield return call;
        }
    }

    private static IEnumerable<MethodCall> unwrap(Frame frame)
    {
        switch (frame)
        {
            case MethodCall call:
                yield return call;
                break;

            case Wolverine.Middleware.TryFinallyWrapperFrame wrapper:
                foreach (var call in unwrap(wrapper.Inner)) yield return call;
                foreach (var call in wrapper.Finallys.SelectMany(unwrap)) yield return call;
                break;
        }
    }

    public static bool IsSqlType(Type type)
    {
        return type.CanBeCastTo<DbConnection>() || type.CanBeCastTo<DbTransaction>();
    }

    public static void Apply(IChain chain)
    {
        if (chain.Tags.ContainsKey(Tag)) return;
        chain.Tags.Add(Tag, true);

        chain.Middleware.Insert(0, new BeginSqlTransaction(chain));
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

    public BeginSqlTransaction(IChain chain)
    {
        _chain = chain;
        Scope = new Variable(typeof(SqlTransactionScope), "sqlTransactionScope", this);
    }

    public Variable Scope { get; }

    // GH-6886. The connection and transaction variables are settled when the method is arranged, not when the policy
    // or attribute applied this frame, so middleware, side effects and postprocessors added by later policies get
    // them too. Idempotent: a type is only added once
    public override IEnumerable<Variable> Creates
    {
        get
        {
            foreach (var type in SqlTransactions.RequestedTypes(_chain))
            {
                if (_typed.All(x => x.VariableType != type)) _typed.Add(new Variable(type, this));
            }

            return base.Creates.ToArray();
        }
    }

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
/// GH-6819. Commits the <see cref="SqlTransactionScope" /> after the handler and its cascading messages, before an
/// HTTP endpoint writes its response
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
