using System;
using System.Collections.Generic;
using System.Linq;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.HealthChecks;

/// <summary>
/// GH-6800. Listeners whose <see cref="ListeningStatus"/> says they are running, but whose transport connection or
/// receive loop says they are not consuming: a refused or missing reply queue, subscription or stream, a dead
/// channel, a receive loop that faulted or is not authorized
/// </summary>
internal static class UnreachableListeners
{
    public static Dictionary<string, string> Find(IWolverineRuntime runtime, IReadOnlyList<IListeningAgent> listeners)
    {
        var unreachable = new Dictionary<string, string>();
        if (listeners.Count == 0) return unreachable;

        IReadOnlyList<EndpointHealthSnapshot> snapshots;
        try
        {
            snapshots = runtime.Endpoints.CollectEndpointHealth();
        }
        catch (Exception)
        {
            // The connection detail is extra; the orchestration status above still stands on its own
            return unreachable;
        }

        foreach (var listener in listeners)
        {
            // A listener someone stopped has closed its channel on purpose
            if (listener.Status == ListeningStatus.Stopped) continue;

            var snapshot = snapshots.FirstOrDefault(x =>
                x.Direction == EndpointDirection.Listening && x.Uri == listener.Uri);
            if (snapshot == null) continue;

            var problems = new List<string>();
            if (snapshot.ConnectionState is TransportConnectionState.Disconnected
                or TransportConnectionState.Reconnecting)
            {
                problems.Add(snapshot.ConnectionState.ToString());
            }

            if (snapshot.ReceiveLoopStatus is ReceiveLoopStatus.Faulted or ReceiveLoopStatus.EntityMissing
                or ReceiveLoopStatus.NotAuthorized)
            {
                problems.Add(snapshot.ReceiveLoopStatus.ToString());
            }

            if (problems.Count == 0) continue;

            var endpoint = listener.Endpoint;
            if (endpoint.IsUsedForReplies) problems.Add("reply endpoint");
            else if (endpoint.Role == EndpointRole.System) problems.Add("system endpoint");

            unreachable[listener.Uri.ToString()] = string.Join(", ", problems);
        }

        return unreachable;
    }
}
