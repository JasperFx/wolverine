using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6372. Joins a <see cref="SlicePattern.View" /> slice to the projections registered in the application's
///     event stores that build its read model, so <c>describe-event-model</c> says what implements the view.
/// </summary>
/// <remarks>
///     <para>
///         The store's own projection source (Marten's, Polecat's, Fisher's) makes a View slice for every
///         aggregation it can name a document for, and that slice carries the projection. A projection that writes
///         documents in its own code -- a batch <c>IProjection</c>, an <c>EventProjection</c> -- has no aggregate type,
///         so the store makes no slice for it, and a declared View of its read model was reported as implemented by
///         nothing.
///     </para>
///     <para>
///         A registered projection builds a read model when the store's registration says so, and only then:
///     </para>
///     <list type="number">
///         <item>its aggregate type is the read model (a single-stream or multi-stream projection);</item>
///         <item>it declares the read model among the types it publishes (the documents an event projection
///             creates or stores, and <c>DeleteViewTypeOnTeardown&lt;T&gt;()</c>);</item>
///         <item>it names nothing it writes, and it is registered under the read model's name:
///             <c>opts.Projections.Add(new RoomAvailabilityProjection(), ProjectionLifecycle.Inline, "RoomAvailability")</c>;</item>
///         <item>GH-6713: it names nothing it writes, and its class is named after the read model,
///             <c>RoomAvailabilityProjection</c> for <c>RoomAvailability</c>, as the scaffold names one.</item>
///     </list>
///     <para>
///         The body of a projection is never read. A projection that names nothing and is registered under another
///         name is joined by declaring it on the view: <c>model.View&lt;RoomAvailability&gt;().Projects&lt;RoomAvailabilityProjection&gt;()</c>.
///         A view that already carries projections, from the store's source or a declaration, keeps them.
///     </para>
///     <para>
///         GH-6713: a projection found here is read out of the store's registry, so the view's
///         <see cref="EventModelRole.ProjectionTypes" /> are claimed on the <see cref="EventModelProvenance.Derived" />
///         rung, exactly as the store's own projection source claims them. That is what makes the slice implemented
///         (<c>SliceScaffolder.IsImplemented</c>) rather than declared-only, so <c>wolverine scaffold</c> stops
///         advising a registration the application already has. A view that declares its projection with
///         <c>Projects&lt;TProjection&gt;()</c> is implemented the same way once that projection is registered, under
///         any name.
///     </para>
/// </remarks>
public static class EventModelProjections
{
    /// <summary>
    ///     The projections registered in every <see cref="IEventStore" /> of the container, as the stores describe
    ///     them. A store that cannot describe itself contributes none: a diagnostic never takes the model down.
    /// </summary>
    public static async Task<IReadOnlyList<SubscriptionDescriptor>> RegisteredAsync(IServiceProvider services,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        var projections = new List<SubscriptionDescriptor>();
        foreach (var store in services.GetServices<IEventStore>().Distinct())
        {
            try
            {
                var usage = await store.TryCreateUsage(token).ConfigureAwait(false);
                if (usage is null) continue;

                projections.AddRange(usage.Subscriptions.Where(x => x.SubscriptionType != SubscriptionType.Subscription));
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // A store that cannot describe itself contributes nothing
            }
        }

        return projections;
    }

    /// <summary>
    ///     Does <paramref name="model" /> have a <see cref="SlicePattern.View" /> slice whose projections are not known
    ///     from the code yet -- none at all, or only declared ones (GH-6713)? Only then is it worth asking the stores.
    /// </summary>
    public static bool HasViewsWithoutProjections(EventModelDescriptor model)
        => model.Slices.Any(needsProjection);

    /// <summary>
    ///     Every <see cref="SlicePattern.View" /> slice of <paramref name="model" /> that carries no projection, with
    ///     the registered projections that build its read model as its <see cref="EventModelSliceDescriptor.ProjectionTypes" />,
    ///     claimed on the <see cref="EventModelProvenance.Derived" /> rung; and every view that declares projections,
    ///     claimed on that rung when one of them is registered (GH-6713).
    /// </summary>
    public static EventModelDescriptor WithRegisteredProjections(EventModelDescriptor model,
        IReadOnlyList<SubscriptionDescriptor> registered)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(registered);

        if (registered.Count == 0 || !HasViewsWithoutProjections(model)) return model;

        var changed = false;
        var slices = model.Slices.Select(slice =>
        {
            if (!needsProjection(slice)) return slice;

            // GH-6713: a view that declares its projections keeps them, and is implemented once one of them is registered
            if (slice.ProjectionTypes.Count > 0)
            {
                if (!slice.ProjectionTypes.Any(declared => isRegistered(declared, registered))) return slice;

                changed = true;
                return derived(slice, slice.ProjectionTypes);
            }

            var projections = new List<TypeDescriptor>();
            foreach (var readModel in slice.ReadModelTypes)
            {
                foreach (var projection in ProjectionsOf(readModel, registered))
                {
                    if (!projections.Any(x => EventModelSliceDescriptor.SameType(x, projection))) projections.Add(projection);
                }
            }

            if (projections.Count == 0) return slice;

            changed = true;
            return derived(slice, projections);
        }).ToList();

