using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Batching;

/// <summary>
/// GH-7118. The listener stopped while this message was waiting for room in a batch. It never ran, so it goes back to the
/// broker unacknowledged and no attempt is counted
/// </summary>
internal sealed class HandBackBatchMember : IContinuation
{
    public static readonly HandBackBatchMember Instance = new();

    private HandBackBatchMember()
    {
    }

    public async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        try
        {
            await lifecycle.DeferAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Must not reach the pipeline, which would acknowledge the message. Unsettled, the broker delivers it again
            runtime.Logger.LogDebug(e, "Could not hand envelope {EnvelopeId} ({MessageType}) back to the broker",
                lifecycle.Envelope?.Id, lifecycle.Envelope?.MessageType);
        }
    }
}
