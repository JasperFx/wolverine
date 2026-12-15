using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wolverine.Http.CodeGen;
using Wolverine.Http.Policies;
using Wolverine.Persistence;
using Wolverine.Persistence.Codegen;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Http;

// GH-4742. [DeduplicatedWithResponse], woven on its own: nothing here touches the [Deduplicated] path.
public partial class HttpChain
{
    /// <summary>
    /// GH-4742. Deduplicate on an idempotency key and answer a repeat with the first response, or null for
    /// none. See <see cref="DeduplicatedWithResponseAttribute" />.
    /// </summary>
    public DeduplicatedWithResponseRequirement? DeduplicatedWithResponse { get; set; }

    private const DeduplicationScope KnownDeduplicationScopes =
        DeduplicationScope.Tenant | DeduplicationScope.User | DeduplicationScope.Endpoint;

    /// <summary>
    /// Refuses a defect in the endpoint's own declaration, which every host that discovers it shares. Called from
    /// the constructor, once the attributes have been applied.
    /// </summary>
    private void validateDeduplicatedWithResponse()
    {
        if (DeduplicatedWithResponse is not { } requirement) return;

        // GH-5617. [DeduplicatedWithResponse] with no scope takes it from WolverineHttpOptions.DeduplicateWithResponse(),
        // which runs later as a policy. Validated in FinalizeDeduplicatedWithResponse() instead
        if (requirement.InheritsScope) return;

        assertDeduplicatedWithResponseIsValid(requirement);
        _validatedDeduplicatedWithResponse = requirement;
    }

    private DeduplicatedWithResponseRequirement? _validatedDeduplicatedWithResponse;
    private bool _producesMissingKey;
    private bool _producesRefusals;