        return changed ? model with { Slices = slices } : model;
    }

    /// <summary>
    ///     The registered projections that build <paramref name="readModel" />, by the rules on
    ///     <see cref="EventModelProjections" />, in registration order.
    /// </summary>
    public static IReadOnlyList<TypeDescriptor> ProjectionsOf(TypeDescriptor readModel,
        IReadOnlyList<SubscriptionDescriptor> registered)
    {
        ArgumentNullException.ThrowIfNull(readModel);
        ArgumentNullException.ThrowIfNull(registered);

        return registered
            .Where(x => x.SubscriptionType != SubscriptionType.Subscription && x.ImplementationType is not null)
            .Where(x => builds(x, readModel))
            .Select(x => x.ImplementationType!)
            .ToList();
    }

    /// <summary>
    ///     The registered projections that name no document they write: no aggregate type and no published types, so
    ///     only their registration name or class name can join them to a view (GH-6713). <c>wolverine scaffold</c>
    ///     names them when a declared view is joined to none, since one of them may be what builds it.
    /// </summary>
    public static IReadOnlyList<TypeDescriptor> NamingNoDocument(IReadOnlyList<SubscriptionDescriptor> registered)
    {
        ArgumentNullException.ThrowIfNull(registered);

        return registered
            .Where(x => x.SubscriptionType is not (SubscriptionType.Subscription or SubscriptionType.CompositeProjection))
            .Where(x => x.ImplementationType is not null && namesNothing(x))
            .Select(x => x.ImplementationType!)
            .ToList();
    }

    private static bool builds(SubscriptionDescriptor projection, TypeDescriptor readModel)
    {
        if (projection.AggregateType is { } aggregate && EventModelSliceDescriptor.SameType(aggregate, readModel)) return true;
        if (projection.PublishedTypes.Any(x => EventModelSliceDescriptor.SameType(x, readModel))) return true;
        if (!namesNothing(projection)) return false;

        // A projection that names nothing it writes, registered under the read model's own name
        if (string.Equals(projection.Name, readModel.Name, StringComparison.Ordinal)) return true;

        // GH-6713: or named after it, RoomAvailabilityProjection for RoomAvailability, as the scaffold names one
        return projection.ImplementationType is { } implementation &&
               string.Equals(implementation.Name, readModel.Name + "Projection", StringComparison.Ordinal);
    }

    private static bool namesNothing(SubscriptionDescriptor projection)
        => projection.AggregateType is null && projection.PublishedTypes.Length == 0;

    private static bool isRegistered(TypeDescriptor projection, IReadOnlyList<SubscriptionDescriptor> registered)
        => registered.Any(x => x.SubscriptionType != SubscriptionType.Subscription && x.ImplementationType is { } implementation &&
                               EventModelSliceDescriptor.SameType(implementation, projection));

    /// <summary>
    ///     GH-6713. The view with <paramref name="projections" /> claimed on the <see cref="EventModelProvenance.Derived" />
    ///     rung. Every other role keeps the rung it had: a slice straight from one source attributes all its roles through
    ///     <see cref="EventModelSliceDescriptor.Provenance" />, so they are written out per role before the summary rises.
    /// </summary>
    private static EventModelSliceDescriptor derived(EventModelSliceDescriptor slice, IReadOnlyList<TypeDescriptor> projections)
    {
        var claimed = new Dictionary<EventModelRole, EventModelProvenance>();
        foreach (var role in Enum.GetValues<EventModelRole>())
        {
            if (slice.ProvenanceFor(role) is { } rung) claimed[role] = rung;
        }

        claimed[EventModelRole.ProjectionTypes] = EventModelProvenance.Derived;

        var summary = slice.Provenance is { } current && current.Outranks(EventModelProvenance.Derived)
            ? current
            : EventModelProvenance.Derived;

        return slice with { ProjectionTypes = projections, ClaimedBy = claimed, Provenance = summary };
    }

    private static bool needsProjection(EventModelSliceDescriptor slice)
        => slice.Pattern == SlicePattern.View && slice.HandlerType is null && slice.ReadModelTypes.Count > 0 &&
           (slice.ProjectionTypes.Count == 0 || !isDerived(slice.ProvenanceFor(EventModelRole.ProjectionTypes)));

    // GH-6713: claimed by code -- the store's own projection source, or a join made here already
    private static bool isDerived(EventModelProvenance? rung)
        => rung is { } r && r.Rank() >= EventModelProvenance.Derived.Rank();
}
