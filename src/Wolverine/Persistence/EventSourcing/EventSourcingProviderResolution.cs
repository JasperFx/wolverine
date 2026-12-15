using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     Finding the event sourcing integration for a read whose parameter type names no aggregate: the raw stream reads
///     (<see cref="StreamReadAttribute" />, GH-3627) and the tagged events of <see cref="ReadDcbModelAttribute" />
///     (GH-6574). Lifted out of <see cref="StreamReadAttribute" /> so both ask the same questions in the same order.
/// </summary>
internal static class EventSourcingProviderResolution
{
    /// <summary>
    ///     The ancillary store a <see cref="StorageAttribute" /> routed the chain to, then the single registered event
    ///     sourcing integration. Ambiguity is an error naming both escape hatches rather than a guess.
    /// </summary>
    /// <param name="label">The attribute's name without "Attribute", for the error messages</param>
    public static IEventSourcingFrameProvider ResolveWithoutAModelType(IChain chain, GenerationRules rules,
        IServiceContainer container, string label)
    {
        // 2. The chain was routed to an ancillary store by [Storage(typeof(IMyStore))]. Reading the
        //    primary store's events from a handler explicitly pointed at a secondary one would be wrong
        //    in a way nothing downstream could detect
        if (chain.AncillaryStoreType is { } storeType)
        {
            var ancillary = container.GetAllInstances<IAncillaryStoreFrameProvider>()
                .FirstOrDefault(x => x.Matches(storeType));

            if (ancillary?.EventSourcing is { } fromStore)
            {
                return fromStore;
            }

            throw new InvalidOperationException(
                $"This handler is routed to the ancillary store '{storeType.FullNameInCode()}', but no registered " +
                $"Wolverine persistence integration owns that store as an event store. [{label}] cannot determine " +
                "which event store to read from.");
        }

        // 3. One integration registered, so there is nothing to be ambiguous about
        var providers = rules.OrderedPersistenceProviders()
            .OfType<IEventSourcingFrameProvider>()
            .ToArray();

        if (providers.Length == 1)
        {
            return providers[0];
        }

        if (providers.Length == 0)
        {
            throw new InvalidOperationException(
                $"[{label}] requires an event store integration. Add Wolverine.Marten, Wolverine.Polecat, or " +
                "another integration that implements IEventSourcingFrameProvider, and register it with " +
                "IntegrateWithWolverine().");
        }

        throw new InvalidOperationException(
            $"[{label}] cannot tell which of {providers.Length} registered event store integrations " +
            $"({providers.Select(x => x.StoreName).Join(", ")}) these events belong to, because the parameter type " +
            "is store-agnostic and carries no aggregate type. Say which one by setting AggregateType — " +
            $"[{label}(AggregateType = typeof(MyAggregate))] — or route the handler to a specific store with " +
            "[Storage(typeof(IMyStore))].");
    }
}
