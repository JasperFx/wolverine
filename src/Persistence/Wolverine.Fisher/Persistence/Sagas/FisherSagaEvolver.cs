using JasperFx.Events;
using Fisher;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Fisher.Persistence.Sagas;

/// <summary>
/// GH-6731. Fisher's own live aggregation of an event-sourced saga, for the report a child saga sends its parent: the
/// saga's state with the events its handler appended applied, before the session saves them
/// </summary>
internal sealed class FisherSagaEvolver : IEventSourcedSagaEvolver
{
    private readonly StoreOptions _options;

    public FisherSagaEvolver(StoreOptions options)
    {
        _options = options;
    }

    public async ValueTask<TSaga?> EvolveAsync<TSaga>(MessageContext context, TSaga? state, IReadOnlyList<IEvent> events,
        CancellationToken token) where TSaga : EventSourcedSaga
    {
        // A copy: the Inline snapshot may start from the very instance FetchForWriting loaded, and would apply the
        // same events again
        Weasel.Core.ISerializer serializer = _options.Serializer;
        var copy = state == null ? null : serializer.FromJson<TSaga>(serializer.ToJson(state));

        // The session the saga's handler writes with. Only an Apply method that takes a session uses it
        var session = (context.Transaction as FisherEnvelopeTransaction)?.Session;
        return await _options.Projections.AggregatorFor<TSaga>().BuildAsync(events, session!, copy, token)
            .ConfigureAwait(false);
    }
}
