using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Transports;

/// <summary>
/// One warning for all the messages a stopped listener had to give up. A buffered listener acknowledges messages as they
/// arrive, so those still waiting in memory at a stop are lost where the transport has no way to put them back
/// </summary>
internal class LostMessageLog(ILogger logger, Uri address)
{
    // Of a long backlog the first ids are enough to find it in the sender's log
    internal const int MaximumIds = 20;

    // The messages come back one by one, the last ones after the listener was disposed when a handler outlasts the drain
    internal static readonly TimeSpan QuietPeriod = 1.Seconds();

    private readonly object _lock = new();
    private List<Envelope> _lost = [];
    private bool _scheduled;

    public void Add(Envelope envelope)
    {
        lock (_lock)
        {
            _lost.Add(envelope);
            if (_scheduled) return;
            _scheduled = true;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(QuietPeriod).ConfigureAwait(false);
            Flush();
        });
    }

    /// <summary>
    /// Called when the listener is disposed, so that a process that is about to end still writes the warning
    /// </summary>
    public void Flush()
    {
        List<Envelope> lost;
        lock (_lock)
        {
            lost = _lost;
            _lost = [];
            _scheduled = false;
        }

        if (lost.Count == 0) return;

        var types = lost.GroupBy(x => x.MessageType ?? "unknown type").Select(x => $"{x.Count()} x {x.Key}").Join(", ");
        var ids = lost.Take(MaximumIds).Select(x => x.Id.ToString()).Join(", ");
        if (lost.Count > MaximumIds) ids += ", ...";

        logger.LogWarning(
            "{Count} messages from {Uri} are lost: they were still waiting in memory when the listener stopped, and nothing can deliver them again. Types: {MessageTypes}. Ids: {MessageIds}",
            lost.Count, address, types, ids);
    }
}
