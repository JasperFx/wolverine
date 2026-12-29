using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
/// The store seam for the shared aggregate handler workflow: a <b>sibling</b> of
/// <see cref="IPersistenceFrameProvider"/> rather than new members on it, so that non-event-sourcing
/// providers (EF Core, RavenDb, Cosmos) don't grow no-op aggregate members. Each event sourcing
/// integration implements this <b>on the same class</b> as its <see cref="IPersistenceFrameProvider"/>,
/// which is what makes it discoverable through the persistence strategies already registered on
/// <see cref="JasperFx.CodeGeneration.GenerationRules"/> — no second registry, and no list of known
/// stores anywhere in Wolverine core. See GH-3907, decision 5.
/// </summary>
/// <remarks>
/// <para>
/// Everything here is a fact about a store that the shared workflow cannot derive on its own. The two
/// frame-building members are the important ones: they exist so that <b>core never writes
/// <c>session.Events.SomeMethod(...)</c> into generated source</b>. No JasperFx session abstraction
/// declares the <c>.Events</c> accessor — each store surfaces its own <c>Events</c> property of its own
/// operations type — so a store hands back a finished <see cref="Frame"/> and keeps that spelling
/// entirely on its side of the seam. That also means the generated code stays byte-identical per store
/// as shared mechanism moves into core.
/// </para>
/// <para>
/// This is a genuine extension point: a store package that implements this interface and registers its
/// provider through <c>GenerationRules.AddPersistenceStrategy&lt;T&gt;()</c> lights the whole
/// <see cref="WriteModelAttribute"/> / <see cref="ReadModelAttribute"/> /
/// <see cref="DeciderFunctionAttribute"/> vocabulary up without any change to Wolverine core.
/// </para>
/// </remarks>
public interface IEventSourcingFrameProvider
{
    /// <summary>
    /// The store's display name, e.g. "Marten" or "Polecat". This is written verbatim into generated
    /// source as a comment, and into the exception messages the workflow throws when it cannot make
    /// sense of a handler signature.
    /// </summary>
    string StoreName { get; }

    /// <summary>
    /// The store's own public collection-of-events return type — <c>Wolverine.Marten.Events</c> or
    /// <c>Wolverine.Polecat.Events</c>. Both stay store-side: they are public vocabulary, and GH-3907
    /// retires nothing. The workflow only needs to recognize the type, so the seam hands it over rather
    /// than core naming either one.
    /// </summary>
    /// <remarks>
    /// Optional. A store with no such convenience type returns null — the default — and its handlers
    /// return <c>IEnumerable&lt;object&gt;</c> (or a single event) like any other, which the workflow
    /// already understands.
    /// </remarks>
    Type? EventsCollectionType => null;

    /// <summary>
    /// The exception type thrown from generated code when a required aggregate cannot be found —
    /// <c>Wolverine.Marten.UnknownAggregateException</c> or the Polecat equivalent. The seam carries it
    /// so that the shared missing-aggregate check can move into core without changing which exception
    /// type user code catches.
    /// </summary>
    Type UnknownAggregateExceptionType { get; }

    /// <summary>
    /// Build the frame that loads the aggregate's event stream for writing — the store's
    /// <c>FetchForWriting</c> / <c>FetchForExclusiveWriting</c> call. Must create exactly one variable of
    /// type <c>IEventStream&lt;TAggregate&gt;</c>; the workflow finds it there rather than through a
    /// store-specific frame type, which is what lets a store keep extras like batch-query enlistment
    /// private to itself.
    /// </summary>
    Frame BuildLoadAggregateFrame(AggregateLoadRequest request);

    /// <summary>
    /// Build the frame that reads the current state of an aggregate without opening it for writing —
    /// the store's <c>FetchLatest</c> call. Must create exactly one variable of the aggregate type.
    /// </summary>
    Frame BuildFetchLatestFrame(Type aggregateType, Variable identity);

    /// <summary>
    /// The <see cref="BuildFetchLatestFrame"/> counterpart for an aggregate found by one of its natural keys,
    /// owned or mapped: <paramref name="naturalKey"/> is the key itself, of the key's type or its nullable form,
    /// never unwrapped. Must create exactly one variable of the aggregate type. Null for a store that cannot fetch
    /// the latest state by natural key, in which case <c>[ReadModel]</c> reports that it could not determine an
    /// identity.
    /// </summary>
    /// <remarks>
    /// Defaults to null, so a provider written before this member keeps compiling and simply has no natural key
    /// reads.
    /// </remarks>
    Frame? BuildFetchLatestByNaturalKeyFrame(Type aggregateType, Variable naturalKey) => null;

