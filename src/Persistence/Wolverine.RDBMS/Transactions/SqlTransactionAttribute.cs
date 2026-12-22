using JasperFx;
using JasperFx.CodeGeneration;
using Wolverine.Configuration;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Transactions;
using Wolverine.Runtime.Handlers;

namespace Wolverine.RDBMS;

/// <summary>
/// GH-6819. Runs this message handler or, since GH-6886, this HTTP endpoint in a database transaction on Wolverine's
/// message database. The handler can take a <c>DbConnection</c> and <c>DbTransaction</c>, or the provider's own
/// types such as <c>NpgsqlConnection</c> and <c>NpgsqlTransaction</c> or <c>SqlConnection</c> and
/// <c>SqlTransaction</c>, as parameters. Wolverine commits the handler's work, the inbox "handled" mark and the
/// outgoing messages together, and rolls all of it back when the handler fails. The handler must not commit the
/// transaction itself.
/// </summary>
/// <remarks>
/// Not for a handler that also uses Marten, Polecat, Fisher or EF Core, whose own transactions already cover it.
/// To apply this to every handler that takes a connection or transaction, use
/// <c>opts.Policies.AutoApplySqlTransactions()</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class SqlTransactionAttribute : ModifyChainAttribute
{
    public override void Modify(IChain chain, GenerationRules rules, IServiceContainer container)
    {
        if (chain is SagaChain)
        {
            throw new InvalidOperationException(
                $"[{nameof(SqlTransactionAttribute)}] is not supported on a saga ({chain}). A saga's storage runs its own transaction");
        }

        SqlTransactions.Apply(chain);
    }
}
