using JasperFx.Events.Daemon;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     Which of the daemon's reasons for not starting a shard are a deliberate refusal: the store is fine, the shard is
///     registered, and it stays stopped until somebody acts on the projection. Starting it somewhere else is no answer, so
///     <see cref="EventSubscriptionAgent" /> waits with it where it was assigned instead of failing its start.
/// </summary>
internal static class ShardStartRefusals
{
    public static bool IsDeliberate(ShardStartFailureReason reason)
        => reason is ShardStartFailureReason.RebuildIncomplete or ShardStartFailureReason.DefinitionChanged;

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
            _ => "The shard starts by itself once its store no longer refuses it."
        };
}