    /// <summary>
    /// Build the frame that opens a Dynamic Consistency Boundary for writing — the store's
    /// <c>FetchForWritingByTags&lt;T&gt;</c> call, which reads the <see cref="EventTagQuery"/> the handler's
    /// <c>Load()</c>/<c>Before()</c> method produced. Must create exactly one variable of type
    /// <c>IEventBoundary&lt;TModel&gt;</c>; <see cref="DcbModelAttribute"/> finds it there rather than
    /// through a store-specific frame type.
    /// </summary>
    /// <remarks>
    /// Optional. DCB is a newer capability than the single-stream aggregate workflow, so a store that does
    /// not have it inherits this default and <c>[DcbModel]</c> reports that rather than failing at codegen
    /// with something obscure.
    /// </remarks>
    Frame BuildLoadBoundaryFrame(Type modelType)
        => throw new NotSupportedException(
            $"The {StoreName} integration does not support the Dynamic Consistency Boundary workflow. " +
            $"[{nameof(DcbModelAttribute).Replace("Attribute", "")}] requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(BuildLoadBoundaryFrame)}.");

    /// <summary>
    /// GH-6574. Build the frame that reads a Dynamic Consistency Boundary model <b>without</b> opening it for writing —
    /// the store's <c>AggregateByTagsAsync&lt;T&gt;</c> call over the <see cref="EventTagQuery"/> the handler's
    /// <c>Load()</c>/<c>Before()</c> method produced. Must create exactly one variable of <paramref name="modelType"/>,
    /// null when no event matches the query.
    /// </summary>
    /// <remarks>
    /// Optional, on the same terms as <see cref="BuildLoadBoundaryFrame"/>: a store that has not implemented it reports
    /// that from <c>[ReadDcbModel]</c> rather than failing at codegen with something obscure.
    /// </remarks>
    Frame BuildAggregateByTagsFrame(Type modelType)
        => throw new NotSupportedException(
            $"The {StoreName} integration does not support reading a Dynamic Consistency Boundary model. " +
            $"[{nameof(ReadDcbModelAttribute).Replace("Attribute", "")}] requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(BuildAggregateByTagsFrame)}.");

    /// <summary>
    /// GH-6574. Build the frame that reads the events a Dynamic Consistency Boundary's tag query matches — the store's
    /// <c>QueryByTagsAsync</c> call. Must create exactly one variable of type
    /// <c>IReadOnlyList&lt;JasperFx.Events.IEvent&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Optional, on the same terms as <see cref="BuildAggregateByTagsFrame"/>.
    /// </remarks>
    Frame BuildQueryByTagsFrame()
        => throw new NotSupportedException(
            $"The {StoreName} integration does not support reading the events of a Dynamic Consistency Boundary. " +
            $"[{nameof(ReadDcbModelAttribute).Replace("Attribute", "")}] requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(BuildQueryByTagsFrame)}.");

    /// <summary>
    /// Build the frame that reads a stream's <see cref="JasperFx.Events.StreamState"/> — the store's
    /// <c>FetchStreamStateAsync</c> call. Must create exactly one variable of type
    /// <c>JasperFx.Events.StreamState</c>.
    /// </summary>
    /// <remarks>
    /// GH-3627. Optional, following the <see cref="BuildLoadBoundaryFrame"/> precedent: a store that has
    /// not implemented it reports that rather than failing at codegen with something obscure. The types
    /// involved are already store-agnostic -- <c>StreamState</c> and <c>IEvent</c> live in JasperFx.Events,
    /// and <c>FetchStreamStateAsync</c> is declared on <c>IQueryEventStore</c> -- but the <c>.Events</c>
    /// accessor that reaches them is not, which is exactly what this seam exists to keep store-side.
    /// </remarks>
    Frame BuildFetchStreamStateFrame(Variable identity)
        => throw new NotSupportedException(
            $"The {StoreName} integration does not support reading raw stream state. " +
            $"[{nameof(StreamStateAttribute).Replace("Attribute", "")}] requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(BuildFetchStreamStateFrame)}.");

    /// <summary>
    /// Build the frame that reads a stream's raw events — the store's <c>FetchStreamAsync</c> call. Must
    /// create exactly one variable of type <c>IReadOnlyList&lt;JasperFx.Events.IEvent&gt;</c>.
    /// </summary>
    /// <remarks>
    /// GH-3627. Optional, on the same terms as <see cref="BuildFetchStreamStateFrame"/>.
    /// </remarks>
    Frame BuildFetchStreamFrame(Variable identity)
        => throw new NotSupportedException(
            $"The {StoreName} integration does not support reading raw stream events. " +
            $"[{nameof(StreamEventsAttribute).Replace("Attribute", "")}] requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(BuildFetchStreamFrame)}.");

