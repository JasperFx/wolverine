using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Wolverine.Configuration;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.Codegen;

/// <summary>
/// GH-4180. Weaves the logical-deduplication frames into a chain that has opted in.
///
/// <para>
/// Deliberately a shared extension rather than three near-identical policies: the frames, their
/// order, and the transactional/non-transactional distinction are identical for message handlers,
/// HTTP endpoints, and gRPC methods. The ONLY per-chain-type variation is what a refusal looks like
/// to the caller, and that is delegated to
/// <see cref="IChain.BuildDeduplicationStopCondition" />.
/// </para>
/// </summary>
public static class ChainDeduplicationExtensions
{
    /// <summary>
    /// Insert the deduplication frames at the front of <paramref name="chain" />'s middleware, if it
    /// has opted in. Safe to call more than once — a chain that already carries the frames is left
    /// alone, so a policy and an attribute both asking for deduplication do not double-claim the id
    /// (which would deadlock the second claim against the first on some engines, and on the rest
    /// would simply refuse every message as a duplicate of itself).
    /// </summary>
    public static void ApplyDeduplication(this IChain chain, GenerationRules rules, IServiceContainer container)
        => applyDeduplication(chain, rules, container);

    // GH-6886. A transaction that is not a persistence provider's -- Wolverine.RDBMS's SQL transaction for plain
    // ADO.NET handlers -- leaves its source in the chain's tags, and owns the claim before any provider is asked
    private static bool tryBuildTransactionalDeduplication(IChain chain, Variable id,
        DeduplicationRequirement requirement, GenerationRules rules, IServiceContainer container,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TransactionalDeduplication? transactional)
    {
        foreach (var source in chain.Tags.Values.OfType<ITransactionalDeduplicationSource>())
        {
            if (source.TryBuildTransactionalDeduplication(chain, id, requirement, container, out transactional))
            {
                return true;
            }
        }

        return rules.GetPersistenceProviders(chain, container)
            .TryBuildTransactionalDeduplication(chain, id, requirement, container, out transactional);
    }

    private static void applyDeduplication(IChain chain, GenerationRules? rules, IServiceContainer? container)
    {
        if (!chain.RequiresDeduplication()) return;
        if (chain.Middleware.OfType<ClaimDeduplicationIdFrame>().Any()) return;
        if (chain.Middleware.Any(x => x is IDeduplicationClaimFrame)) return;

        var requirement = chain.Deduplication!;
        var id = chain.ResolveDeduplicationId(requirement);

        var frames = new List<Frame>();

        if (requirement.Required)
        {
            var missing = new DeduplicationIdMissingFrame(id);
            frames.Add(missing);
            frames.AddRange(
                chain.BuildDeduplicationStopCondition(missing.Variable, DeduplicationOutcome.MissingId, requirement));
        }

        // GH-4505. Ask the provider that owns this chain's transaction whether it can write the claim
        // inside that transaction. When it can, the claim rolls back with the handler's work and there
        // is nothing to compensate for -- which is strictly better than the release path below, and is
        // the story the docs told from the beginning.
        if (rules != null && container != null
                          && tryBuildTransactionalDeduplication(chain, id, requirement, rules, container,
                              out var transactional))
        {
            frames.Add(transactional.Check);
            frames.AddRange(
                chain.BuildDeduplicationStopCondition(transactional.IsDuplicate, DeduplicationOutcome.Duplicate,
                    requirement));
            frames.Add(transactional.Claim);

            if (transactional.CommitRaceWrapper != null)
            {
                frames.Add(transactional.CommitRaceWrapper);
            }

            chain.Middleware.InsertRange(0, frames);
            chain.Tags[TransactionalDeduplicationTag.Key] = new TransactionalDeduplicationTag(transactional, id);
            return;
        }

        // D1. A message handler claims on behalf of its envelope, so the copy inbox recovery brings back after a
        // node died mid-handler takes over the claim that node stranded, instead of being refused as a duplicate of
        // itself. HTTP and gRPC chains have no envelope and claim as before.
        var claim = new ClaimDeduplicationIdFrame(id, chain.AncillaryStoreType, window: requirement.Window)
        {
            ClaimForEnvelope = chain is HandlerChain
        };
        frames.Add(claim);
        frames.AddRange(
            chain.BuildDeduplicationStopCondition(claim.Variable, DeduplicationOutcome.Duplicate, requirement));

        // GH-4501. The compensating release used to be emitted only when the chain had no ambient
        // transaction, on the reasoning that a transactional chain writes its claim inside the handler's
        // own transaction and a rollback takes the claim with it -- making a release redundant, or worse,
        // a delete of a claim a concurrent caller has since legitimately taken.
        //
        // Nothing implemented that. Every IDeduplicationStore Wolverine ships claims through
        // DbDataSource.CreateCommand(), which opens its own connection: the claim is committed
        // independently of whatever the handler is doing and survives its rollback intact. So the guard
        // skipped the release on exactly the chains that need it -- a [WriteAggregate] endpoint, a
        // [Transactional] handler -- where the first failed attempt permanently poisoned the id and
        // every retry was discarded as a duplicate of work that never happened.
        //
        // GH-4505 makes the original reasoning TRUE for the providers that can honour it, which is the
        // branch above. This one is what remains: a Buffered or Inline endpoint, an HTTP endpoint with no
        // transactional middleware, a store whose message database is somewhere other than the one the
        // handler commits to. Those genuinely have no transaction for the claim to ride, and for them the
        // concurrent-caller hazard the old guard feared cannot arise either -- the row the release deletes
        // is still the one this execution wrote, because it was never rolled back.
        frames.Add(chain.BuildDeduplicationReleaseFrame(id));

        // Front of the queue: the entire point is to refuse before any work happens, including before
        // any other middleware that might have side effects of its own.
        chain.Middleware.InsertRange(0, frames);
    }
}

/// <summary>
/// GH-4505. Marks a provider-supplied claim frame, so <c>ApplyDeduplication</c> stays idempotent on the
/// transactional path the same way <see cref="ClaimDeduplicationIdFrame" /> makes it idempotent on the
/// other one.
/// </summary>
public interface IDeduplicationClaimFrame;
