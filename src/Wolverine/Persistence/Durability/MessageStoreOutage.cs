using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Util;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-6932. What an inline or native-ack listener needs to tell a message store that is down from a settling write that
/// failed for a reason of its own, and to see the store come back.
/// </summary>
internal static class MessageStoreOutage
{
    private static readonly Uri ProbeUri = new("wolverine://store-outage-probe");

    /// <summary>
    /// A listener pauses for a store outage only when every message it receives is settled in the one database that
    /// failed. A multi-tenanted store with more than one database (separate tenant databases, Marten or Polecat
    /// database-per-tenant) does not qualify: one tenant database being down must not stop the listener for every
    /// other tenant, so its failed deliveries keep the bounded retry-then-defer path instead.
    /// </summary>
    public static bool IsSingleDatabase(IMessageStore store)
    {
        if (store is not MultiTenantedMessageStore multiTenanted) return true;

        var databases = new HashSet<IMessageStore>(ReferenceEqualityComparer.Instance) { multiTenanted.Main };
        foreach (var database in multiTenanted.Source.AllActive())
        {
            databases.Add(database);
            if (databases.Count > 1) return false;
        }

        return true;
    }

    /// <summary>
    /// A genuine round trip to the store's inbox. The same statement as the inbox health probe (GH-4739): owner 0 owns
    /// no row, so it releases nothing, but it still opens a connection and executes, and throws while the store is
    /// unreachable or its inbox table is missing.
    /// </summary>
    public static Task ProbeAsync(IMessageStore store)
    {
        var target = store is MultiTenantedMessageStore multiTenanted ? multiTenanted.Main : store;
        return target.Inbox.ReleaseIncomingAsync(0, ProbeUri);
    }

    /// <summary>
    /// Is the store answering at all? A store that does not answer within <paramref name="timeout" /> counts as down.
    /// </summary>
    public static async Task<bool> IsReachableAsync(IMessageStore store, TimeSpan timeout, CancellationToken token)
    {
        try
        {
            await ProbeAsync(store).WaitAsync(timeout, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopping: make no claim about the store, and let the caller take the path that does not pause
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// GH-6932. Probes a message store on a bounded backoff until it answers, then runs <c>recovered</c> once. Detached
/// from whatever called it (GH-4650), and cancelled by <see cref="Dispose" />, so it never holds up a shutdown.
/// </summary>
internal sealed class StoreRecoveryProbe : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _task;

    public StoreRecoveryProbe(IMessageStore store, Func<Task> recovered, DurabilitySettings settings, ILogger logger,
        Uri listenerUri)
    {
        Store = store;
        _task = DetachedTask.Run(() => probeLoopAsync(store, recovered, settings, logger, listenerUri,
            _cancellation.Token));
    }

    public IMessageStore Store { get; }

    private static async Task probeLoopAsync(IMessageStore store, Func<Task> recovered, DurabilitySettings settings,
        ILogger logger, Uri listenerUri, CancellationToken token)
    {
        var delay = settings.StoreRecoveryProbeFirstDelay;
        var maxDelay = settings.StoreRecoveryProbeMaxDelay;

        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await MessageStoreOutage.ProbeAsync(store).WaitAsync(settings.StoreOutageProbeTimeout, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Not a warning: the pause logged one, and the resume logs the other
                logger.LogDebug(e, "The message store is still unavailable for the listener at {Uri}. Probing again in {Delay}",
                    listenerUri, delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 1.5, maxDelay.TotalMilliseconds));
                continue;
            }

            if (token.IsCancellationRequested) return;

            try
            {
                await recovered().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error recovering the listener at {Uri} after the message store came back", listenerUri);
            }

            return;
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        _task.SafeDispose();
    }
}
