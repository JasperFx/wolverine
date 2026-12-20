using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.Persistence;

/// <summary>
/// GH-4180. The single seam that generated deduplication code calls into, in message handlers,
/// HTTP endpoints, and gRPC methods alike.
///
/// <para>
/// This exists so that codegen has ONE dependency to resolve rather than reaching through
/// <c>IWolverineRuntime.Storage.Deduplication</c> and computing the expiry inline. HTTP and gRPC
/// chains have no <see cref="Runtime.MessageContext" /> to hang the call off — the way
/// <c>AssertEagerIdempotencyAsync</c> hangs off one for message handlers — so a plain injectable
/// service is the only shape that generates identically in all three.
/// </para>
/// </summary>
public interface IMessageDeduplicator
{
    /// <summary>
    /// Claim <paramref name="deduplicationId" />. Returns <see langword="true" /> when the caller is the
    /// first to claim it and execution should continue, <see langword="false" /> when it has already
    /// been claimed inside the configured <see cref="DurabilitySettings.DeduplicationWindow" />.
    /// </summary>
    /// <param name="ancillaryStoreMarker">
    /// The <see cref="Configuration.IChain.AncillaryStoreType" /> of the chain being executed, or null for the
    /// main store, so the claim is recorded in the same store the handler writes to.
    /// </param>
    /// <remarks>
    /// GH-4505. The claim written here does <b>not</b> ride the handler's transaction, and cannot: every
    /// <see cref="IDeduplicationStore" /> Wolverine ships claims through <c>DbDataSource.CreateCommand()</c>
    /// on a connection of its own, so it is committed independently of whatever the handler is doing and
    /// survives its rollback. That is why <see cref="ReleaseAsync" /> exists. A chain whose store CAN write
    /// the claim inside the handler's own transaction never reaches this interface at all — see
    /// <see cref="IPersistenceFrameProvider.TryBuildTransactionalDeduplication" />.
    /// </remarks>
    ValueTask<bool> TryClaimAsync(string deduplicationId, Type? ancillaryStoreMarker,
        CancellationToken cancellation);

    /// <summary>
    /// Claim <paramref name="deduplicationId" /> for <paramref name="window" />, or for
    /// <see cref="DurabilitySettings.DeduplicationWindow" /> when that is null. Otherwise the same as the
    /// overload without a window.
    /// </summary>
    /// <param name="window">
    /// The chain's <see cref="DeduplicationRequirement.Window" />, set by
    /// <see cref="Attributes.DeduplicatedAttribute.WindowInSeconds" />.
    /// </param>
    /// <remarks>
    /// Optional, and defaulted to the overload without a window so that an existing implementation keeps
    /// compiling and loading. That default <b>ignores</b> <paramref name="window" /> and claims for the
    /// host-wide window, so an implementation must override this member to honour a chain's window.
    /// </remarks>
    ValueTask<bool> TryClaimAsync(string deduplicationId, TimeSpan? window, Type? ancillaryStoreMarker,
        CancellationToken cancellation)
        => TryClaimAsync(deduplicationId, ancillaryStoreMarker, cancellation);

    /// <summary>
    /// Release a claim so the id may be claimed again. Called from the failure path of a
    /// non-transactional chain — see <see cref="IDeduplicationStore.ReleaseAsync" /> for why skipping it
    /// would permanently poison the id.
    /// </summary>
    /// <param name="cancellation">
    /// The token of the execution that failed. Generated code still passes it, but Wolverine's own implementation
    /// ignores it and releases with <see cref="CancellationToken.None" />, because a cancelled execution (host
    /// shutdown, a handler timeout, a gRPC caller that cancelled) must still give the claim back. A custom
    /// implementation should ignore it as well: observing it would leave the id claimed until it expires
    /// exactly when cancelling that token is what failed the execution. GH-6679.
    /// </param>
    ValueTask ReleaseAsync(string deduplicationId, Type? ancillaryStoreMarker, CancellationToken cancellation);
}

internal class MessageDeduplicator : IMessageDeduplicator
{
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger<MessageDeduplicator> _logger;

