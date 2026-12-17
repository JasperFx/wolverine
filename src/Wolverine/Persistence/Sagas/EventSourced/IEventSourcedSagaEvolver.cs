using JasperFx.Events;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Sagas;

/// <summary>
/// GH-6731. A store's own live aggregation of an event-sourced saga: the saga's state once the events a handler appended
/// to its stream, and not yet saved, apply. Registered for each event-sourced saga type by the Marten, Polecat and Fisher
/// integrations, which aggregate with the projection the store keeps the saga by. A child saga's report to its parent
/// carries this state, in the same unit of work as the child's events.
/// </summary>
internal interface IEventSourcedSagaEvolver
{
    /// <summary>
    /// The saga's state after <paramref name="events" />. <paramref name="state" /> is never changed: the store's Inline
    /// snapshot may start from that same instance when the session saves
    /// </summary>
    ValueTask<TSaga?> EvolveAsync<TSaga>(MessageContext context, TSaga? state, IReadOnlyList<IEvent> events,
        CancellationToken token) where TSaga : EventSourcedSaga;
}
