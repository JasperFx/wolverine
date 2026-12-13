using JasperFx;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;

namespace Wolverine.Persistence.DocumentStores;

/// <summary>
///     GH-6476: which sagas a document store integration (Marten, Polecat, Fisher) may take.
/// </summary>
/// <remarks>
///     <para>
///     Every document store provider can persist any type, so it is a catch-all, and it is inserted at the front of
///     the persistence providers. An ancillary store's <c>IntegrateWithWolverine()</c> registers it too (GH-4456,
///     GH-4462, GH-4463), so in a host whose main message store is relational, with an ancillary document store
///     beside it, the document store provider came ahead of the relational store's lightweight saga storage and
///     took every saga. The generated code then opened a session on the MAIN document store, which that host does
///     not have, and failed to resolve its <c>OutboxedSessionFactory</c>.
///     </para>
///     <para>
///     The rule: a saga routed to a store (<c>[MartenStore]</c>, <c>[PolecatStore]</c>, <c>[FisherStore]</c>,
///     <c>[Storage]</c>, or a namespace/assembly policy) belongs to the integration that owns that store type. An
///     unrouted saga belongs to the main document store when the host has one, and otherwise to the
///     host's main message store. With neither, the document store provider keeps the saga, so the failure is the
///     codegen error it has always been rather than a silent fallback to in-memory saga storage.
///     </para>
/// </remarks>
internal static class DocumentStoreSagaOwnership
{
    /// <summary>
    ///     Whether this document store provider may persist the saga of <paramref name="chain" />.
    /// </summary>
    internal static bool ClaimsSagaOf(this IDocumentStoreFrameProvider provider, IChain chain,
        IServiceContainer container)
    {
        var types = provider.SessionTypes;

        if (chain.DetermineAncillaryStoreType() is { } storeType)
        {
            return storeType.CanBeCastTo(types.DocumentStore);
        }

        // A main store of this kind registers its IDocumentStore interface; an ancillary one registers only its own
        // marker interface. Not the main OutboxedSessionFactory: that is a concrete type, so the container answers
        // yes for it whether or not anything registered it, and only fails when the generated code resolves it.
        if (container.HasRegistrationFor(types.DocumentStore)) return true;

        return !container.HasRegistrationFor(typeof(IMessageStore));
    }

    /// <summary>
    ///     False only for a document store provider that leaves the saga of <paramref name="chain" /> to another
    ///     provider. Every other provider answers through its own <c>CanPersist</c> / <c>CanApply</c> as before.
    /// </summary>
    internal static bool MayPersistSagaOf(this IPersistenceFrameProvider provider, IChain chain,
        IServiceContainer container)
    {
        return provider is not IDocumentStoreFrameProvider documents || documents.ClaimsSagaOf(chain, container);
    }
}
