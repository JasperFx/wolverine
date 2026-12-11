using JasperFx.Documents;
using Microsoft.Extensions.Hosting;
using SagaWorkflows.Subscriptions;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace DocumentationSamples;

// The saga diagnostics calls in the saga guide: completing a saga from outside its handlers, finding idle sagas,
// counting open sagas and reading a saga's message history
public static class SagaDiagnosticsSamples
{
    public static async Task complete_a_saga_from_outside_its_handlers(IHost host, Guid subscriptionId,
        CancellationToken cancellationToken)
    {
        #region sample_completing_a_saga_from_outside_its_handlers

        var sagas = host.GetRuntime().SagaStorage;
        var sagaType = typeof(Subscription).FullName!;

        if (sagas.SupportsSagaCompletion(sagaType))
        {
            var result = await sagas.CompleteSagaAsync(sagaType, subscriptionId,
                "The customer closed their account through support", cancellationToken);

            // Deleted, Retained, CompletionAppended, AlreadyCompleted or NotFound
            Console.WriteLine(result.Outcome);
        }

        #endregion
    }

    public static async Task complete_a_tenants_saga_from_outside_its_handlers(IHost host, Guid subscriptionId,
        CancellationToken cancellationToken)
    {
        #region sample_completing_a_tenants_saga_from_outside_its_handlers

        var sagas = host.GetRuntime().SagaStorage;
        var sagaType = typeof(Subscription).FullName!;

        // Completed where tenant1's sagas are kept: its own database, or a session or DbContext for the tenant
        if (sagas.SupportsSagaCompletion(sagaType, "tenant1"))
        {
            var result = await sagas.CompleteSagaAsync(sagaType, subscriptionId,
                "The tenant cancelled its contract", "tenant1", cancellationToken);

            Console.WriteLine(result.Outcome);
        }

        #endregion
    }

    public static async Task find_idle_sagas(IHost host, CancellationToken cancellationToken)
    {
        #region sample_finding_idle_sagas

        var idle = (ISagaIdleDiagnostics)host.GetRuntime().SagaStorage;
        var sagaType = typeof(Subscription).FullName!;

        if (idle.SupportsIdleQueries(sagaType))
        {
            var twoDaysAgo = DateTimeOffset.UtcNow.AddDays(-2);

            // How many Subscription instances have not been written for two days?
            var count = await idle.CountIdleSagasAsync(sagaType, twoDaysAgo, tenantId: null, cancellationToken);

            // And which are they, least recently modified first, 50 at a time?
            var page = await idle.QuerySagasByLastModifiedAsync(sagaType,
                SagaLastModifiedRange.Before(twoDaysAgo), new DocumentQueryOptions(1, 50), cancellationToken);
        }

        #endregion
    }

    public static async Task count_open_sagas(IHost host, CancellationToken cancellationToken)
    {
        #region sample_counting_open_sagas

        var sagas = host.GetRuntime().SagaStorage;
        var sagaType = typeof(Subscription).FullName!;

        if (sagas.SupportsSagaCounts(sagaType))
        {
            var open = await sagas.CountSagasAsync(sagaType, tenantId: null, cancellationToken);
        }

        #endregion
    }

    public static async Task read_a_sagas_history(IHost host, Guid subscriptionId, CancellationToken cancellationToken)
    {
        #region sample_reading_a_sagas_message_history

        var history = (ISagaHistoryDiagnostics)host.GetRuntime().SagaStorage;
        var page = await history.ReadSagaHistoryAsync(typeof(Subscription).FullName!, subscriptionId,
            new SagaHistoryPageRequest(Page: 1, PageSize: 50, TenantId: "acme"), cancellationToken);

        #endregion
    }
}
