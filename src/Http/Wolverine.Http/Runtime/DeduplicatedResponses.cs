using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Wolverine.Http.CodeGen;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.Http.Runtime;

/// <summary>
/// GH-4742. What a <c>[DeduplicatedWithResponse]</c> endpoint's generated code calls to claim its key, record
/// the response and release a failed claim, against the message store's
/// <see cref="IReplayableDeduplicationStore" />.
///
/// <para>
/// The store never sees the scoped key, only its SHA-256: the key carries the user and tenant verbatim, and a
/// case- or accent-insensitive collation (the SQL Server and MySQL defaults) would otherwise let "Han" be
/// answered with "han"'s response.
/// </para>
///
/// <para>
/// None of these take the request's cancellation token. A claim cancelled after the INSERT committed would be
/// orphaned, and the caller that hung up is exactly the one that will retry.
/// </para>
/// </summary>
public sealed class DeduplicatedResponses
{
    // The winner of a lost claim can be released before its row is read; retried this often, then refused.
    private const int ClaimAttempts = 3;

    private readonly IWolverineRuntime _runtime;
    private readonly ILogger<DeduplicatedResponses> _logger;
    private readonly Counter<int> _outcomes;

    public DeduplicatedResponses(IWolverineRuntime runtime, ILogger<DeduplicatedResponses> logger)
    {
        _runtime = runtime;
        _logger = logger;

        _outcomes = runtime.Meter.CreateCounter<int>(MetricsConstants.DeduplicationOutcomes, MetricsConstants.Requests,
            "Number of requests with an idempotency key or a [Deduplicated] id, by how they ended: claimed, replayed, mismatched, in_progress or duplicate");
    }

    internal void RecordOutcome(HttpContext context, ClaimOutcome outcome)
    {
        var (value, eventName) = outcome switch
        {
            ClaimOutcome.Claimed => ("claimed", WolverineTracing.DeduplicationClaimed),
            ClaimOutcome.Replayed => ("replayed", WolverineTracing.DeduplicationReplayed),
            ClaimOutcome.Mismatched => ("mismatched", WolverineTracing.DeduplicationMismatched),
            ClaimOutcome.InProgress => ("in_progress", WolverineTracing.DeduplicationInProgress),
            ClaimOutcome.Duplicate => ("duplicate", WolverineTracing.DeduplicationDuplicate),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };

        _outcomes.Add(1, new TagList
        {
            { MetricsConstants.DeduplicationOutcomeKey, value },
            { TagHttpHandlerFrame.HttpRoute, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText },
            // Routing matches the method whatever its case, so "post" would otherwise be a series of its own
            { TagHttpHandlerFrame.HttpRequestMethod, HttpMethods.GetCanonicalizedValue(context.Request.Method) },
            { MetricsConstants.SourceKey, _runtime.Options.ServiceName }
        });

        HttpHandler.RequestActivity(context)?.AddEvent(new ActivityEvent(eventName));
    }

    /// <summary>
    /// Null when this request won the claim, or has no key to claim. Otherwise the claim it lost to.
    /// </summary>
    public async ValueTask<DeduplicatedResponseClaim?> TryClaimAsync(string? deduplicationId, string? fingerprint,
        string claimToken, TimeSpan? window, Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return null;

        var store = storeFor(ancillaryStoreMarker);
        var id = StorageIdFor(deduplicationId);

        // Stored rather than computed at read time, as for [Deduplicated].
        var expires = _runtime.DurabilitySettings.Clock.GetUtcNow().Add(window ?? _runtime.Options.Durability.DeduplicationWindow);

        for (var attempt = 0; attempt < ClaimAttempts; attempt++)
        {
            if (await store.TryClaimAsync(id, fingerprint!, claimToken, expires).ConfigureAwait(false)) return null;

            var winner = await store.FindAsync(id).ConfigureAwait(false);
            if (winner != null)
            {
                _logger.LogInformation(
                    "Answering a repeat of deduplicated id '{DeduplicationId}' from its first request's claim",
                    deduplicationId);
                return winner;
            }
        }

        // Still churning: refuse as unanswered rather than run unclaimed.
        return new DeduplicatedResponseClaim(fingerprint!, null);
    }

    /// <summary>
    /// GH-5160. The claim on the key, or null when there is none or no key. For a chain whose claim is written inside its
    /// own transaction: there is nothing to claim up front, only an earlier request's committed claim to answer
    /// from.
    /// </summary>
    public async ValueTask<DeduplicatedResponseClaim?> FindAsync(string? deduplicationId, Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return null;

        var claim = await storeFor(ancillaryStoreMarker).FindAsync(StorageIdFor(deduplicationId)).ConfigureAwait(false);
        if (claim != null)
        {
            _logger.LogInformation(
                "Answering a repeat of deduplicated id '{DeduplicationId}' from its first request's claim",
                deduplicationId);
        }

        return claim;
    }

    /// <summary>
    /// GH-5160. Is <paramref name="claim" />, this attempt's own, committed? False on a store that cannot say.
    /// </summary>
    internal async ValueTask<bool> HoldsClaimAsync(PendingDeduplicatedResponseClaim claim, Type? ancillaryStoreMarker)
        => storeFor(ancillaryStoreMarker) is IReplayableDeduplicationClaimOwnership ownership &&
           await ownership.HoldsClaimAsync(claim.DeduplicationId, claim.ClaimToken).ConfigureAwait(false);