    /// <summary>
    /// Whether the store identifies streams by <see cref="Guid"/> or by string key. Consulted only to
    /// pick between <c>IEvent.StreamId</c> and <c>IEvent.StreamKey</c> when the handler's input is an
    /// <c>IEvent&lt;T&gt;</c>.
    /// </summary>
    StreamIdentity DetermineStreamIdentity(IServiceContainer container);

    /// <summary>
    /// <see cref="DetermineStreamIdentity(IServiceContainer)" /> for the store this chain actually writes to.
    /// </summary>
    /// <remarks>
    /// GH-5142, the stream-identity twin of GH-4439 (natural keys) and GH-4441 (saga id types). Stream identity
    /// is configured per <b>store</b>, so an ancillary store keyed by string beside a Guid-keyed default store
    /// is perfectly legal, and asking the default store generated <c>IEvent.StreamId</c> where the chain needed
    /// <c>IEvent.StreamKey</c> (or a Guid route argument where it needed a string). Implementations should call
    /// <c>chain.DetermineAncillaryStoreType()</c>, not <see cref="IChain.AncillaryStoreType" />, which is still
    /// null at this point on an HTTP chain. The default answers for the default store, as before.
    /// </remarks>
    StreamIdentity DetermineStreamIdentity(IChain chain, IServiceContainer container)
        => DetermineStreamIdentity(container);

    /// <summary>
    /// The store's natural-key type for this aggregate, when it has one and the workflow could not find
    /// the stream identity by any other means. Return null — the default — for a store with no
    /// natural-key concept, in which case the workflow simply reports that it could not determine an
    /// aggregate id.
    /// </summary>
    /// <remarks>
    /// GH-4439: <paramref name="chain"/> is here because a natural key is registered per <b>store</b>, not
    /// per application — both Marten and Polecat answer "what is this aggregate's natural key?" by searching
    /// one store's registered projections. An implementation that asks the default store by name returns null
    /// for an aggregate registered only on an ancillary store, and the workflow then reports that it could not
    /// determine an aggregate id for a handler that is perfectly well formed. Call
    /// <c>chain.DetermineAncillaryStoreType()</c> to find the store the chain was actually routed to, falling
    /// back to the default store when it returns null — <b>not</b> <see cref="IChain.AncillaryStoreType"/>
    /// directly, which is still null at this point on an HTTP chain.
    /// </remarks>
    Type? TryDetermineNaturalKeyType(Type aggregateType, IChain chain, IServiceContainer container) => null;

    /// <summary>
    /// The types of the aggregate's <b>mapped</b> natural keys: keys whose lookup another projection owns,
    /// declared with <c>[MappedNaturalKey&lt;T&gt;]</c> or <c>[NaturalKey(SourceProjection = ...)]</c>. The
    /// aggregate's owned key is <see cref="TryDetermineNaturalKeyType"/>'s, and is not repeated here. Empty for a
    /// store without mapped keys.
    /// </summary>
    /// <remarks>
    /// Resolve the store the same way as <see cref="TryDetermineNaturalKeyType"/> (GH-4439). Every type is the
    /// key's own type, never <c>Nullable&lt;T&gt;</c>; the workflow also matches a <c>T?</c> command member.
    /// Defaults to none, so a provider written before this member keeps compiling and simply has no mapped keys.
    /// </remarks>
    IReadOnlyList<Type> DetermineMappedNaturalKeyTypes(Type aggregateType, IChain chain,
        IServiceContainer container) => [];

