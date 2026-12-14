using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat.Codegen;

namespace Wolverine.Polecat.Persistence.Sagas;

// GH-3907: the Polecat half of the shared aggregate handler workflow's store seam. Deliberately a
// sibling of IPersistenceFrameProvider's contract rather than more members on it, so stores with no
// event sourcing never grow no-op aggregate members - but implemented on the *same class*, which is
// what lets Wolverine find it through the persistence strategies already registered on
// GenerationRules instead of a second registry that would have to know Polecat exists.
internal partial class PolecatPersistenceFrameProvider : IEventSourcingFrameProvider
{
    public string StoreName => "Polecat";

    // Wolverine.Polecat.Events and UnknownAggregateException stay public and store-side - GH-3907
    // retires nothing. The workflow only needs to recognize them, so they come over the seam rather
    // than core naming either one.
    public Type EventsCollectionType => typeof(Events);

    public Type UnknownAggregateExceptionType => typeof(UnknownAggregateException);

    // Core never writes "session.Events.FetchForWriting<T>(...)" itself. Handing back a finished frame
    // is what keeps that spelling on this side of the seam - and, since GH-6399, Polecat's batched-query
    // enlistment (IBatchableFrame), as Marten's has.
    // GH-6399: batchable, so a load alongside the handler's other batchable reads joins their batched query.
    public Frame BuildLoadAggregateFrame(AggregateLoadRequest request) => new LoadAggregateFrame(request);

    // GH-3627. Polecat's spelling of the raw stream reads, batchable since GH-6399.
    public Frame BuildFetchStreamStateFrame(Variable identity) => new FetchStreamStateFrame(identity);

    public Frame BuildFetchStreamFrame(Variable identity) => new FetchStreamFrame(identity);

    public Frame BuildFetchLatestFrame(Type aggregateType, Variable identity)
        => new FetchLatestAggregateFrame(aggregateType, identity, false);

    // GH-5901: Polecat's FetchLatest<T, TKey>(key, token) reads by natural key, through the same shared frame Marten
    // uses for its own.
    public Frame BuildFetchLatestByNaturalKeyFrame(Type aggregateType, Variable naturalKey)
        => new FetchLatestAggregateFrame(aggregateType, naturalKey, true);

    // GH-5901: the aggregate's mapped natural keys, which Polecat 6.0.0-rc.3 serves (polecat#1150) through
    // FetchLatest<T, TKey> and FetchForWriting<T, TKey>. Read off the registered projections as Fisher's twin does; the
    // owned key is TryDetermineNaturalKeyType's.
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "The aggregate type comes from handler discovery, which already roots it. Codegen-time only. See docs/guide/aot.md.")]
    public IReadOnlyList<Type> DetermineMappedNaturalKeyTypes(Type aggregateType, IChain chain,
        IServiceContainer container)
        => resolveStoreOptions(chain, container)?.Projections.All
               .OfType<JasperFx.Events.Aggregation.IAggregateProjection>()
               .SelectMany(x => x.MappedNaturalKeyDefinitions)
               .Where(x => x.AggregateType == aggregateType)
               .Select(x => x.OuterType)
               .Distinct()
               .ToArray()
           ?? [];

    public Frame BuildLoadBoundaryFrame(Type modelType) => new LoadBoundaryFrame(modelType);

    // GH-6574: the read-only DCB reads behind [ReadDcbModel], Polecat's session handed to Wolverine core's frames. No
    // batched variant, because Polecat's batched query has no AggregateByTags or QueryByTags to enlist in.
    public Frame BuildAggregateByTagsFrame(Type modelType)
        => new Wolverine.Persistence.EventSourcing.Codegen.AggregateByTagsFrame(modelType, typeof(IDocumentSession));

    public Frame BuildQueryByTagsFrame()
        => new Wolverine.Persistence.EventSourcing.Codegen.QueryByTagsFrame(typeof(IDocumentSession));

    public StreamIdentity DetermineStreamIdentity(IServiceContainer container)
        => container.Services.GetRequiredService<StoreOptions>().Events.StreamIdentity;

    /// <summary>
    /// The stream identity of the store this chain writes to. GH-5142: an ancillary store can be keyed
    /// differently from the default one.
    /// </summary>
    public StreamIdentity DetermineStreamIdentity(IChain chain, IServiceContainer container)
        => (resolveStoreOptions(chain, container) ?? container.Services.GetRequiredService<StoreOptions>())
            .Events.StreamIdentity;

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "The aggregate type comes from handler discovery, which already roots it. Codegen-time only. See docs/guide/aot.md.")]
    public Type? TryDetermineNaturalKeyType(Type aggregateType, IChain chain, IServiceContainer container)
        => resolveStoreOptions(chain, container)?.Projections
            .FindNaturalKeyDefinition(aggregateType)?.OuterType;

    /// <summary>
    /// The <see cref="StoreOptions"/> of the store this chain writes to. GH-4439, and the same reasoning as
    /// Marten's twin: <c>FindNaturalKeyDefinition</c> searches one store's registered projections, so asking
    /// the default store for an aggregate registered only on an ancillary store silently skips the
    /// natural-key branch.
    /// </summary>
    private static StoreOptions? resolveStoreOptions(IChain chain, IServiceContainer container)
    {
        if (chain.DetermineAncillaryStoreType() is { } storeType && storeType.CanBeCastTo<IDocumentStore>())
        {
            return (container.Services.GetService(storeType) as IDocumentStore)?.Options;
        }

        return container.Services.GetRequiredService<StoreOptions>();
    }
}
