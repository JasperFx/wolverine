using Microsoft.Azure.Cosmos;
using Wolverine.CosmosDb.Internals;
using Wolverine.Runtime;

namespace Wolverine.CosmosDb;

public class CosmosDbOutbox : MessageContext, ICosmosDbOutbox
{
    public CosmosDbOutbox(IWolverineRuntime runtime, Container container) : base(runtime)
    {
        Enroll(container);
    }

    public void Enroll(Container container)
    {
        Container = container;
        Transaction = new CosmosDbEnvelopeTransaction(container, this);
    }

    /// <summary>
    /// Flush out any outgoing outbox'd messages
    /// </summary>
    /// <param name="cancellation"></param>
    public async Task SaveChangesAsync(CancellationToken cancellation = default)
    {
        // GH-6827: committed, so a later failure keeps what was written
        if (Transaction is CosmosDbEnvelopeTransaction transaction) transaction.Committed();

        // An explicit flush from user code, so MultiFlushMode governs it (GH-5886)
        await FlushOutgoingMessagesAsync();
    }

    public Container Container { get; private set; } = null!;
}