    /// <summary>
    /// GH-5160. The claim to write inside the endpoint's own transaction once its work is done, or null when there is no
    /// key or the work was not done, so nothing is claimed and a retry runs again.
    /// </summary>
    /// <param name="response">
    /// From <see cref="HttpHandler.CompleteDeduplicatedRequest{T}(HttpContext, string, T, int, bool)" />. Null for
    /// done work is a response that could not be stored: the claim is written unanswered, so repeats get 409 rather
    /// than run the work again.
    /// </param>
    public PendingDeduplicatedResponseClaim? PrepareClaim(HttpContext context, string? deduplicationId,
        string? fingerprint, DeduplicatedResponse? response, TimeSpan? window)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId) || !HttpHandler.IsDeduplicatedWorkDone(context)) return null;

        // Stored rather than computed at read time, as in TryClaimAsync.
        var expires = _runtime.DurabilitySettings.Clock.GetUtcNow().Add(window ?? _runtime.Options.Durability.DeduplicationWindow);

        return new PendingDeduplicatedResponseClaim(StorageIdFor(deduplicationId), fingerprint!,
            Guid.NewGuid().ToString(), expires, response);
    }

    /// <summary>Record the response on the claim. Null records nothing.</summary>
    public async ValueTask RecordResponseAsync(string? deduplicationId, string claimToken,
        DeduplicatedResponse? response, Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId) || response is null) return;

        try
        {
            if (!await storeFor(ancillaryStoreMarker).RecordResponseAsync(StorageIdFor(deduplicationId), claimToken, response)
                    .ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "The claim on deduplicated id '{DeduplicationId}' expired, or was taken or answered by another request, before its response could be recorded",
                    deduplicationId);
            }
        }
        catch (Exception e)
        {
            // Don't fail completed work: the claim stays unanswered and repeats get 409 until it expires.
            _logger.LogError(e,
                "Failed to record the response for deduplicated id '{DeduplicationId}'. Repeats will be refused with 409 rather than replayed until the claim expires",
                deduplicationId);
        }
    }

    /// <summary>Release the claim if no response was recorded on it.</summary>
    public async ValueTask ReleaseUnansweredAsync(string? deduplicationId, string claimToken,
        Type? ancillaryStoreMarker)
    {
        if (string.IsNullOrWhiteSpace(deduplicationId)) return;

        try
        {
            await storeFor(ancillaryStoreMarker).ReleaseUnansweredAsync(StorageIdFor(deduplicationId), claimToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Never mask the failure being unwound.
            _logger.LogError(e,
                "Failed to release the claim on deduplicated id '{DeduplicationId}' after a failed request. Retries will be refused with 409 until the claim expires",
                deduplicationId);
        }
    }

    /// <summary>The id the store keys a scoped key by.</summary>
    public static string StorageIdFor(string deduplicationId)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(deduplicationId)));

    private IReplayableDeduplicationStore storeFor(Type? ancillaryStoreMarker)
    {
        var store = messageStoreFor(_runtime, ancillaryStoreMarker);

        return store switch
        {
            IReplayableDeduplicationStore { Enabled: true } replayable => replayable,
            IReplayableDeduplicationStore => throw new InvalidOperationException(
                $"[DeduplicatedWithResponse] needs {nameof(DurabilitySettings)}.{nameof(DurabilitySettings.EnableDeduplicatedResponses)} = true. See GH-4742"),
            _ => throw new InvalidOperationException(
                $"[DeduplicatedWithResponse] needs a message store that implements {nameof(IReplayableDeduplicationStore)}, but this one is {store.GetType().Name}. Use the PostgreSQL, SQL Server, MySQL or SQLite message store. See GH-4742")
        };
    }

    // With a database per tenant, claims live in the main database; a Tenant scope still keeps them apart.
    private static IMessageStore messageStoreFor(IWolverineRuntime runtime, Type? ancillaryStoreMarker)
    {
        if (ancillaryStoreMarker != null) return runtime.Stores.FindAncillaryStore(ancillaryStoreMarker);

        return runtime.Storage is MultiTenantedMessageStore tenanted ? tenanted.Main : runtime.Storage;
    }

    /// <summary>
    /// Why the message store a chain claims in cannot back <c>[DeduplicatedWithResponse]</c>, or null when it can.
    /// For the startup warning.
    /// </summary>
    internal static string? WhyUnsupported(IWolverineRuntime runtime, Type? ancillaryStoreMarker)
        => messageStoreFor(runtime, ancillaryStoreMarker) switch
        {
            IReplayableDeduplicationStore { Enabled: true } => null,
            IReplayableDeduplicationStore =>
                $"{nameof(DurabilitySettings)}.{nameof(DurabilitySettings.EnableDeduplicatedResponses)} is off",
            var store => $"the message store ({store.GetType().Name}) does not implement {nameof(IReplayableDeduplicationStore)}"
        };
}

internal enum ClaimOutcome
{
    Claimed,
    Replayed,
    Mismatched,
    InProgress,
    Duplicate
}