    public MessageDeduplicator(IWolverineRuntime runtime, ILogger<MessageDeduplicator> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    public ValueTask<bool> TryClaimAsync(string deduplicationId, Type? ancillaryStoreMarker,
        CancellationToken cancellation)
        => TryClaimAsync(deduplicationId, null, ancillaryStoreMarker, cancellation);

    public ValueTask<bool> TryClaimAsync(string deduplicationId, TimeSpan? window,
        Type? ancillaryStoreMarker, CancellationToken cancellation)
        => tryClaimAsync(deduplicationId, null, window, ancillaryStoreMarker, cancellation);

    /// <summary>
    /// D1. Claim on behalf of the envelope being handled, so that a copy of the same envelope -- the one inbox
    /// recovery brings back after a node died mid-handler -- can take over the claim its earlier attempt left
    /// behind. Falls back to the envelope-less claim on a store that does not implement
    /// <see cref="IEnvelopeAwareDeduplicationStore" />.
    /// </summary>
    internal ValueTask<bool> TryClaimAsync(string deduplicationId, Guid envelopeId, TimeSpan? window,
        Type? ancillaryStoreMarker, CancellationToken cancellation)
        => tryClaimAsync(deduplicationId, envelopeId, window, ancillaryStoreMarker, cancellation);

    private async ValueTask<bool> tryClaimAsync(string deduplicationId, Guid? envelopeId, TimeSpan? window,
        Type? ancillaryStoreMarker, CancellationToken cancellation)
    {
        var store = storeFor(ancillaryStoreMarker);

        if (!store.Enabled)
        {
            // The flag is on but this store has no implementation -- NullDeduplicationStore answers
            // "yes, that's new" to everything. Failing here is the whole reason IDeduplicationStore.Enabled
            // exists: letting it through would report the application as protected while every duplicate
            // ran, with no log line and no failing test to distinguish it from a working configuration.
            throw new InvalidOperationException(
                $"Logical message deduplication is enabled, but the message store backing this chain does not implement it. See {nameof(IDeduplicationStore)} for the providers that do. GH-4180");
        }

        // Stored rather than computed at read time, so that shortening the window later cannot
        // retroactively un-claim ids that were recorded under the longer one.
        var lifetime = window ?? _runtime.Options.Durability.DeduplicationWindow;
        var expires = _runtime.Options.Durability.Clock.GetUtcNow().Add(lifetime);

        var claimed = envelopeId.HasValue && envelopeId.Value != Guid.Empty &&
                      store is IEnvelopeAwareDeduplicationStore envelopeAware
            ? await envelopeAware.TryClaimAsync(deduplicationId, envelopeId.Value, expires, cancellation)
                .ConfigureAwait(false)
            : await store.TryClaimAsync(deduplicationId, expires, cancellation).ConfigureAwait(false);

        if (!claimed)
        {
            // GH-4180: a duplicate that vanishes silently is indistinguishable from a message that was
            // lost, which is the failure mode this whole feature is supposed to remove rather than move.
            // Information rather than Debug on purpose -- this is a business event ("that work was
            // already done"), not pipeline noise, and it is rare by construction.
            _logger.LogInformation(
                "Discarding duplicate work for logical deduplication id '{DeduplicationId}'; it was already claimed within the {Window} deduplication window",
                deduplicationId, lifetime);
        }

        return claimed;
    }

    public async ValueTask ReleaseAsync(string deduplicationId, Type? ancillaryStoreMarker,
        CancellationToken cancellation)
    {
        try
        {
            // Not the execution's token: when its cancellation is what failed the execution, the claim must still be
            // given back, or the id stays claimed until it expires
            await storeFor(ancillaryStoreMarker).ReleaseAsync(deduplicationId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Never let the compensating release mask the original handler failure -- the caller is
            // already unwinding an exception that matters more than this one. The cost of swallowing it
            // is that the id stays claimed until it expires, so say so loudly enough to be actionable.
            _logger.LogError(e,
                "Failed to release the logical deduplication claim '{DeduplicationId}' after a failed execution. Retries of this work will be discarded as duplicates until the claim expires",
                deduplicationId);
        }
    }

    /// <summary>
    /// GH-5206. Is <paramref name="deduplicationId" /> claimed, without claiming it? Null when the store backing
    /// <paramref name="ancillaryStoreMarker" /> cannot say (see <see cref="IDeduplicationClaimLookup" />).
    /// </summary>
    internal async ValueTask<bool?> IsClaimedAsync(string deduplicationId, Type? ancillaryStoreMarker,
        CancellationToken cancellation)
    {
        if (storeFor(ancillaryStoreMarker) is not IDeduplicationClaimLookup lookup) return null;
        return await lookup.IsClaimedAsync(deduplicationId, cancellation).ConfigureAwait(false);
    }

    private IDeduplicationStore storeFor(Type? ancillaryStoreMarker)
    {
        var store = ancillaryStoreMarker == null
            ? _runtime.Storage
            : _runtime.Stores.FindAncillaryStore(ancillaryStoreMarker);

        return store.Deduplication;
    }
}

/// <summary>
/// D1. The claim call generated message handlers make. Public only because generated code calls it.
/// </summary>
public static class MessageDeduplicatorExtensions
{
    /// <summary>
    /// Claim <paramref name="deduplicationId" /> on behalf of <paramref name="envelope" />. With Wolverine's own
    /// <see cref="IMessageDeduplicator" /> and a store that implements
    /// <see cref="IEnvelopeAwareDeduplicationStore" />, a copy of the envelope that took the claim takes it over
    /// instead of being refused as a duplicate of itself. Anything else is the ordinary claim.
    /// </summary>
    public static ValueTask<bool> TryClaimForEnvelopeAsync(this IMessageDeduplicator deduplicator,
        string deduplicationId, Envelope? envelope, TimeSpan? window, Type? ancillaryStoreMarker,
        CancellationToken cancellation)
    {
        if (envelope != null && deduplicator is MessageDeduplicator builtIn)
        {
            return builtIn.TryClaimAsync(deduplicationId, envelope.Id, window, ancillaryStoreMarker, cancellation);
        }

        // A custom deduplicator keeps exactly the calls it had before: the window-less overload when there is no
        // window, so an implementation that never overrode the window overload behaves as it always did
        return window.HasValue
            ? deduplicator.TryClaimAsync(deduplicationId, window, ancillaryStoreMarker, cancellation)
            : deduplicator.TryClaimAsync(deduplicationId, ancillaryStoreMarker, cancellation);
    }
}
