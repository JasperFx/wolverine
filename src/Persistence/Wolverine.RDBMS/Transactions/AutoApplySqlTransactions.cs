using JasperFx;
using JasperFx.CodeGeneration;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Transactions;
using Wolverine.Runtime.Handlers;

namespace Wolverine.RDBMS
{
    public static class SqlTransactionPolicyExtensions
    {
        /// <summary>
        /// GH-6819. Run every message handler and HTTP endpoint that takes a <c>DbConnection</c> or <c>DbTransaction</c>
        /// parameter, or a provider's own type such as <c>NpgsqlTransaction</c> or <c>SqlTransaction</c>, in a database
        /// transaction on Wolverine's message database. Wolverine commits the handler's work, the inbox "handled" mark and the
        /// outgoing messages together, and rolls all of it back when the handler fails. The same as putting
        /// <see cref="SqlTransactionAttribute" /> on each of those handlers.
        /// </summary>
        /// <remarks>
        /// Leaves alone handlers marked <c>[NonTransactional]</c> and handlers that are already transactional through
        /// Marten, Polecat, Fisher or EF Core. A saga stored in the lightweight saga tables joins its storage's
        /// transaction; a saga stored anywhere else is refused at startup.
        /// </remarks>
        public static IPolicies AutoApplySqlTransactions(this IPolicies policies)
        {
            policies.Add(new AutoApplySqlTransactionsPolicy());
            return policies;
        }
    }
}

namespace Wolverine.RDBMS.Transactions
{
    // GH-6886. An IChainPolicy, so Wolverine.HTTP endpoints are covered as well as message handlers. It runs after
    // the other policies, whatever order they were registered in, so it sees the middleware they add
    internal class AutoApplySqlTransactionsPolicy : IChainPolicy, IRunsAfterOtherPolicies
    {
        public void Apply(IReadOnlyList<IChain> chains, GenerationRules rules, IServiceContainer container)
        {
            foreach (var chain in chains)
            {
                // GH-6886: a saga joins its lightweight saga storage's transaction, or is refused at startup
                if (chain is not SagaChain && chain.IsTransactional) continue;
                if (chain.HasAttribute<NonTransactionalAttribute>()) continue;
                if (SqlTransactions.RequestedTypes(chain).Length == 0) continue;

                SqlTransactions.Apply(chain, rules, container);
            }
        }
    }
}