    /// <summary>
    /// After the policies, before the endpoint is built: validate a requirement a policy set or completed, at
    /// startup like one from the attribute, and register the refusal codes. A policy may change whether a key is
    /// required, so the codes wait until here.
    /// </summary>
    internal void FinalizeDeduplicatedWithResponse()
    {
        if (DeduplicatedWithResponse is not { } requirement) return;

        if (!ReferenceEquals(requirement, _validatedDeduplicatedWithResponse))
        {
            assertDeduplicatedWithResponseIsValid(requirement);
            _validatedDeduplicatedWithResponse = requirement;
        }

        if (requirement.Required && !_producesMissingKey)
        {
            Metadata.Produces<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json");
            _producesMissingKey = true;
        }

        if (!_producesRefusals)
        {
            Metadata.Produces<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json");
            Metadata.Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity, "application/problem+json");
            _producesRefusals = true;
        }
    }

    /// <summary>
    /// GH-5617. Whether <c>[DeduplicatedWithResponse]</c> could apply to this endpoint as it is shaped: it returns a
    /// resource written as JSON or a replayable <see cref="IResult" />, and has no <c>[Deduplicated]</c>.
    /// <see cref="WolverineHttpOptions.DeduplicateWithResponse" /> skips the endpoints where it could not, rather than
    /// failing startup. A custom <see cref="Resources.IResourceWriterPolicy" /> is not seen here, and is still refused
    /// when the endpoint is compiled.
    /// </summary>
    internal bool CanDeduplicateWithResponse()
    {
        if (Deduplication != null || !HasResourceType()) return false;

        if (typeof(IResult).IsAssignableFrom(ResourceType)) return HttpHandler.CanReplayResultOf(ResourceType!);

        // Written as text, as a bare status code, or by the handler's own WriteResponse methods, never as JSON
        if (ResourceType == typeof(string) || ResourceType == typeof(int)) return false;
        return ContentNegotiation.ContentNegotiationWriterPolicy.DiscoverWriteMethods(Method.HandlerType).Count == 0;
    }

    /// <summary>GH-5617. Marked <see cref="DisableDeduplicatedWithResponseAttribute" />, on the method or its class.</summary>
    internal bool OptsOutOfDeduplicatedWithResponse()
        => Method.Method.HasAttribute<DisableDeduplicatedWithResponseAttribute>() ||
           Method.HandlerType.HasAttribute<DisableDeduplicatedWithResponseAttribute>();

    private void assertDeduplicatedWithResponseIsValid(DeduplicatedWithResponseRequirement requirement)
    {
        if (requirement.InheritsScope)
        {
            throw new InvalidHttpDeduplicationException(
                $"[DeduplicatedWithResponse] on {Description} needs a {nameof(DeduplicationScope)}: it names none, and no WolverineHttpOptions.DeduplicateWithResponse() call covers this endpoint to give it one. Pass a scope to the attribute, or widen that call's filter. See GH-5617");
        }

        if (requirement.Scope == DeduplicationScope.None)
        {
            throw new InvalidHttpDeduplicationException(
                $"[DeduplicatedWithResponse] on {Description} needs a {nameof(DeduplicationScope)}: a stored response is replayed to anyone who presents the same key and request. Use DeduplicationScope.User, or Tenant | User. See GH-4742");
        }

        // An undefined bit would pass as "scoped" while scoping by nothing.
        if ((requirement.Scope & ~KnownDeduplicationScopes) != 0)
        {
            throw new InvalidHttpDeduplicationException(
                $"[DeduplicatedWithResponse] on {Description} has an unknown {nameof(DeduplicationScope)} value {(int)requirement.Scope}. See GH-4742");
        }

        if (Deduplication != null)
        {
            throw new InvalidHttpDeduplicationException(
                $"{Description} has both [Deduplicated] and [DeduplicatedWithResponse]. Use one. See GH-4742");
        }

        if (!HasResourceType())
        {
            throw new InvalidHttpDeduplicationException(
                $"[DeduplicatedWithResponse] on {Description} returns no resource, so a repeat has no response to replay. Use [Deduplicated] instead. See GH-4742");
        }

        if (typeof(IResult).IsAssignableFrom(ResourceType) && !HttpHandler.CanReplayResultOf(ResourceType!))
        {
            throw new InvalidHttpDeduplicationException(
                $"{Description} has [DeduplicatedWithResponse], which replays the response as its status, System.Text.Json body and Location, but this endpoint returns {ResourceType!.FullNameInCode()}, which writes its response another way. Return Ok, Created, Accepted, NoContent, StatusCode or Empty results, or a resource written as JSON. See GH-4742");
        }
    }

    /// <summary>
    /// Front of the middleware, as for [Deduplicated]: refuse a repeat before any work happens. Called from
    /// AssembleTypes, and idempotent.
    /// </summary>
    private void applyDeduplicatedWithResponse(GenerationRules rules, IServiceContainer container)
    {
        if (DeduplicatedWithResponse is not { } requirement) return;
        if (Middleware.OfType<ClaimDeduplicatedResponseFrame>().Any()) return;
        if (Middleware.OfType<AnswerExistingDeduplicatedResponseFrame>().Any()) return;

        // Again: a policy may have set either requirement since construction.
        assertDeduplicatedWithResponseIsValid(requirement);

        var key = ResolveDeduplicationId(new DeduplicationRequirement
        {
            Source = requirement.Source,
            Key = requirement.Key
        });

        var frames = new List<Frame>();

        if (requirement.Required)
        {
            var missing = new DeduplicationIdMissingFrame(key);
            frames.Add(missing);
            frames.Add(new DeduplicationProblemDetailsFrame(missing.Variable, StatusCodes.Status400BadRequest,
                $"This endpoint requires a '{requirement.KeyName}' idempotency key"));
        }

        var scoped = new ScopeDeduplicationIdFrame(key, requirement.Scope, Description);
        var fingerprint = new DeduplicationFingerprintFrame(scoped.Variable);

        frames.Add(scoped);
        frames.Add(fingerprint);

        if (tryApplyTransactionalDeduplicatedWithResponse(requirement, scoped.Variable, fingerprint.Variable, rules,
                container, frames))
        {
            Middleware.InsertRange(0, frames);
            return;
        }

        var claim = new ClaimDeduplicatedResponseFrame(scoped.Variable, fingerprint.Variable, requirement.Window,
            AncillaryStoreType, requirement.KeyName);
        frames.Add(claim);
        var release = new ReleaseUnansweredDeduplicatedResponseFrame(scoped.Variable, claim.ClaimToken, AncillaryStoreType);
        frames.Add(release);

        // GH-5165. Where the commit call can still throw after the database has committed (on Marten, the outbox flush
        // and session listeners), hear about the commit itself, so the release above keeps the claim over committed work
        if (rules.GetPersistenceProviders(this, container) is IDatabaseCommitHookProvider commits &&
            commits.TryBuildDatabaseCommitHook(this, MarkDatabaseCommittedMethod, out var hook))
        {
            release.KeepClaimOverCommittedWork = true;
            frames.Add(hook);
        }

        Middleware.InsertRange(0, frames);

        // After IHttpAware and any commit, before the flush. The response writer is appended later, in
        // DetermineFrames, so this lands before it too.
        //
        // Both shapes of flush have to be matched. A persistence provider's own flush frame implements
        // IFlushesMessages (EF Core's FlushOutboxAfterCommit); the plain FlushOutgoingMessages that a chain
        // with no provider gets does NOT implement it, which is the whole point of the interface -- it marks
        // "something else already flushes, do not add one of these". GH-4742 shipped with only the
        // FlushOutgoingMessages half, so on EF Core the FindIndex returned -1, the record frame was appended
        // LAST, and a flush that threw left committed work with an unanswered claim: the finally released it
        // and the client's retry re-ran the handler over work that was already done.
        var flush = Postprocessors.FindIndex(x => x is FlushOutgoingMessages or IFlushesMessages);
        Postprocessors.Insert(flush < 0 ? Postprocessors.Count : flush,
            new RecordDeduplicatedResponseFrame(scoped.Variable, claim.ClaimToken, ResourceVariable ?? Method.Creates.First(),
                MissingResponseBodyStatusCode, requirement.StoreBody, AncillaryStoreType));
    }

    /// <summary>
    /// GH-5160. When the provider that owns this chain's transaction can write the claim inside it: nothing is claimed up
    /// front, and the claim and its response are written with the work, just before the commit. A rollback, or a
    /// crash before the commit, leaves no claim; a commit leaves the claim answered. There is no release and no
    /// record to fail afterwards. See <see cref="ITransactionalReplayableDeduplicationProvider" />.
    /// </summary>
    private bool tryApplyTransactionalDeduplicatedWithResponse(DeduplicatedWithResponseRequirement requirement,
        Variable scoped, Variable fingerprint, GenerationRules rules, IServiceContainer container, List<Frame> frames)
    {
        // The endpoint's own choice, either way, else the application-wide default
        if (!(requirement.ExplicitClaimInTransaction ?? _parent.DefaultClaimInTransaction)) return false;
        var asked = requirement.ExplicitClaimInTransaction.HasValue;

        if (rules.GetPersistenceProviders(this, container) is not ITransactionalReplayableDeduplicationProvider
            provider)
        {
            reportClaimInTransactionFallsBack(container, asked,
                "its persistence cannot write the claim inside its transaction; only Marten can today");
            return false;
        }

        var resource = ResourceVariable ?? Method.Creates.First();

        // GH-5721. A response read after the commit that the store can build before it instead, as UpdatedAggregate's
        // FetchLatest can be Marten's ProjectLatestForCommit: the aggregate as the commit will write it
        var creator = resource.Creator;
        string? whyNotBeforeCommit = null;
        Frame[]? beforeCommit = null;
        if (creator is IHasBeforeCommitResponse alternative && Postprocessors.Contains(creator))
        {
            whyNotBeforeCommit = alternative.WhyNotBeforeCommit(this, container);
            if (whyNotBeforeCommit == null)
            {
                (beforeCommit, resource) = alternative.BuildBeforeCommitResponse();
            }
        }

        var prepare = new PrepareDeduplicatedResponseClaimFrame(scoped, fingerprint, resource,
            MissingResponseBodyStatusCode, requirement.StoreBody, requirement.Window);
        var storageId = new DeduplicationStorageIdFrame(scoped);

        // As [Deduplicated] on Marten: the lookup may join a batch only when the key is required
        if (!provider.TryBuildTransactionalReplayableDeduplication(this, storageId.Variable, requirement.Required,
                prepare.Variable, container, out var transactional))
        {
            reportClaimInTransactionFallsBack(container, asked,
                "it does not commit through Wolverine's Marten transactional middleware on a single-database store with the PostgreSQL message store in the same database");
            return false;
        }

        var commit = Postprocessors.IndexOf(transactional.Commit);
        if (commit < 0) return false;

        if (beforeCommit != null)
        {
            // Only once the provider has agreed to claim in the transaction: the response moves ahead of the commit
            Postprocessors.Remove(creator!);
            commit = Postprocessors.IndexOf(transactional.Commit);
            Postprocessors.InsertRange(commit, beforeCommit);
            commit += beforeCommit.Length;
            ResourceVariable = resource;
        }
        else if (creator != null && Postprocessors.IndexOf(creator) > commit)
        {
            // Any other response produced after the commit: claiming before the commit would pull that read ahead of
            // it, and answer with what was there before this request's work
            reportClaimInTransactionFallsBack(container, asked, whyNotBeforeCommit ??
                "its response is only produced after the commit, and the claim has to be written before it");
            return false;
        }

        // The store the provider writes the claim to, so the claim is read back from the same one.
        var marker = this.DetermineAncillaryStoreType();

        // The provider's lookup, then the answer from it: GH-4505's check-then-refuse, with a replay for the refusal
        frames.Add(storageId);
        frames.Add(transactional.Check);
        frames.Add(new AnswerExistingDeduplicatedResponseFrame(transactional.ExistingClaim, fingerprint,
            requirement.KeyName));

        // GH-5206: a concurrent repeat that missed the claim above can fail over the first request's committed work
        // before it reaches the commit; it is looked up again then
        frames.Add(new WatchForDeduplicatedRefusalFrame(scoped, fingerprint, requirement.KeyName, marker));

        // After IHttpAware has set the status and Location: the claim, then the commit it rides, wrapped so a commit
        // that a concurrent repeat won is answered from the winner's claim
        Postprocessors.Insert(commit + 1, new MarkDeduplicatedResponseCommittedFrame());
        Postprocessors.InsertRange(commit,
        [
            prepare,
            transactional.Claim,
            new AnswerDeduplicatedResponseRaceFrame(scoped, fingerprint, prepare.Variable, requirement.KeyName, marker)
        ]);

        return true;
    }

    private static readonly MethodInfo MarkDatabaseCommittedMethod =
        typeof(HttpHandler).GetMethod(nameof(HttpHandler.MarkDeduplicatedDatabaseCommitted))!;

    /// <param name="asked">
    /// The endpoint asked for it itself. When the fallback is logged rather than refused, one that only inherited
    /// <see cref="WolverineHttpOptions.DefaultClaimInTransaction" /> is logged at debug level: a global default is
    /// expected to miss endpoints on other stores.
    /// </param>
    private void reportClaimInTransactionFallsBack(IServiceContainer container, bool asked, string reason)
    {
        var endpoint = RoutePattern?.RawText ?? Description;

        if (_parent.ThrowWhenClaimInTransactionFallsBack)
        {
            throw new InvalidHttpDeduplicationException(asked
                ? $"[DeduplicatedWithResponse(ClaimInTransaction = true)] on {endpoint} cannot claim inside its transaction, because {reason}. WolverineHttpOptions.ThrowWhenClaimInTransactionFallsBack refuses the claim-and-release fallback. See GH-5160"
                : $"[DeduplicatedWithResponse] on {endpoint} cannot claim inside its transaction despite WolverineHttpOptions.DefaultClaimInTransaction, because {reason}. WolverineHttpOptions.ThrowWhenClaimInTransactionFallsBack refuses the claim-and-release fallback. See GH-5160");
        }

        try
        {
            var logger = container.GetInstance<ILogger<HttpGraph>>();
            if (asked)
            {
                logger.LogWarning(
                    "[DeduplicatedWithResponse(ClaimInTransaction = true)] on {Endpoint} keeps claim-and-release, because {Reason}. See GH-5160",
                    endpoint, reason);
            }
            else
            {
                logger.LogDebug(
                    "[DeduplicatedWithResponse] on {Endpoint} keeps claim-and-release despite WolverineHttpOptions.DefaultClaimInTransaction, because {Reason}. See GH-5160",
                    endpoint, reason);
            }
        }
        catch (Exception)
        {
            // A diagnostic must never be what fails code generation
        }
    }

    /// <summary>Called from DetermineFrames once the response writer is chosen.</summary>
    private void assertDeduplicatedWithResponseIsJson()
    {
        // The stored body is System.Text.Json; any other writer would replay different bytes. An IResult counts only
        // when ResultWriterPolicy wrote it: a custom IResourceWriterPolicy runs first and may write it another way.
        if (DeduplicatedWithResponse != null && !Postprocessors.OfType<WriteJsonFrame>().Any() &&
            !Postprocessors.OfType<MethodCall>().Any(x =>
                x.Method.DeclaringType == typeof(IResult) && x.Method.Name == nameof(IResult.ExecuteAsync)))
        {
            throw new InvalidHttpDeduplicationException(
                $"{Description} has [DeduplicatedWithResponse], which replays the response as System.Text.Json, but this endpoint writes its response another way. See GH-4742");
        }
    }

    /// <summary>
    /// Called from DetermineFrames after everything that reads the body has been placed, the audit frame
    /// included, so the buffering is emitted ahead of all of them.
    /// </summary>
    private void bufferRequestForDeduplicatedWithResponse()
    {
        if (DeduplicatedWithResponse == null) return;

        var buffering = Middleware.OfType<EnableRequestBufferingFrame>().FirstOrDefault();
        if (buffering == null)
        {
            buffering = new EnableRequestBufferingFrame();
            Middleware.Insert(0, buffering);
        }

        // A form value's read is hoisted ahead of the middleware, and would consume the body before it is
        // buffered. Ordered whether this call inserted the buffering or found it already in place
        ReadFormCollection.MustFollow(buffering);
    }
}
