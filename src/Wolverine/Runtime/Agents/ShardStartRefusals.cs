using JasperFx.Events.Daemon;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     Which of the daemon's reasons for not starting a shard are a deliberate refusal: the store is fine, the shard is
///     registered, and it stays stopped until somebody acts on the projection. Starting it somewhere else is no answer, so
///     <see cref="EventSubscriptionAgent" /> waits with it where it was assigned instead of failing its start.
/// </summary>
internal static class ShardStartRefusals
{
    /// <summary>
    ///     Every reason that is neither a race (<see cref="ShardStartException.IsTransient" />) nor one of the failures
    ///     named here. A reason that a later JasperFx adds is therefore waited on. That is the safe mistake: the node asks
    ///     again every <see cref="DurabilitySettings.CheckAssignmentPeriod" />, while a refusal that is taken for a failed
    ///     start sends the agent from node to node.
    /// </summary>
    public static bool IsDeliberate(ShardStartException exception)
        => !exception.IsTransient && exception.Reason is not (ShardStartFailureReason.Unknown
            or ShardStartFailureReason.AgentPaused or ShardStartFailureReason.ShardNotRegistered
            or ShardStartFailureReason.Faulted);

    /// <summary>
    ///     What ends the wait, for the log and the health check. The exception's own message says what is wrong.
    /// </summary>
    public static string WhatEndsIt(ShardStartFailureReason reason)
        => reason switch
        {
            ShardStartFailureReason.RebuildIncomplete =>
                "The shard starts by itself once the rebuild has been resumed and finished, or the projection has been rebuilt.",
            ShardStartFailureReason.DefinitionChanged =>
                "The shard starts by itself once the projection has been rebuilt or its changed definition has been accepted. If the projection gets a new version, the shard of that version runs instead.",
            ShardStartFailureReason.ShardCountChanged =>
                "The shard starts by itself once the projection has been rebuilt. If the projection gets a new version or its previous ShardCount is back, the shards of that deployment run instead.",
            ShardStartFailureReason.Held =>
                "The shard starts by itself once this version of the projection has been released.",
            _ => "The shard starts by itself once its store no longer refuses it."
        };
}
