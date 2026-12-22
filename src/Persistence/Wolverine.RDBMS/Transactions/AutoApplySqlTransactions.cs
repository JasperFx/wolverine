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
        /// GH-6819. Run every message handler that takes a <c>DbConnection</c> or <c>DbTransaction</c> parameter, or a
        /// provider's own type such as <c>NpgsqlTransaction</c> or <c>SqlTransaction</c>, in a database transaction on
        /// Wolverine's message database. Wolverine commits the handler's work, the inbox "handled" mark and the
        /// outgoing messages together, and rolls all of it back when the handler fails. The same as putting
        /// <see cref="SqlTransactionAttribute" /> on each of those handlers.
        /// </summary>
        /// <remarks>
        /// Leaves alone sagas, handlers marked <c>[NonTransactional]</c>, and handlers that are already transactional
        /// through Marten, Polecat, Fisher or EF Core.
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
    internal class AutoApplySqlTransactionsPolicy : IHandlerPolicy
    {
        public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
        {
            foreach (var chain in chains)
            {
                if (chain is SagaChain || chain.IsTransactional) continue;
                if (chain.HasAttribute<NonTransactionalAttribute>()) continue;
                if (SqlTransactions.RequestedTypes(chain).Length == 0) continue;

                SqlTransactions.Apply(chain);
            }
        }
    }
}
