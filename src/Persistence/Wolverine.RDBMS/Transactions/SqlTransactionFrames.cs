using System.Data.Common;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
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

        // GH-6886. A saga chain sorts its methods into these when it generates code, and clears its handler calls
        if (chain is SagaChain saga)
        {
            var sorted = saga.StartingCalls.Concat(saga.ExistingCalls).Concat(saga.NotFoundCalls)
                .Concat(saga.IdNotProvidedCalls).Concat(saga.CompensateCalls);
            foreach (var call in sorted) yield return call;
        }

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

    public static void Apply(IChain chain, GenerationRules rules, IServiceContainer container)
    {
        if (chain.Tags.ContainsKey(Tag)) return;

        if (chain is SagaChain saga)
        {
            applyToSaga(saga, rules, container);
            return;
        }

        // GH-6886. The tag doubles as what lets a [Deduplicated] claim ride this transaction
        chain.Tags.Add(Tag, SqlTransactionDeduplication.Instance);

        chain.Middleware.Insert(0, new BeginSqlTransaction(chain));
        chain.Postprocessors.Add(new CommitSqlTransaction(chain));
        chain.IsTransactional = true;

        // GH-6886. Moves the commit after any After method added later that uses the transaction
        chain.Tags[CommitPlacement.Key] = CommitPlacement.Instance;
    }

    /// <summary>
    /// Does this frame call a method that takes a connection or transaction?
    /// </summary>
    public static bool UsesSqlTypes(Frame frame)
    {
        return unwrap(frame).Any(call => call.Method.GetParameters().Any(x => IsSqlType(x.ParameterType)));
    }

    /// <summary>
    /// GH-6886. Keeps the commit after every postprocessor that uses the transaction, such as a middleware
    /// <c>After</c> method a later policy, an attribute or the handler type itself added after the commit was placed
    /// </summary>
    internal class CommitPlacement : IFinalizesChain
    {
        public const string Key = "SqlTransactionCommitPlacement";
        public static readonly CommitPlacement Instance = new();

        public void FinalizeChain(IChain chain)
        {
            var commit = chain.Postprocessors.OfType<CommitSqlTransaction>().FirstOrDefault();
            if (commit == null) return;

            var index = chain.Postprocessors.IndexOf(commit);
            var lastUser = chain.Postprocessors.FindLastIndex(UsesSqlTypes);
            if (lastUser <= index) return;

            chain.Postprocessors.RemoveAt(index);

            // The removal shifted the last user down by one, so this lands just after it
            chain.Postprocessors.Insert(lastUser, commit);
        }
    }

    // GH-6886. A saga whose state is in the lightweight saga tables already runs in a transaction on the message
    // database, so the handler joins that one. Any other saga storage is refused here, at startup
    private static void applyToSaga(SagaChain chain, GenerationRules rules, IServiceContainer container)
    {
        var provider = rules.GetPersistenceProviders(chain, container);
        if (provider is not LightweightSagaPersistenceFrameProvider || chain.IsEventSourced)
        {
            throw new InvalidOperationException(
                $"Saga {chain.SagaType.FullNameInCode()} handles {chain.MessageType.FullNameInCode()} with a {nameof(DbConnection)} or {nameof(DbTransaction)} in a SQL transaction ([SqlTransaction] or AutoApplySqlTransactions()), but its state is stored by {provider.GetType().FullNameInCode()}, which runs its own transaction. Only a saga in the lightweight saga tables of Wolverine's relational message database can join it. Use that store's own session in the handler instead.");
        }

        chain.Tags.Add(Tag, true);
        chain.Middleware.Add(new UseSagaSqlTransaction(chain));
        chain.Postprocessors.Add(new MarkHandledInSagaTransaction(chain));
    }

    /// <summary>
    /// The variable the lightweight saga storage frame creates
    /// </summary>
    public static Variable SagaStorageVariable(SagaChain chain)
    {
        return chain.Middleware.OfType<EnrollAndFetchSagaStorageFrame>().FirstOrDefault()?.Variable
               ?? throw new InvalidOperationException(
                   $"Saga {chain.SagaType.FullNameInCode()} takes a {nameof(DbConnection)} or {nameof(DbTransaction)} in a SQL transaction, but it is not stored in the lightweight saga tables");
    }

    /// <summary>
    /// Adds a variable created by <paramref name="creator" /> for each connection or transaction type the chain asks
    /// for that it does not have yet. Called when the method is arranged, not when the frame is applied, so
    /// middleware, side effects and postprocessors added by later policies get them too
    /// </summary>
    public static void AddRequestedVariables(IChain chain, Frame creator, List<Variable> typed)
    {
        foreach (var type in RequestedTypes(chain))
        {
            if (typed.All(x => x.VariableType != type)) typed.Add(new Variable(type, creator));
        }
    }

    public static string AccessorFor(Variable variable)
    {
        return variable.VariableType.CanBeCastTo<DbConnection>()
            ? nameof(SqlTransactionScope.ConnectionAs)
            : nameof(SqlTransactionScope.TransactionAs);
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
            SqlTransactions.AddRequestedVariables(_chain, this, _typed);
            return base.Creates.ToArray();
        }
    }

    // The eager idempotency check has to run inside this transaction. A chain made transactional here no longer gets
    // it from AutoApplyIdempotencyOnNonTransactionalHandlers(), but one that already carries the call keeps it
    private bool emitsIdempotencyCheck =>
        _chain.Idempotency is IdempotencyStyle.Eager or IdempotencyStyle.Optimistic &&
        !_chain.Middleware.OfType<MethodCall>().Any(x => x.Method.Name == nameof(MessageContext.AssertEagerIdempotencyAsync));

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.BlankLine();
        writer.WriteComment("GH-6819: the handler's SQL, the inbox mark and the outgoing messages in one transaction");
        writer.Write(
            $"await using var {Scope.Usage} = await {typeof(SqlTransactionScope).FullNameInCode()}.{nameof(SqlTransactionScope.BeginAsync)}({_context.Usage}, {_cancellation.Usage}).ConfigureAwait(false);");

        foreach (var variable in _typed)
        {
            writer.Write(
                $"var {variable.Usage} = {Scope.Usage}.{SqlTransactions.AccessorFor(variable)}<{variable.VariableType.FullNameInCode()}>();");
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
                $"let {variable.Usage} = {Scope.Usage}.{SqlTransactions.AccessorFor(variable)}<{variable.VariableType.FSharpName()}>()");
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
    private readonly IChain _chain;
    private Variable _scope = null!;
    private Variable _cancellation = null!;

    public CommitSqlTransaction(IChain chain)
    {
        _chain = chain;
    }

    // GH-6886. A method that uses the transaction after it was committed would fail on every message, so refuse it
    // when the code is generated. The finalizer moves the commit after every such method it can see; this is what is
    // left for anything added later still
    private void assertNothingUsesTheTransactionAfterTheCommit()
    {
        var index = _chain.Postprocessors.IndexOf(this);
        if (index < 0) return;

        var late = _chain.Postprocessors.Skip(index + 1).FirstOrDefault(SqlTransactions.UsesSqlTypes);
        if (late == null) return;

        throw new InvalidOperationException(
            $"{_chain} runs {late} after Wolverine commits its SQL transaction ([SqlTransaction] or AutoApplySqlTransactions()), but it takes a {nameof(DbConnection)} or {nameof(DbTransaction)}. It was added after the commit was placed, by a policy that runs after the SQL transaction policy (such as an IHttpPolicy). Add it in a message handler policy or IChainPolicy, or as middleware, instead.");
    }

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
        assertNothingUsesTheTransactionAfterTheCommit();

        _scope = chain.FindVariable(typeof(SqlTransactionScope));
        yield return _scope;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}