    /// <summary>
    /// GH-7060. Rebuild an aggregate from its stream's events alone, outside of any message and without generated code:
    /// the store's <c>session.Events.AggregateStreamAsync&lt;T&gt;(id, version)</c> on a query session of the default
    /// store, for <paramref name="tenantId"/> when one is given. Never reads a stored snapshot. <paramref name="streamId"/>
    /// is the stream's <see cref="Guid"/> or string key; <paramref name="version"/> stops the rebuild at that stream
    /// version, and 0 rebuilds from every event. Null when the stream has no events.
    /// </summary>
    /// <remarks>
    /// Used by the actors' round-trip check (<c>CheckActorRoundTripAsync</c>) to compare an event-sourced actor held in
    /// memory with the same actor rebuilt from its stream. Optional, following the
    /// <see cref="BuildLoadBoundaryFrame"/> precedent: a store that has not implemented it throws
    /// <see cref="NotSupportedException"/>, so a provider written before this member keeps compiling.
    /// </remarks>
    Task<object?> AggregateStreamAsync(Wolverine.Runtime.IWolverineRuntime runtime, Type aggregateType,
        object streamId, long version, string? tenantId, CancellationToken token)
        => throw new NotSupportedException(
            $"The {StoreName} integration cannot rebuild an aggregate from its stream outside of a message. " +
            $"The round-trip check of an event-sourced actor requires " +
            $"{nameof(IEventSourcingFrameProvider)}.{nameof(AggregateStreamAsync)}.");

    /// <summary>
    /// GH-7097. The version of a stream, for a store whose <c>FetchForWriting</c> reads a stored snapshot of an inline
    /// aggregate instead of folding the stream's events. Null for a stream that does not exist, and for a store whose
    /// <c>FetchForWriting</c> always folds the events.
    /// </summary>
    /// <remarks>
    /// Used by the actors' testing switch <c>ActorOptions.ReloadOnEveryMessage</c>: with a version here, the actor is
    /// rebuilt with <see cref="AggregateStreamAsync"/> up to that version and handed to the fetch in place of the
    /// snapshot. Defaults to null, so a provider written before this member keeps compiling.
    /// </remarks>
    Task<long?> FindSnapshottedStreamVersionAsync(Wolverine.Runtime.IWolverineRuntime runtime, object streamId,
        string? tenantId, CancellationToken token) => Task.FromResult<long?>(null);
}

internal static class EventSourcingFrameProviderExtensions
{
    /// <summary>
    /// Decide how a handler's return value becomes events on the aggregate's stream. Lifted verbatim
    /// out of both integrations' <c>AggregateHandling</c>, where the two copies had come to differ only
    /// by the store's name once GH-3907's drift reconciliation landed.
    /// </summary>
    // GH-4752: both frames are constructed DIRECTLY, with the aggregate type as a plain constructor
    // argument, rather than closed over it through CloseAndBuildAs. "AOT consumers pre-generate via
    // TypeLoadMode.Static so the reflective close never fires at runtime" — the justification that used
    // to sit here — was simply false: the chain model is still built at startup under Static, so an
    // AOT-published app ran straight into Activator.CreateInstance on a closed generic frame whose
    // constructor ILC had trimmed, and died with MissingMethodException before it could serve anything.
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Closes() only tests whether a handler parameter type closes IEventStream<>; it reads interfaces off a type already rooted by handler discovery.")]
    public static void DetermineEventCaptureHandling(this IEventSourcingFrameProvider provider, IChain chain,
        MethodCall firstCall, Type aggregateType)
    {
        var asyncEnumerable = firstCall.Creates.FirstOrDefault(x => x.VariableType == typeof(IAsyncEnumerable<object>));
        if (asyncEnumerable != null)
        {
            asyncEnumerable.UseReturnAction(_ =>
                new ApplyEventsFromAsyncEnumerableFrame(asyncEnumerable, provider.StoreName, aggregateType));

            return;
        }

        // The core Events has to be matched explicitly and ahead of the fallback: it is an
        // IWolverineReturnType, which is exactly what the fallback excludes, so leaving it to be
        // picked up implicitly would skip it (GH-3941).
        var eventsVariable = firstCall.Creates.FirstOrDefault(x => x.VariableType == provider.EventsCollectionType) ??
                             firstCall.Creates.FirstOrDefault(x => x.VariableType == typeof(EventsToAppend)) ??
                             firstCall.Creates.FirstOrDefault(x =>
                                 x.VariableType.CanBeCastTo<IEnumerable<object>>() &&
                                 !x.VariableType.CanBeCastTo<IWolverineReturnType>());

        if (eventsVariable != null)
        {
            eventsVariable.UseReturnAction(
                v => new RegisterEventsFrame(eventsVariable, aggregateType).WrapIfNotNull(v),
                $"Append events to the {provider.StoreName} event stream");

            return;
        }

        // If there's no return value of Events or IEnumerable<object>, and there's also no parameter of IEventStream<Aggregate>,
        // then assume that the default behavior of each return value is to be an event
        if (!firstCall.Method.GetParameters().Any(x => x.ParameterType.Closes(typeof(IEventStream<>))))
        {
            chain.ReturnVariableActionSource = new EventCaptureActionSource(aggregateType);
        }
    }
}
